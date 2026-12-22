using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Volund.Contracts;
using Volund.Control;
using Volund.Game;
using Volund.Registry;
using Volund.Registry.Dependencies;
using D = Volund.Registry.Dependencies.CreditDependencies;
using Position = System.Numerics.Vector3;

namespace Volund
{
    public static partial class Health
    {
        private const string CreditKey = CreditLedger.Key;
        private const string SummaryKey = CreditSummary.Key;
        private static readonly GameMethod<Func<string,int>> KeyHash = Bind.Method<Func<string,int>>(D.KeyHash);
        private static readonly GameMethod<Func<ZDO,int,bool>> RemoveSummary = Bind.Method<Func<ZDO,int,bool>>(D.Remove);
        private static readonly GameMethod<Action<ZDO>> DataChanged = Bind.Method<Action<ZDO>>(D.Changed);
        private static readonly GameMethod<Action<int>> SessionHash = Bind.Method<Action<int>>(D.SessionHash);
        private static int summaryHash;
        private const string CreditService = ServiceNames.DamageCredit;
        private static readonly HealthFloors Floors = new HealthFloors(Callbacks.Guard, VolundPlugin.Warn);
        private static readonly Stopwatch Realtime = Stopwatch.StartNew();
        private static readonly GameField<HitData,Skills.SkillType> SkillField = Bind.Field<HitData,Skills.SkillType>(D.Skill);
        private static readonly GameMethod<Func<ZDO,int>> Prefab = Bind.Method<Func<ZDO,int>>(D.Prefab);
        private static readonly GameMethod<Func<Character,int>> Level = Bind.Method<Func<Character,int>>(D.Level);
        private static readonly GameMethod<Func<Character,bool>> Tamed = Bind.Method<Func<Character,bool>>(D.Tamed);
        private static readonly GameAccessor<ZDO,ushort> Revision = Bind.Accessor<ZDO,ushort>(D.Revision);
        private static readonly GameStaticGetter<ZDOMan> Records = Bind.StaticGetter<ZDOMan>(BodyDependencies.Data);
        private static readonly GameMethod<Func<ZDOMan,ZDOID,ZDO>> FindRecord = Bind.Method<Func<ZDOMan,ZDOID,ZDO>>(BodyDependencies.Lookup);
        private static readonly GameMethod<Func<ZDO,string,long,long>> PlayerId = Bind.Method<Func<ZDO,string,long,long>>(BodyDependencies.PlayerId);
        private static readonly GameMethod<Func<ZDO,string,byte[],byte[]>> ReadBytes = Bind.Method<Func<ZDO,string,byte[],byte[]>>(BodyDependencies.Record);
        private static readonly GameMethod<Action<ZDO,string,byte[]>> WriteBytes = Bind.Method<Action<ZDO,string,byte[]>>(BodyDependencies.Publish);
        private static readonly GameStaticGetter<ZNet> Net = Bind.StaticGetter<ZNet>(PresentationDependencies.Net);
        private static readonly GameMethod<Func<ZNet,double>> Clock = Bind.Method<Func<ZNet,double>>(PresentationDependencies.Time);
        private static readonly GameMethod<Func<StatusEffect,int>> NameHash = Bind.Method<Func<StatusEffect,int>>(D.Hash);
        private static readonly GameField<StatusEffect,Character> Subject = Bind.Field<StatusEffect,Character>(D.Subject);
        private static readonly GameField<Character,SEMan> Effects = Bind.Field<Character,SEMan>(D.Manager);
        private static readonly GameMethod<Func<SEMan,int,StatusEffect>> Lookup = Bind.Method<Func<SEMan,int,StatusEffect>>(D.Lookup);
        private static readonly GameField<SE_Poison,float> Remaining = Bind.Field<SE_Poison,float>(D.Remaining);
        private static readonly GameStaticField<int>[] SplitHashes = {
            Bind.StaticField<int>(D.FireHash), Bind.StaticField<int>(D.SpiritHash), Bind.StaticField<int>(D.PoisonHash)
        };

