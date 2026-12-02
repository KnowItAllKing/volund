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
        private Guid probeEpoch;
        private double lastProbe = -1, nextProbe;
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
            if (f.Op == HoldOp.Empty)
            {
                if (f.Revision < last.Revision) return;
                refused.Remove(f.Target);
                versions[f.Target] = (f.Revision, f.Id, World.Now + confirm);
                Drop(f.Target);
                World.Remove(f.Target, f.Id);
                channel.ToServer(f.Copy(HoldOp.Seen).Encode());
                return;
            }
            if (body == null) return;
            if (revoked.TryGetValue(f.Target, out var floor) && f.Revision <= floor) return;
            if (f.Revision < last.Revision || last.Closed == f.Id || f.ProbeEpoch != probeEpoch || f.Probe < 0 ||
                lastProbe < f.Probe || World.Now >= f.Probe + confirm) return;
            double until = f.Probe + Math.Min(confirm, f.ConfirmFor);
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
                { Drop(f.Target); Reject(f, HoldOp.Decline, error ?? result.Reason ?? "Preparation refused"); return; }
                versions[f.Target] = (f.Revision, default, World.Now + confirm);
                d.Prepared = f.Copy(HoldOp.Ready);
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
                AnswerLive(f, d);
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
                refused[f.Target] = (f.Revision, failure ?? "Restoration refused");
                Reject(f, HoldOp.Rejected, refused[f.Target].Reason);
                return;
            }
            if (!d.Lease.Activate()) { Drop(f.Target); return; }
            versions[f.Target] = (f.Revision, default, World.Now + confirm);
            World.Observed(f.Id, f.Deadline);
            d.Live = f;
            d.Steps = Array.AsReadOnly(new[] { snapshot });
            d.Until = until;
            World.Write(body, HoldNote.Name, HoldNote.Encode(f, scopeId));
            // The first applied physics command supplies the start receipt.
        }
        internal void Renew(HoldFrame f)
        {
            if (disposed || closing || World.Owner(f.Target) != Peers.Local || World.Loaded(f.Target) == null ||
                f.ProbeEpoch != probeEpoch || f.Probe < 0 || f.Probe > lastProbe ||
                World.Now >= f.Probe + Math.Min(confirm, f.ConfirmFor)) return;
            if (drivers.TryGetValue(f.Target, out var d) && CurrentDriver(d) && d.Live?.Id == f.Id &&
                d.Live.Revision == f.Revision && World.WorldTime < d.Live.Deadline && World.Now < d.Until)
            {
                d.Until = Math.Max(d.Until, f.Probe + Math.Min(confirm, f.ConfirmFor));
                return;
            }
            f.Op = HoldOp.Refresh;
            channel.ToServer(f.Encode());
        }

        private void SendReady(Driver d)
        {
            d.NextReady = World.Now + resend;
            channel.ToServer(d.Prepared.Encode());
        }
        private void AnswerLive(HoldFrame f, Driver d)
        {
            var answer = f.Copy(d.Lease.CommandsApplied > 0 ? HoldOp.Started : HoldOp.Seen);
            answer.Payload = answer.Data = Array.Empty<byte>();
            channel.ToServer(answer.Encode());
        }
        private void Reject(HoldFrame f, HoldOp op, string reason)
        {
            var answer = f.Copy(op);
            answer.Data = answer.Payload = Array.Empty<byte>();
            answer.Reason = reason;
            channel.ToServer(answer.Encode());
        }
        private bool CurrentDriver(Driver d) => !disposed && d.Lease.IsActive && World.Owner(d.Key) == Peers.Local &&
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
            drivers.Add(f.Target, d);
            return d;
        }
        private void Drop(ObjectKey key)
        {
            if (drivers.Remove(key, out var d)) d.Lease.Dispose();
        }
        private void TickOwner()
        {
            if (Peers.Connection(Peers.Server).Peer != 0 && World.Now >= nextProbe)
            {
                if (probeEpoch == Guid.Empty) probeEpoch = World.NewId();
                lastProbe = World.Now;
                nextProbe = World.Now + Math.Min(.25, confirm / 4);
                channel.ToServer(new HoldFrame { Op = HoldOp.Probe, Session = Peers.Server, WorldUid = World.WorldUid, ProbeEpoch = probeEpoch, Probe = lastProbe }.Encode());
            }
            foreach (var pair in versions.ToArray())
                if (!drivers.ContainsKey(pair.Key) && World.Now >= pair.Value.Until)
                {
                    versions.Remove(pair.Key);
                    refused.Remove(pair.Key);
                    revoked.Remove(pair.Key);
                }
            foreach (var pair in drivers.ToArray())
            {
                var d = pair.Value;
                if (d.Live != null && World.WorldTime >= d.Live.Deadline)
                {
                    versions[pair.Key] = (d.Live.Revision, d.Live.Id, double.PositiveInfinity);
                    if (CurrentDriver(d)) World.Remove(pair.Key, d.Live.Id);
                    Drop(pair.Key);
                    continue;
                }
                if (!CurrentDriver(d) || World.Now >= d.Until)
                {
                    Drop(pair.Key);
                    if (d.Live != null && World.Owner(pair.Key) == Peers.Local && World.Loaded(pair.Key) != null)
                        channel.ToServer(d.Live.Copy(HoldOp.Refresh).WithoutData().Encode());
                    continue;
                }
                if (d.Live != null && !d.Started && d.Lease.CommandsApplied > 0)
                {
                    d.Started = true;
                    AnswerLive(d.Live, d);
                }
            }
        }
    }
}
