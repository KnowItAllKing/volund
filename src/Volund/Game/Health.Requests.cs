using System;
using System.Collections.Generic;
using Volund.Contracts;
using Volund.Control;
using Volund.Game;
using Volund.Net;
using Volund.Registry.Dependencies;
using D = Volund.Registry.Dependencies.CreditDependencies;

namespace Volund
{
    public static partial class Health
    {
        private sealed class RequestedHits : ICreditHits
        {
            private delegate void StreamHit(HitData hit, ref ZPackage package);
            private readonly GameMethod<StreamHit> write = Bind.Method<StreamHit>(D.EncodeHit);
            private readonly GameMethod<StreamHit> read = Bind.Method<StreamHit>(D.DecodeHit);
            private readonly GameMethod<Func<ZPackage,byte[]>> bytes = Bind.Method<Func<ZPackage,byte[]>>(NetDependencies.Bytes);
            private readonly Func<byte[],ZPackage> package = Bind.Constructor<byte[],ZPackage>(NetDependencies.Package);
            private readonly Func<float,HitData> makeHit = Bind.Constructor<float,HitData>(D.MakeHit);
            private readonly GameMethod<Func<Character,UnityEngine.Collider,short>> findWeakSpot =
                Bind.Method<Func<Character,UnityEngine.Collider,short>>(D.FindWeakSpot);
            private readonly GameField<Character,WeakSpot[]> weakSpots = Bind.Field<Character,WeakSpot[]>(D.WeakSpots);
            private readonly GameField<WeakSpot,UnityEngine.Collider> spotCollider = Bind.Field<WeakSpot,UnityEngine.Collider>(D.WeakSpotCollider);
            private readonly GameField<HitData,UnityEngine.Collider> hitCollider = Bind.Field<HitData,UnityEngine.Collider>(D.HitCollider);
            private readonly GameField<HitData,short> weakSpot = Bind.Field<HitData,short>(D.HitWeakSpot);

            private short Resolve(Character target, HitData hit)
            {
                var view = target != null ? View.Get(target) : null;
                return view && Valid.Call(view) ? findWeakSpot.Call(target, hitCollider.Get(hit)) : (short)-1;
            }

            private void Restore(Character body, HitData hit)
            {
                var spot = WeakSpots.At(weakSpots.Get(body), weakSpot.Get(hit));
                hitCollider.Set(hit, spot != null ? spotCollider.Get(spot) : null);
            }

            internal byte[] Encode(Character target, HitData hit, CreditTag tag, out string refusal)
            {
                refusal = "Invalid hit or credit source";
                if (hit == null || !tag.Source.IsValid) return null;
                if (!tag.Fits || !CreditLedger.Fits(HitSkill(hit), 32))
                {
                    refusal = CreditRequests.CreditTooLarge;
                    return null;
                }
                var pkg = package(Array.Empty<byte>());
                short own = weakSpot.Get(hit);
                weakSpot.Set(hit, Resolve(target, hit));
                try { write.Call(hit, ref pkg); }
                catch (System.Text.EncoderFallbackException) { return null; }
                finally { weakSpot.Set(hit, own); }
                return CreditRequests.Encode(tag, bytes.Call(pkg));
            }

            public bool Live(OwnerRequest request) => ServiceGate.Run(CreditService, "checking the requested hit target", () =>
            {
                if (!Installed || !(request.Body is Character c) || !Ready(c) || !BodyWorld.Scene.Get()) return false;
                var id = RecordId.Get(Zdo.Call(View.Get(c)));
                return PeerNetwork.Key(id).Equals(request.Target) && ReferenceEquals(BodyWorld.Loaded(id), c);
            }, false);

            public object Decode(byte[] data, ObjectKey attacker) => ServiceGate.Run<HitData>(CreditService, "decoding a requested hit", () =>
            {
                if (attacker.IsValid && !KnownUsers.Get().Contains(attacker.User)) return null;
                var hit = makeHit(0);
                var pkg = package(data);
                read.Call(hit, ref pkg);
                return hit;
            }, null);

            public bool Apply(OwnerRequest request, byte[] data, ObjectKey attacker, CreditTag credit)
            {
                var hit = Decode(data, attacker) as HitData;
                if (hit == null || !Live(request)) return false;
                var body = (Character)request.Body;
                if (!ServiceGate.Run(CreditService, "restoring a requested hit's weak spot", () => { Restore(body, hit); return true; }, false))
                    return false;
                TryHit(body, hit, credit, out var status);
                return status == HealthSubmission.Submitted;
            }
            public void Warn(string message) => VolundPlugin.Warn(message);
        }