        private static readonly GameField<ZDO,ZDOID> RecordId = Bind.Field<ZDO,ZDOID>(LooseDependencies.Identity);
        private static readonly GameMethod<Func<ZDO,long>> OwnerId = Bind.Method<Func<ZDO,long>>(BodyDependencies.Owner);
        private static readonly GameMethod<Func<long>> LocalPeer = Bind.Method<Func<long>>(BodyDependencies.LocalPeer);

        private sealed class VictimState
        {
            internal ZDO Data;
            internal ObjectKey Key;
            internal ZNet World;
            internal ushort Revision;
            internal CreditLedger Ledger;
            internal CreditSummary Summary;
        }
        private static ConditionalWeakTable<ZDO,VictimState> states = new ConditionalWeakTable<ZDO,VictimState>();
        private static ZNet creditWorld;
        private static readonly HashSet<VictimState> Pending = new HashSet<VictimState>();
        private static readonly Dictionary<ZDO,(ObjectKey Key,double Expires)> received = new();
        private static double nextSweep;
        [ThreadStatic] private static (Character Victim, CreditTag? Credit) routedCredit;
        private static double Now => Clock.Call(Net.Get());
        private static string HitSkill(HitData hit)
        {
            var skill = SkillField.Get(hit);
            return skill == Skills.SkillType.None ? string.Empty : skill.ToString();
        }
        internal static long LocalIdentity(Character c)
        {
            if (!(c is Player) || !c) return 0;
            var view = View.Get(c);
            var data = view ? Zdo.Call(view) : null;
            return data == null ? 0 : PlayerId.Call(data, "playerID", 0);
        }
        private static long CreditPlayer(HitData hit, DamageDelivery delivery)
        {
            if (delivery.Credit.HasValue) return delivery.Credit.Value.PlayerId;
            if (delivery.StatusTick) return delivery.TickPlayer;
            if (!HaveAttacker.Call(hit)) return 0;
            var records = Records.Get();
            var data = records == null ? null : FindRecord.Call(records, AttackerId.Get(hit));
            return data == null ? 0 : PlayerId.Call(data, "playerID", 0);
        }

        /// <summary>
        /// Limit damage on selected owned subjects. Overlapping floors keep the highest minimum. A subject already below
        /// the floor keeps its current HP. Each peer asks <paramref name="applies"/> once for each creature object, when the
        /// floor is registered (for creatures already loaded) or when the creature loads, and keeps the answer for that
        /// object's loaded life, including after its ownership moves. A later change on the creature is not seen until a
        /// floor on that peer is registered or disposed, or the creature loads again as a new object. After changing what
        /// the predicate reads, dispose the floor and register it again. If <paramref name="applies"/> throws, the subject
        /// counts as selected, and it is asked up to three times in all. Floors do not apply while health is unavailable.
        /// <paramref name="minimum"/> must be above zero and finite; a second floor with the same source is ignored with a
        /// warning. Throws <see cref="InvalidOperationException"/> when floors are unavailable while the rest of health
        /// works: the game
        /// members floors need did not check out (health is then degraded and its status names them), or floor
        /// hook installation or floor selection faulted earlier in the session and floors were switched off.
        /// </summary>
        public static IDisposable Floor(Source owner, Predicate<object> applies, float minimum)
        {
            Api.Require(ServiceNames.Health);
            if (!Installed || Callbacks.Guard.ShutdownPending) throw new InvalidOperationException("Owner health hooks are unavailable.");
            if (FloorsOff != null) throw new InvalidOperationException("Health floors are unavailable: " + FloorsOff);
            var registration = Floors.Add(owner,applies,minimum,RememberLoadedCharacters);
            Api.Require(ServiceNames.Health);
            return registration;
        }

