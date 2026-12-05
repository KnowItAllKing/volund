using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Net;

namespace Volund
{
    public sealed partial class BodyHoldScope
    {
        private sealed class Driver
        {
            internal object Body;
            internal ObjectKey Key;
            internal bool Started;
            internal BodyLease Lease;
            internal HoldFrame Prepared, Live;
            internal byte[] Note;
            internal IReadOnlyList<HoldSnapshot> Steps;
            internal double Until, NextReady;
        }
        private readonly Dictionary<ObjectKey, Driver> drivers = new Dictionary<ObjectKey, Driver>();
        // Keep a revision fence until every live or preparation message already in flight
        // is too old to use the owner's monotonic confirmation stamp.
        private readonly Dictionary<ObjectKey, (long Revision, Guid Closed, double Until)> versions =
            new Dictionary<ObjectKey, (long, Guid, double)>();
        private readonly Dictionary<ObjectKey, (long Revision, string Reason)> refused = new Dictionary<ObjectKey, (long, string)>();
        private readonly Dictionary<ObjectKey, long> revoked = new Dictionary<ObjectKey, long>();
        // Targets renewed while their body was not loaded here, until that renewal's validity ends: the rebuilt
        // body asks for its terms once it is loaded and carries this scope's live note, instead of waiting for the
        // next renewal.
        private readonly Dictionary<ObjectKey, double> unloaded = new Dictionary<ObjectKey, double>();
        private void Owner(HoldFrame f)
        {
            if (f.Op == HoldOp.Revoke)
            {
                // A revocation addresses a previous grant, even after local ownership changed.
                versions.TryGetValue(f.Target, out var version);
                if (version.Revision <= f.Revision)
                {
                    if (drivers.TryGetValue(f.Target, out var driver) && driver.Live?.Id == f.Id &&
                        driver.Live.Revision <= f.Revision) Drop(f.Target);
                    // The old owner may still see itself as owner. Publishing a data
                    // revision here could overwrite the game's newer owner assignment.
                    World.Remove(f.Target, f.Id, publish: false);
                    versions[f.Target] = (f.Revision, default, World.Now + confirm);
                    revoked[f.Target] = f.Revision;
                }
                channel.ToServer(f.Copy(HoldOp.Revoked).Encode());
                return;
            }
            if (f.Op != HoldOp.Offer && f.Op != HoldOp.Live && f.Op != HoldOp.Empty) return;
            if (!f.Target.IsValid || f.Id == Guid.Empty || World.Owner(f.Target) != Peers.Local) return;
            var body = World.Loaded(f.Target);
            versions.TryGetValue(f.Target, out var last);
            drivers.TryGetValue(f.Target, out var d);
            if (revoked.TryGetValue(f.Target, out var floor) && f.Revision <= floor) return;
            if (f.Revision < last.Revision || f.ProbeEpoch != service.ProbeEpoch || f.Probe < 0 ||
                service.LastProbe < f.Probe || World.Now >= f.Probe + confirm) return;
            double until = f.Probe + Math.Min(confirm, f.ConfirmFor);
            if (f.Op == HoldOp.Empty)
            {
                if (World.Now >= until) return;
                refused.Remove(f.Target);
                versions[f.Target] = (f.Revision, f.Id, World.Now + confirm);
                Drop(f.Target);
                // A revocation may already have erased this field without publishing.
                // The current owner's first authoritative clear publishes its absence.
                bool firstClear = last.Revision != f.Revision || last.Closed != f.Id;
                World.Remove(f.Target, f.Id, publish: firstClear, confirmAbsence: firstClear);
                channel.ToServer(f.Copy(HoldOp.Seen).Encode());
                return;
            }
            service.Know(f.Id, RetireSeconds);
            if (body == null || last.Closed == f.Id) return;
            if (f.Op == HoldOp.Live && (!(World.WorldTime < f.Deadline) || World.Now >= until)) return;
            if (d != null && (!ReferenceEquals(body, d.Body) || !d.Lease.IsActive || World.Now >= d.Until))
            { Drop(f.Target); d = null; }
            if (f.Op == HoldOp.Offer)
            {
                if (d?.Live != null) return;
                if (d?.Prepared?.Id == f.Id)
                {
                    if (World.Now >= d.NextReady) SendReady(d);
                    return;
                }
                if (d != null) return;
                d = Claim(body, f);
                if (d == null) { Reject(f, HoldOp.Decline, "Body claim refused"); return; }
                var who = new PeerIdentity(f.Requester, "", "", PeerBackend.Other, f.Player, default);
                if (!reserve.Call(service.Guard, new HoldRequest(f, who), body, CurrentDriver, d, out var result, out var error) ||
                    result.Data == null || result.Data.Length > 1024 || error != null)
                { Drop(f.Target); Reject(f, HoldOp.Decline, Consumer(error ?? result.Reason) ?? "Preparation refused"); return; }
                // Before payment: a hold whose pause cannot be had is refused here and never charged.
                if (!Pause(d)) { Drop(f.Target); Reject(f, HoldOp.Decline, HoldOutcome.PauseRefused); return; }
                versions[f.Target] = (f.Revision, default, World.Now + confirm);
                d.Prepared = f.Copy(HoldOp.Ready).WithoutData();
                d.Prepared.Data = (byte[])result.Data.Clone();
                SendReady(d);
                return;
            }

            if (refused.TryGetValue(f.Target, out var failureAt) && failureAt.Revision == f.Revision)
            {
                Reject(f, HoldOp.Rejected, failureAt.Reason);
                return;
            }
            if (d?.Live?.Id == f.Id && d.Live.Revision == f.Revision)
            {
                World.Observed(f.Id, f.Deadline);
                d.Until = Math.Max(d.Until, until);
                ReportStart(f, d, retry: true);
                return;
            }
            if (d != null && d.Prepared?.Id != f.Id) { Drop(f.Target); d = null; }
            bool restoring = d == null;
            d ??= Claim(body, f);
            if (d == null) return;
            var snapshot = new HoldSnapshot(f);
            if (restoring && (!restore.Call(service.Guard, snapshot, body, CurrentDriver, d, out var ok, out var failure) || !ok || failure != null))
            {
                Drop(f.Target);
                refused[f.Target] = (f.Revision, Consumer(failure) ?? "Restoration refused");
                Reject(f, HoldOp.Rejected, refused[f.Target].Reason);
                return;
            }
            // A new claim after a handoff or rebuild takes the pause again, or the hold ends with the named answer.
            if (restoring && !Pause(d))
            {
                Drop(f.Target);
                refused[f.Target] = (f.Revision, HoldOutcome.PauseRefused);
                Reject(f, HoldOp.Rejected, HoldOutcome.PauseRefused);
                return;
            }
            if (!d.Lease.Activate()) { Drop(f.Target); return; }
            versions[f.Target] = (f.Revision, default, World.Now + confirm);
            World.Observed(f.Id, f.Deadline);
            d.Live = f;
            d.Steps = Array.AsReadOnly(new[] { snapshot });
            d.Until = until;
            d.Note = HoldNote.Encode(f, scopeId);
            PublishChangedNote(d);
            // The first applied physics command supplies the start receipt.
        }
        internal void Renew(HoldFrame f)
        {
            if (disposed || closing || World.Owner(f.Target) != Peers.Local ||
                f.ProbeEpoch != service.ProbeEpoch || f.Probe < 0 || f.Probe > service.LastProbe ||
                World.Now >= f.Probe + Math.Min(confirm, f.ConfirmFor)) return;
            double until = f.Probe + Math.Min(confirm, f.ConfirmFor);
            if (World.Loaded(f.Target) == null)
            {
                unloaded[f.Target] = unloaded.TryGetValue(f.Target, out var known) ? Math.Max(known, until) : until;
                return;
            }
            unloaded.Remove(f.Target);
            if (drivers.TryGetValue(f.Target, out var d) && CurrentDriver(d) && d.Live?.Id == f.Id &&
                d.Live.Revision == f.Revision && World.WorldTime < d.Live.Deadline && World.Now < d.Until)
            {
                d.Until = Math.Max(d.Until, until);
                // A newer whole-object update can displace the owner's note.
                PublishChangedNote(d);
                return;
            }
            f.Op = HoldOp.Refresh;
            channel.ToServer(f.Encode());
        }