        private static readonly GameStaticField<List<long>> KnownUsers = Bind.StaticField<List<long>>(OwnerDependencies.Users);
        private static readonly GameMethod<Func<ZNet,bool>> ServerRole = Bind.Method<Func<ZNet,bool>>(NetDependencies.Server);
        private static Func<long,uint,ZDOID> makeRecordId;
        private static ZDO LookupCreditRecord(ObjectKey key)
        {
            var world = Net.Get();
            if (world == null || !ServerRole.Call(world) || !key.IsValid || !KnownUsers.Get().Contains(key.User)) return null;
            var records = Records.Get();
            if (records == null) return null;
            makeRecordId ??= Bind.Constructor<long,uint,ZDOID>(OwnerDependencies.Key);
            return FindRecord.Call(records, makeRecordId(key.User, key.Id));
        }

        private static CreditLedger ServerLedger(ZDO data, ObjectKey key)
        {
            if (states.TryGetValue(data, out var state) && ReferenceEquals(Net.Get(), state.World) &&
                state.Key.Equals(key) && state.Revision == Revision.Get(data) && OwnerId.Call(data) == LocalPeer.Call())
                return state.Ledger;
            return ReceivedLedger(data);
        }

        /// <summary>On the server, append the entries from a victim or corpse record, including in unloaded zones: full
        /// entries for a corpse or a victim the server owns, otherwise the summary rows. Returns 0 for a null list.</summary>
        public static int ReadContributions(ObjectKey key, List<Contribution> into) => ServiceGate.Run(CreditService,
            "reading server contribution data", () =>
            {
                var data = LookupCreditRecord(key);
                return data != null && into != null ? ServerLedger(data, key).Read(into) : 0;
            }, 0);

        /// <summary>On the server, read a report by session key while the record exists: a corpse's, or a victim's when
        /// the server owns the victim.</summary>
        public static bool TryReadKill(ObjectKey key, out KillReport report)
        {
            report = ServiceGate.Run(CreditService, "reading server kill data", () =>
            {
                var data = LookupCreditRecord(key);
                return data != null && ReadLethal(data, out var lethal) ? ServerLedger(data, key).Report(lethal) : null;
            }, null);
            return report != null;
        }

        private static RequestedHits requestedHits;
        private static CreditRequests creditRequests;

        internal static void OpenRequests()
        {
            if (OwnerNetwork.Router == null) return;
            requestedHits = new RequestedHits();
            creditRequests = new CreditRequests(requestedHits, Callbacks.Guard);
            OwnerNetwork.Router.Register(CreditRequests.Key,creditRequests);
        }

        internal static void ReopenRequests(OwnerRouter router)
        {
            if (creditRequests != null) router.Register(CreditRequests.Key, creditRequests);
        }

        internal static void CloseRequests() { requestedHits = null; creditRequests = null; makeRecordId = null; }

        /// <summary>Admit requested hits on this owner whose <see cref="CreditTag.Source"/> has the same plugin GUID as
        /// <paramref name="owner"/>. A hit is judged only by the gates of its source's plugin: at least one must be
        /// registered and every one must return null. With no matching gate the hit is refused, usually with "No credit
        /// gate"; when other plugins have gates here and the hit or its target is invalid, the reason is "Invalid hit".
        /// A gate that throws refuses the hit, as does a target that stops being valid while the gate runs. Registered
        /// inside a Volund callback, the gate takes effect when the callback returns; a second gate with the same source
        /// is ignored with a warning. Throws <see cref="ServiceUnavailableException"/> while owner requests or damage credit
        /// are unavailable, and before Volund opens requested hits or after it closes them at shutdown.</summary>
        public static IDisposable AcceptCredit(Source owner, Func<CreditRequest,string> gate)
        {
            Api.Require(ServiceNames.OwnerRequests);
            Api.Require(CreditService);
            var requests = creditRequests ?? throw new ServiceUnavailableException(new ServiceStatus(CreditService,
                ServiceState.Disabled, null, "Requested hits are inactive."));
            return requests.Accept(owner, gate);
        }

        /// <summary>Ask the loaded owner to submit a hit. <paramref name="answered"/> runs once, on a later Volund update,
        /// with the final answer; with none by five seconds it gets <see cref="OwnerAnswerKind.NoAnswer"/> on the next
        /// update. A refusal found on this machine (invalid hit or credit, or credit too large) is answered on the next
        /// update. <paramref name="answered"/> must not be null.</summary>
        public static OwnerRequestTicket RequestHit(Character target, HitData hit, CreditTag credit, Action<OwnerAnswer> answered)
        {
            string refusal = null;
            var payload = ServiceGate.Run(CreditService, "encoding a requested hit", () => requestedHits?.Encode(target, hit, credit, out refusal), null);
            if (payload == null && refusal != null && Api.IsUsable(CreditService) && OwnerNetwork.Live is OwnerRouter router)
                return router.Refuse(refusal, answered);
            var key = ServiceGate.Run(CreditService, "identifying the requested victim", () => PeerNetwork.KeyOf(target), default);
            return OwnerRequests.Send(CreditRequests.Key, key, payload, 5, answered);
        }
    }
}