        private static bool s_floorsInstalled;
        private static string s_floorsFault;
        private static string FloorsOff => s_floorsFault ?? (s_floorsInstalled ? null : FloorEntriesMissing());
        private static string FloorEntriesMissing()
        {
            var missing = new[] { HealthDependencies.LoadedCharacters, HealthDependencies.CharacterAwake }.Where(d => d.Resolved == null).Select(d => d.Id).ToArray();
            return missing.Length > 0 ? $"{string.Join(" and ", missing)} did not pass the start-up self-check." : "the floor hook was not installed.";
        }
        private static bool FloorRun(string what, Action action)
        {
            if (s_floorsFault != null || !s_floorsInstalled || !Api.IsUsable(ServiceNames.Health)) return false;
            try
            {
                action();
                return true;
            }
            catch (Exception e)
            {
                SwitchFloorsOff(what, e);
                return false;
            }
        }
        private static void SwitchFloorsOff(string what, Exception e)
        {
            if (s_floorsFault != null) return;
            s_floorsFault = $"switched off after a fault in {what} ({e.GetType().Name}: {e.Message}).";
            Floors.Clear();
            ServiceStates.Degrade(ServiceNames.Health, "health.floor", what, e);
        }
        private static bool RememberLoadedCharacters(HealthFloors floors) =>
            FloorRun("selecting floors for loaded characters",() =>
            {
                foreach (var c in LoadedCharacters.Call().ToArray()) if (c) floors.Remember(c,LoadedCharacter);
            });
        private static readonly GameMethod<Func<List<Character>>> LoadedCharacters =
            Bind.Method<Func<List<Character>>>(HealthDependencies.LoadedCharacters);
        private static bool LoadedCharacter(object subject) => subject is Character c && c;
        private static void CharacterLoaded(Character __instance)
        {
            if (Floors.Tracking) FloorRun("selecting floors on a loaded character",() => Floors.Observe(__instance,LoadedCharacter));
        }
        internal static void RetryFloorSelections()
        {
            if (Floors.Any) FloorRun("retrying floor selections", Floors.RetryPending);
        }

        private static void ObserveFloors(Character c)
        {
            if (Floors.Any) FloorRun("selecting owner health floors", () =>
            {
                if (Ready(c)) Floors.Minimum(c, Ready);
            });
        }

        private static float FloorMinimum(Character c)
        {
            try { return Floors.Minimum(c, Ready); }
            catch (Exception e)
            {
                SwitchFloorsOff("reading the floor for a hit", e);
                return 0;
            }
        }

        private static float LimitDamage(Character c, DamageDelivery delivery, float amount)
        {
            if (!Floors.Any || !(amount > 0)) return amount;
            float minimum = FloorMinimum(c);
            if (!Ready(c)) return 0;
            delivery.Floor = Math.Min(Hp.Call(c), minimum);
            if (minimum == 0) return amount;
            return Math.Min(amount, Math.Max(0, Hp.Call(c) - delivery.Floor));
        }

        private static float ClampWrite(float proposed, Character c, HitData hit)
        {
            if (!Floors.Any) return proposed;
            try
            {
                float minimum = Delivery(c, hit).Floor;
                return minimum > 0 ? Math.Max(proposed, minimum) : proposed;
            }
            catch (Exception e)
            {
                HealthBoundary.Fault("keeping a floor", e);
                return proposed;
            }
        }

        /// <summary>Submit direct damage with the caller's credit and the existing independent lethal marker. Returns true
        /// when the game call returned normally; <paramref name="status"/> is <see cref="HealthSubmission.Submitted"/> once
        /// the game was called, even if that call threw. Such an exception, the lethal marker and a <see cref="HitData"/>
        /// that is applied again are handled as by
        /// <see cref="TryDamage(Character, HitData, string, out HealthSubmission)"/>.</summary>
        public static bool TryDamage(Character target, HitData hit, string marker, CreditTag credit, out HealthSubmission status) =>
            SubmitCredit(target, hit, marker, credit, false, out status);

        /// <summary>Submit an owner-local routed hit carrying explicit credit. Returns true when the game call returned
        /// normally; <paramref name="status"/> is <see cref="HealthSubmission.Submitted"/> once the game was called, even if
        /// that call threw. Such an exception is handled as by
        /// <see cref="TryHit(Character, HitData, out HealthSubmission)"/>.</summary>
        public static bool TryHit(Character target, HitData hit, CreditTag credit, out HealthSubmission status) =>
            SubmitCredit(target, hit, null, credit, true, out status);