        private void PublishChangedNote(Driver driver)
        {
            if (!driver.Note.AsSpan().SequenceEqual(World.Read(driver.Key, HoldNote.Name)))
                World.Write(driver.Body, HoldNote.Name, driver.Note);
        }

        private void SendReady(Driver d)
        {
            d.NextReady = World.Now + resend;
            channel.ToServer(d.Prepared.Encode());
        }
        private void ReportStart(HoldFrame f, Driver d, bool retry = false)
        {
            if (d.Lease.CommandsApplied == 0 || d.Started && !retry) return;
            d.Started = true;
            channel.ToServer(f.Copy(HoldOp.Started).WithoutData().Encode());
        }
        private void Reject(HoldFrame f, HoldOp op, string reason)
        {
            var answer = f.Copy(op);
            answer.Data = answer.Payload = Array.Empty<byte>();
            answer.Reason = reason;
            channel.ToServer(answer.Encode());
        }
        // The pause applies to a creature only; a loose body has no locomotion to pause.
        private bool Pause(Driver d) => !pause || !(d.Lease.Subject.Adapter is IBodyLocomotion) || d.Lease.PauseLocomotion();
        // A consumer's text never reads as the library's named pause refusal.
        private static string Consumer(string reason) => reason == HoldOutcome.PauseRefused ? "Preparation refused" : reason;
        private bool CurrentDriver(Driver d) => !disposed && World.Available && d.Lease.IsActive && World.Owner(d.Key) == Peers.Local &&
            ReferenceEquals(World.Loaded(d.Key), d.Body);
        private Driver Claim(object body, HoldFrame f)
        {
            var d = new Driver { Body = body, Key = f.Target, Until = World.Now + 3 * prepare };
            d.Lease = World.Claim(body, source, (frame, dt) =>
            {
                if (!CurrentDriver(d) || d.Live == null || World.Now >= d.Until || World.WorldTime >= d.Live.Deadline)
                {
                    d.Lease.Dispose();
                    return Vector3.Zero;
                }
                return rules.Step(frame, dt, d.Steps);
            });
            if (d.Lease == null) return null;
            d.Lease.DeferControlUntilActivation();
            if (stopSpin) d.Lease.SuppressSpinWhileDriven();
            drivers.Add(f.Target, d);
            return d;
        }
        private void Drop(ObjectKey key)
        {
            if (drivers.Remove(key, out var d)) d.Lease.Dispose();
        }
        private void TickOwner()
        {
            if (versions.Count != 0) foreach (var pair in versions.ToArray())
                if (!drivers.ContainsKey(pair.Key) && World.Now >= pair.Value.Until)
                {
                    versions.Remove(pair.Key);
                    refused.Remove(pair.Key);
                    revoked.Remove(pair.Key);
                }
            if (drivers.Count != 0) foreach (var pair in drivers.ToArray())
            {
                var d = pair.Value;
                if (d.Live != null && World.WorldTime >= d.Live.Deadline)
                {
                    versions[pair.Key] = (d.Live.Revision, d.Live.Id, double.PositiveInfinity);
                    World.Remove(pair.Key, d.Live.Id, publish: false);
                    Drop(pair.Key);
                    continue;
                }
                if (!CurrentDriver(d) || World.Now >= d.Until)
                {
                    Drop(pair.Key);
                    if (d.Live != null && World.Owner(pair.Key) == Peers.Local && World.Loaded(pair.Key) != null)
                    {
                        unloaded.Remove(pair.Key);
                        channel.ToServer(d.Live.Copy(HoldOp.Refresh).WithoutData().Encode());
                    }
                    continue;
                }
                if (d.Live != null) ReportStart(d.Live, d);
            }
            if (unloaded.Count != 0) foreach (var pair in unloaded.ToArray())
            {
                if (World.Now >= pair.Value) { unloaded.Remove(pair.Key); continue; }
                if (World.Loaded(pair.Key) == null || World.Owner(pair.Key) != Peers.Local) continue;
                // A current live driver already has the terms.
                if (drivers.TryGetValue(pair.Key, out var d) && d.Live != null && CurrentDriver(d)) { unloaded.Remove(pair.Key); continue; }
                // Once only: the same frame a consumer's Refresh sends, from the rebuilt body's live note. Until this
                // scope's note is readable and the frame goes out, keep the reminder to its expiry.
                if (Refresh(pair.Key)) unloaded.Remove(pair.Key);
            }
        }
    }
}