        private static bool SubmitCredit(Character target, HitData hit, string marker, CreditTag credit, bool routed, out HealthSubmission status)
        {
            status = HealthSubmission.Refused;
            if (hit == null || !credit.Source.IsValid) return false;
            if (!Api.IsUsable(CreditService)) { status = HealthSubmission.Unavailable; return false; }
            if (!ServiceGate.Run(CreditService, "checking credit size", () => credit.Fits && CreditLedger.Fits(HitSkill(hit), 32), false))
            {
                status = Api.IsUsable(CreditService) ? HealthSubmission.CreditTooLarge : HealthSubmission.Unavailable;
                return false;
            }
            return Submit(target, hit, marker, routed, out status, credit);
        }

        /// <summary>Record zero-damage displacement on an owned living victim. Volund never records a displacement itself.
        /// Returns false when damage credit is unavailable, inside a Volund callback, when the tag does not fit, or when
        /// <paramref name="kind"/> is not <see cref="ContributionKind.Displacement"/>.</summary>
        public static bool RecordContribution(Character victim, CreditTag credit, ContributionKind kind = ContributionKind.Displacement) =>
            RecordContribution(victim, credit, default, kind);

        /// <summary>Record a displacement and its contributing object when the caller knows its session key. Returns false
        /// in the same cases as the overload without a contributor.</summary>
        public static bool RecordContribution(Character victim, CreditTag credit, ObjectKey contributor, ContributionKind kind) =>
            ServiceGate.Run(CreditService, "recording displacement", () =>
            {
                if (Callbacks.Guard.InCallback || Callbacks.Guard.ShutdownPending || !Ready(victim) ||
                    !credit.Fits || kind != ContributionKind.Displacement) return false;
                var state = State(victim);
                double now = Now;
                state.Ledger.Add(credit.PlayerId, contributor, kind, credit.Key, credit.Marker, "", now, 0);
                state.Summary.Add(credit.PlayerId,kind,now,0);
                Publish(victim);
                return true;
            }, false);

        /// <summary>Append this owner's entries, or on another machine the latest replicated summary rows (see
        /// <see cref="Contribution.SummaryOnly"/>), which expire 60 s after their last change. Returns the number
        /// appended, 0 for a null list.</summary>
        public static int ReadContributions(Character victim, List<Contribution> into) => ServiceGate.Run(CreditService, "reading contributions",
            () => victim && into != null ? Ledger(View.Get(victim), victim)?.Read(into) ?? 0 : 0, 0);

        private static CreditLedger Ledger(ZNetView view, Character c)
        {
            if (!view || !Valid.Call(view)) return null;
            if (c && Owned(view)) return State(c).Ledger;
            return ReceivedLedger(Zdo.Call(view));
        }
        private static CreditLedger ReceivedLedger(ZDO data)
        {
            var frozen = ReadBytes.Call(data,CreditKey,null);
            if (frozen != null) return CreditLedger.Decode(frozen);
            var ledger = new CreditLedger();
            CreditSummary.Decode(ReadBytes.Call(data,SummaryKey,null),Now).Inherit(ledger);
            return ledger;
        }

        /// <summary>Read the report on the victim's owner, or the report copied to a corpse. On other machines the
        /// victim's own view gives no report, even after its death is recorded: read the corpse.</summary>
        public static bool TryReadKill(ZNetView victimOrCorpse, out KillReport report)
        {
            report = ServiceGate.Run(CreditService, "reading a kill report", () =>
            {
                if (!victimOrCorpse || !Valid.Call(victimOrCorpse) ||
                    !ReadLethal(Zdo.Call(victimOrCorpse), out var lethal)) return null;
                return Ledger(victimOrCorpse, victimOrCorpse.GetComponent<Character>())?.Report(lethal);
            }, null);
            return report != null;
        }

        private static bool ReadLethal(ZDO data, out LethalHit lethal) =>
            LethalHit.TryRead(Read.Call(data, DeathKey, ""), out lethal);

        private static VictimState State(Character c)
        {
            var world = Net.Get();
            if (!ReferenceEquals(world, creditWorld))
            {
                ResetCredit();
                creditWorld = world;
            }
            var data = Zdo.Call(View.Get(c));
            received.Remove(data);
            var state = states.GetOrCreateValue(data);
            ushort revision = Revision.Get(data);
            var key = PeerNetwork.Key(RecordId.Get(data));
            if (state.Ledger == null || !ReferenceEquals(world, state.World) || state.Revision != revision || !key.Equals(state.Key))
            {
                Pending.Remove(state);
                state.Key = key;
                state.World = world;
                state.Data = data;
                state.Revision = revision;
                var previous = ReadBytes.Call(data, SummaryKey, null);
                state.Summary = CreditSummary.Decode(previous,Now);
                state.Ledger = new CreditLedger();
                state.Summary.Inherit(state.Ledger);
                if (previous != null) Pending.Add(state);
            }
            return state;
        }

        private static void Publish(Character c) => Publish(State(c));

        private static void Publish(VictimState state)
        {
            double elapsed = Realtime.Elapsed.TotalSeconds;
            double now = Now;
            state.Summary.Expire(now);
            if (state.Summary.Due(elapsed))
            {
                byte[] bytes = state.Summary.Encode(now);
                if (bytes != null)
                {
                    if (!bytes.AsSpan().SequenceEqual(ReadBytes.Call(state.Data,SummaryKey,null)))
                        WriteBytes.Call(state.Data,SummaryKey,bytes);
                }
                else if (RemoveSummary.Call(state.Data,summaryHash)) DataChanged.Call(state.Data);
                state.Summary.Published(elapsed);
            }
            if (state.Summary.Empty) Pending.Remove(state);
            else Pending.Add(state);
        }

        internal static void FlushCredit()
        {
            if (Pending.Count == 0 && received.Count == 0) return;
            double elapsed = Realtime.Elapsed.TotalSeconds;
            if (elapsed < nextSweep) return;
            nextSweep = elapsed + .2;
            var world = Net.Get();
            if (!world || !ReferenceEquals(creditWorld, world)) { ResetCredit(); return; }
            double now = Now;
            foreach (var pair in received.ToArray())
            {
                if (pair.Value.Expires > now) continue;
                received.Remove(pair.Key);
                if (!PeerNetwork.Key(RecordId.Get(pair.Key)).Equals(pair.Value.Key)) continue;
                if (RemoveSummary.Call(pair.Key,summaryHash) && OwnerId.Call(pair.Key) == LocalPeer.Call()) DataChanged.Call(pair.Key);
            }
            foreach (var state in Pending.ToArray())
            {
                if (world && ReferenceEquals(state.World, world) && Revision.Get(state.Data) == state.Revision &&
                    PeerNetwork.Key(RecordId.Get(state.Data)).Equals(state.Key) && OwnerId.Call(state.Data) == LocalPeer.Call())
                    Publish(state);
                else Pending.Remove(state);
            }
        }
        private static void ResetCredit()
        {
            creditWorld = null;
            Pending.Clear();
            received.Clear();
            nextSweep = 0;
            states = new ConditionalWeakTable<ZDO,VictimState>();
        }
        private static void RecoverCredit(Character c) => ServiceGate.TryRun(CreditService, "clearing the previous life", () =>
        {
            var state = State(c);
            state.Ledger.Recover();
            state.Summary.Clear();
            Publish(c);
        });

        private static float BeforeDecrease(Character c) => ServiceGate.Run(CreditService, "measuring owner health",
            () => Owned(c) ? Hp.Call(c) : 0, 0);
        private static void RecordDecrease(float before, Character c, HitData hit)
        {
            if (!(before > 0)) return;
            ServiceGate.TryRun(CreditService, "recording an observed HP decrease", () =>
            {
                if (!Owned(c)) return;
                float after = Hp.Call(c);
                if (!(after < before)) return;
                var delivery = Delivery(c, hit);
                var tag = delivery.Credit;
                var kind = StatusCredit.Kind(delivery.StatusTick,Kind.Get(hit) == HitData.HitType.Fall,HaveAttacker.Call(hit),tag.HasValue);
                var state = State(c);
                double at = Now;
                long player = CreditPlayer(hit,delivery);
                state.Ledger.Add(player, PeerNetwork.Key(AttackerId.Get(hit)), kind,
                    tag?.Key ?? "", tag?.Marker ?? "", HitSkill(hit), at, before - after);
                state.Summary.Add(player,kind,at,before-after);
                if (after <= 0 && ReadLethal(state.Data, out var lethal) && lethal.HitId == delivery.Id)
                {
                    var p = c.transform.position;
                    state.Ledger.Freeze(lethal.HitId, PeerNetwork.KeyOf(c), Prefab.Call(state.Data), LocalIdentity(c), at,
                        new Position(p.x, p.y, p.z), (Level.Call(c), MaxHp.Call(c), Tamed.Call(c)));
                    Kills.Delivery?.Submit(state.Ledger.Report(lethal));
                    state.Summary.Clear();
                }
                Publish(c);
            });
        }
        private static void CopyCredit(Character c, ZNetView corpse) => ServiceGate.TryRun(CreditService, "copying the kill report", () =>
        {
            var ledger = State(c).Ledger;
            if (ledger.DeathId == Guid.Empty) return;
            var data = Zdo.Call(corpse);
            var bytes = ledger.Encode();
            if (!bytes.AsSpan().SequenceEqual(ReadBytes.Call(data,CreditKey,null))) WriteBytes.Call(data,CreditKey,bytes);
        });
        private static void MarkTick(Character c, HitData hit, StatusEffect effect)
        {
            try
            {
                var delivery = Deliveries.Next(c, hit);
                delivery.StatusTick = true;
                delivery.TickPlayer = ServiceGate.Run(CreditService, "reading the tick applier",
                    () => Owned(c) && effect ? State(c).Ledger.Applier(NameHash.Call(effect)) : 0L, 0L);
            }
            catch (Exception e) { HealthBoundary.Fault("marking a status tick", e); }
        }

        internal static void InstallCredit()
        {
            if (!Installed) throw new InvalidOperationException("Damage credit requires owner health.");
            Hooks.Transpiler(ServiceCatalog.DamageCredit, HealthDependencies.RpcDamage, Patch(nameof(StatusApplications)));
            Hooks.Postfix(ServiceCatalog.DamageCredit, D.NewEffect, Patch(nameof(NewEffect)));
            summaryHash = KeyHash.Call(SummaryKey);
            RegisterSummaryHash();
            Hooks.Postfix(ServiceCatalog.DamageCredit,D.Init,Patch(nameof(RegisterSummaryHash)));
            Hooks.Prefix(ServiceCatalog.DamageCredit,D.Receive,Patch(nameof(BeforeReceive)));
            Hooks.Postfix(ServiceCatalog.DamageCredit,D.Receive,Patch(nameof(AfterReceive)));
        }

        private static void RegisterSummaryHash() => ServiceGate.TryRun(CreditService,"excluding live credit from saves",() => SessionHash.Call(summaryHash));

        private static void BeforeReceive(ZDO __instance) => ServiceGate.TryRun(CreditService,"replacing the received summary",ClearReceivedSummary,__instance);
        private static void ClearReceivedSummary(ZDO __instance)
        {
            received.Remove(__instance);
            RemoveSummary.Call(__instance,summaryHash);
        }
        private static void AfterReceive(ZDO __instance) => ServiceGate.TryRun(CreditService,"expiring received summaries",TrackReceivedSummary,__instance);
        private static void TrackReceivedSummary(ZDO __instance)
        {
            var bytes = ReadBytes.Call(__instance,SummaryKey,null);
            if (bytes == null) return;
            var world = Net.Get();
            if (!world) return;
            if (!ReferenceEquals(world,creditWorld)) { ResetCredit(); creditWorld = world; }
            var summary = CreditSummary.Decode(bytes,Now);
            if (summary.Empty) RemoveSummary.Call(__instance,summaryHash);
            else received[__instance] = (PeerNetwork.Key(RecordId.Get(__instance)),summary.Expires);
        }

        private static bool HasTick(StatusEffect effect) =>
            effect is SE_Stats || effect is SE_Poison || effect is SE_Burning || effect is SE_Smoke;

        private static void NewEffect(StatusEffect __result)
        {
            if (!HasTick(__result)) return;
            ServiceGate.TryRun(CreditService, "forgetting a previous effect instance", () =>
            {
                var c = Subject.Get(__result);
                if (Owned(c)) ObserveEffect(c,NameHash.Call(__result),CreditEffectChange.FreshInstance,true,0);
            });
        }

        private static void SetApplier(Character c, int hash, long player)
        {
            var state = State(c);
            var ledger = state.Ledger;
            if (player != 0 && ledger.AppliersFull)
            {
                var manager = Effects.Get(c);
                ledger.ForgetInactive(active => Lookup.Call(manager, active));
                state.Summary.ForgetMissingAppliers(ledger);
            }
            double now = Now;
            ledger.AppliedEffect(hash,player,now);
            state.Summary.Effect(hash,player,now);
            Publish(state);
        }

        private static void ObserveEffect(Character c,int hash,CreditEffectChange change,bool present,long player,float dose=0,float remaining=0)
        {
            var applier = StatusCredit.Applier(change,present,player,dose,remaining);
            if (applier.HasValue) SetApplier(c,hash,applier.Value);
        }
        private static void ExplicitEffect(StatusEffect effect, Character c, HitData hit, CreditEffectChange change)
        {
            if (HasTick(effect)) ServiceGate.TryRun(CreditService, "attributing an explicit effect", () =>
            {
                if (Owned(c)) ObserveEffect(c,NameHash.Call(effect),change,true,CreditPlayer(hit, Delivery(c, hit)));
            });
        }

        private static void AfterSplit(float amount, Character c, HitData hit, int channel)
        {
            if (!(amount > 0)) return;
            ServiceGate.TryRun(CreditService, "observing accepted status damage", () =>
            {
                if (!Owned(c)) return;
                int hash = SplitHashes[channel].Get();
                var effect = Lookup.Call(Effects.Get(c), hash);
                var change = channel == 0 ? CreditEffectChange.Fire : channel == 1 ? CreditEffectChange.Spirit : CreditEffectChange.Poison;
                ObserveEffect(c,hash,change,effect && (channel != 2 || effect is SE_Poison),CreditPlayer(hit,Delivery(c,hit)),
                    amount,effect is SE_Poison poison ? Remaining.Get(poison) : 0);
            });
        }

        private static IEnumerable<CodeInstruction> StatusApplications(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var original = instructions.ToList();
            return ServiceGate.Run(CreditService, "matching accepted status applications", () =>
            {
                var code = original.Select(i => new CodeInstruction(i)).ToList();
                int add = Anchor(code, D.Add);
                code.InsertRange(add + 1, new[] { new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldc_I4,(int)CreditEffectChange.HitAdd), new CodeInstruction(OpCodes.Call, Patch(nameof(ExplicitEffect))) });
                int reset = Anchor(code, D.Reset);
                code.Insert(reset, new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(code[reset]));
                code.InsertRange(reset + 2, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_2),
                    new CodeInstruction(OpCodes.Ldc_I4,(int)CreditEffectChange.HitReset), new CodeInstruction(OpCodes.Call, Patch(nameof(ExplicitEffect))) });
                var variant = generator.DeclareLocal(typeof(short));
                var amount = generator.DeclareLocal(typeof(float));
                var methods = new[] { D.Fire, D.Spirit, D.Poison };
                for (int channel = 0; channel < methods.Length; channel++)
                {
                    int call = Anchor(code, methods[channel]);
                    code.InsertRange(call + 1, new[] { new CodeInstruction(OpCodes.Ldloc, amount), new CodeInstruction(OpCodes.Ldarg_0),
                        new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldc_I4, channel),
                        new CodeInstruction(OpCodes.Call, Patch(nameof(AfterSplit))) });
                    code.InsertRange(call, new[] { new CodeInstruction(OpCodes.Stloc, variant).MoveLabelsFrom(code[call]),
                        new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, amount),
                        new CodeInstruction(OpCodes.Ldloc, variant) });
                }
                return code;
            }, original);
        }
    }
}
