using System;
using System.Collections.Generic;
using System.Linq;
using Volund.Contracts;
using Volund.Control;

namespace Volund.Net
{
    internal interface IOwnerWorld
    {
        double Now { get; }
        bool Available { get; }
        Guid NewId();
        long Owner(ObjectKey key);
        object Loaded(ObjectKey key);
        PeerIdentity Identity(long peer);
        void Warn(string text);
    }

    internal interface IOwnerOperation
    {
        OwnerVerdict Apply(OwnerRequest request);
    }

    internal sealed class OwnerRouter
    {
        private const int WindowCapacity = 4096;
        private sealed class Window<T>
        {
            private readonly HashSet<T> ids = new HashSet<T>();
            private readonly Queue<(T Id, double Until)> expiry = new Queue<(T, double)>();
            internal int Count => ids.Count;
            internal bool Contains(T id) => ids.Contains(id);
            internal void Remember(T id, double now)
            {
                if (ids.Add(id)) expiry.Enqueue((id, now + 10));
            }
            internal void Expire(double now)
            {
                while (expiry.Count > 0 && expiry.Peek().Until <= now) ids.Remove(expiry.Dequeue().Id);
            }
            internal void Clear() { ids.Clear(); expiry.Clear(); }
            internal void CopyFrom(Window<T> other, double now)
            {
                foreach (var (id, until) in other.expiry)
                    if (until > now && ids.Add(id)) expiry.Enqueue((id, until));
            }
        }
        // What a closed router leaves for the router that replaces it on this machine: the request IDs and offer tokens it
        // already handled, so that none of them runs again, and the identities that the other side keeps counting on.
        private sealed class Carried
        {
            internal readonly Window<Guid> Handled = new(), Executed = new(), Started = new();
            internal Dictionary<PeerConnection, (PeerIdentity Who, long Revision, bool Ack, double Next)> Identities;
            internal PeerIdentity LocalIdentity;
            internal long IdentityRevision, Session;
        }
        private Carried carried;
        // Requests a closed router on this machine had already taken from callers; a late or repeated start is dropped.
        private readonly Window<Guid> retiredStarts = new Window<Guid>();
        private sealed class Handler : IDisposable
        {
            internal OwnerRouter Router;
            internal Source Key;
            internal ConsumerFunc<OwnerRequest, object, OwnerVerdict> Callback;
            public void Dispose()
            {
                if (Router.handlers.TryGetValue(Key, out var current) && current == this) Router.handlers.Remove(Key);
            }
        }
        private sealed class Route
        {
            internal OwnerWire Request;
            internal PeerConnection Caller, Owner;
            internal Guid Token;
            internal double Started, Deadline;
            internal bool Waiting, Permitted;
            internal long WaitingOrder;
            internal double RetryAt;
            internal int Attempts;
        }
        private readonly IOwnerWorld world;
        private readonly PeerProtocol peers;
        private readonly CallbackGuard guard;
        private readonly Channel channel;
        private readonly Dictionary<Source, Handler> handlers = new Dictionary<Source, Handler>();
        private readonly Dictionary<Guid, OwnerRequestTicket> pending = new Dictionary<Guid, OwnerRequestTicket>();
        private readonly Dictionary<Guid, OwnerRequestTicket> effects = new Dictionary<Guid, OwnerRequestTicket>();
        private readonly Dictionary<Guid, Route> routes = new Dictionary<Guid, Route>();
        private readonly Dictionary<Guid, (double At, Guid Challenge)> offers = new Dictionary<Guid, (double, Guid)>();
        private readonly Window<Guid> handled = new Window<Guid>();
        private sealed class CallerBudget
        {
            internal readonly Queue<double> Starts = new();
            internal readonly Window<Guid> Finished = new();
        }
        private readonly Dictionary<PeerConnection, CallerBudget> callers = new();
        private readonly Dictionary<long, Queue<(double At, PeerConnection Caller)>> destinations = new();
        private readonly Queue<Action> submissions = new();
        private readonly Dictionary<(PeerConnection, OwnerOp, Guid, Guid), (OwnerWire Message, double Until, int Size)> outbox = new();
        private readonly Dictionary<PeerConnection, (PeerIdentity Who, long Revision, bool Ack, double Next)> identities = new();
        private PeerIdentity localIdentity;
        private long identityRevision;
        private long arrival;
        // At most 20 finals per second for ten seconds, plus eight caller routes and eight destination
        // routes. Queue rejection notices separately so overload cannot displace admitted work.
        private const int OutboxCapacity = 256;
        private const double ListenerSeconds = 60;
        private const int ListenerCapacity = 64;
        private readonly Window<Guid> executed = new Window<Guid>();
        private readonly Queue<double> sends = new Queue<double>();
        private long session;
        private bool closed;
        private readonly Dictionary<Source, IOwnerOperation> operations = new Dictionary<Source, IOwnerOperation>();
        internal delegate void Returned(OwnerAnswer answer);
        internal delegate bool StillPending();
        private readonly Queue<(OwnerWire Request, double Deadline, StillPending Valid, Returned Done)> work =
            new Queue<(OwnerWire, double, StillPending, Returned)>();
        internal void Register(Source key, IOwnerOperation operation)
        {
            if (handlers.ContainsKey(Name(key))) throw new ArgumentException("Duplicate owner handler.", nameof(key));
            operations.Add(Name(key), operation);
        }

        internal OwnerRouter(IOwnerWorld world, PeerProtocol peers, CallbackGuard guard, Action<ChannelMessage> receive = null,
            OwnerRouter previous = null)
        {
            if (previous != null && previous.carried == null) throw new InvalidOperationException("Close the previous owner router first.");
            this.world = world; this.peers = peers; this.guard = guard;
            channel = peers.Open(new Source("volund", "owner-requests.v1"), 8192, receive ?? Receive);
            session = peers.Session;
            var c = previous?.carried;
            if (c == null || c.Session != session) return;
            handled.CopyFrom(c.Handled, world.Now);
            executed.CopyFrom(c.Executed, world.Now);
            retiredStarts.CopyFrom(c.Started, world.Now);
            foreach (var pair in c.Identities) identities[pair.Key] = pair.Value;
            localIdentity = c.LocalIdentity;
            identityRevision = c.IdentityRevision;
        }
        private static Source Name(Source key) => new Source(key.PluginGuid, key.Name);
        private static bool Valid(Source key) => key.IsValid && OwnerWire.Fits(key.PluginGuid, 512) && OwnerWire.Fits(key.Name, 512);
        internal OwnerRequestTicket Refuse(string reason, Action<OwnerAnswer> answered)
        {
            var ticket = new OwnerRequestTicket(world.NewId(), this, answered, null) { Deadline = double.PositiveInfinity };
            submissions.Enqueue(() => Finish(ticket, OwnerAnswerKind.Refused, new OwnerAnswer(ticket.Id, OwnerAnswerKind.Refused, reason:reason)));
            return ticket;
        }
        internal IDisposable Handle(Source key, Func<OwnerRequest, OwnerVerdict> callback)
        {
            if (!Valid(key)) throw new ArgumentException("Invalid handler key.", nameof(key));
            var h = new Handler { Router = this, Key = Name(key), Callback = ConsumerFunc<OwnerRequest, object, OwnerVerdict>.Narrowed<OwnerRequest>(callback) };
            if (operations.ContainsKey(h.Key)) throw new ArgumentException("Reserved owner handler.", nameof(key));
            handlers.Add(h.Key, h);
            return h;
        }
        internal OwnerRequestTicket Send(Source key, ObjectKey target, byte[] payload, float seconds, Action<OwnerAnswer> answered, Action<OwnerAnswer> ended)
        {
            Trim(sends);
            var ticket = new OwnerRequestTicket(world.NewId(), this, answered, ended) { Deadline = world.Now + seconds };
            if (closed || !world.Available || peers.Local == 0 || (!peers.IsServer && !Current(peers.Server)) ||
                !Valid(key) || !target.IsValid || payload == null || payload.Length > 512 || !(seconds > 0 && seconds <= 10))
                return Later(ticket, OwnerAnswerKind.Unavailable);
            if (pending.Count >= 8 || sends.Count >= 20) return Later(ticket, OwnerAnswerKind.RateLimited);
            sends.Enqueue(world.Now);
            pending.Add(ticket.Id, ticket);
            var m = new OwnerWire { Op = OwnerOp.Start, Id = ticket.Id, Key = key, Target = target,
                Payload = (byte[])payload.Clone(), Remaining = seconds };
            submissions.Enqueue(() => Dispatch(ticket, m));
            return ticket;
        }
        private void Trim(Queue<double> times)
        {
            while (times.Count != 0 && times.Peek() <= world.Now - 1) times.Dequeue();
        }
        private OwnerRequestTicket Later(OwnerRequestTicket ticket, OwnerAnswerKind kind)
        {
            submissions.Enqueue(() => Finish(ticket, kind));
            return ticket;
        }
        private void Dispatch(OwnerRequestTicket ticket, OwnerWire m)
        {
            if (!ticket.Pending) return;
            if (world.Now >= ticket.Deadline) { Finish(ticket, OwnerAnswerKind.NoAnswer); return; }
            if (!world.Available || session != peers.Session) { Finish(ticket, OwnerAnswerKind.Unavailable); return; }
            m.Remaining = Math.Min(10, ticket.Deadline - world.Now);
            long owner = world.Owner(m.Target);
            if (!world.Available) { Finish(ticket, OwnerAnswerKind.Unavailable); return; }
            if (owner == peers.Local)
            {
                ticket.Local = true;
                if (!peers.IsServer && localIdentity.Peer != peers.Local)
                {
                    submissions.Enqueue(() => Dispatch(ticket, m));
                    return;
                }
                ticket.Token = m.Token = world.NewId();
                m.From = peers.IsServer ? world.Identity(peers.Local) : localIdentity;
                m.Requester = peers.IsServer ? peers.Connection(peers.Local) : default;
                InvokeWhenReady(m, ticket.Deadline, () => ticket.Pending, a => Finish(ticket, a.Kind, a.From(peers.Connection(peers.Local))));
            }
            else if (peers.IsServer) Start(m, default);
            else if (!Post(peers.Connection(peers.Server), m, ticket.Deadline)) Finish(ticket, OwnerAnswerKind.Unavailable);
        }
        // Retained frame sizes to one destination, for tests of the socket room accounting.
        internal int[] Retained(PeerConnection to) => outbox.Where(p => p.Key.Item1 == to).Select(p => p.Value.Size).ToArray();
        internal bool Post(PeerConnection to, OwnerWire m, double until)
        {
            var bytes = m.Encode();
            var result = channel.ToPeer(to, bytes);
            if (result != SendResult.RateLimited) return Sent(result);
            // Coalesce duplicates and bound retained frames independently per destination.
            var key = (to, m.Op, m.Id, m.Token);
            if (m.Op == OwnerOp.Final && m.Kind == OwnerAnswerKind.RateLimited)
            {
                if (outbox.Count(p => p.Key.Item1 == to && p.Value.Message.Kind == OwnerAnswerKind.RateLimited) >= 8)
                    return true; // The requester will time out if this overload notice cannot be retained.
            }
            if (outbox.ContainsKey(key) || outbox.Keys.Count(k => k.Item1 == to) < OutboxCapacity)
                outbox[key] = (m, until, peers.FrameSize(channel, bytes.Length));
            // A live destination with exhausted capacity still has the original deadline.
            return true;
        }
        private void RetrySends()
        {
            if (outbox.Count == 0) return;
            var space = new Dictionary<PeerConnection, int>();
            foreach (var pair in outbox.ToArray())
            {
                var (to, op, id, token) = pair.Key;
                var (m, until, size) = pair.Value;
                if (world.Now >= until || !peers.IsCurrent(to) ||
                    (op == OwnerOp.Offer || op == OwnerOp.Execute || op == OwnerOp.Probe) && !routes.ContainsKey(token))
                { outbox.Remove(pair.Key); continue; }
                if (!space.TryGetValue(to, out int room)) space[to] = room = peers.OutboundSpace(to.Peer);
                if (size > room) continue;
                if (op != OwnerOp.Final && op != OwnerOp.Verdict)
                    m.Remaining = Math.Min(m.Remaining, until - world.Now);
                var result = peers.Send(channel, to.Peer, m.Encode(), queueChecked: true);
                if (result != SendResult.RateLimited) outbox.Remove(pair.Key);
                if (Sent(result) && room != int.MaxValue) space[to] = Math.Max(0, room - size - PeerProtocol.SocketOverhead);
            }
        }
        private bool Current(long peer) => peers.IsCurrent(peers.Connection(peer));
        private static bool Sent(SendResult result) => result == SendResult.Sent || result == SendResult.Queued;
        private void Notify(ConsumerAction<OwnerAnswer> callback, OwnerAnswer answer)
        {
            if (callback == null) return;
            guard.Defer(() =>
            {
                callback.Notify(guard, answer, out string error);
                if (error != null) world.Warn(error);
            });
        }
        private OwnerRequestTicket Finish(OwnerRequestTicket ticket, OwnerAnswerKind kind, OwnerAnswer answer = default)
        {
            if (!ticket.Pending) return ticket;
            if (!world.Available || closed) kind = OwnerAnswerKind.Unavailable;
            if (world.Now >= ticket.Deadline && kind != OwnerAnswerKind.Unavailable) kind = OwnerAnswerKind.NoAnswer;
            if (answer.RequestId != ticket.Id || kind != answer.Kind) answer = new OwnerAnswer(ticket.Id, kind);
            ticket.Pending = false;
            pending.Remove(ticket.Id);
            var callback = ticket.Answered;
            ticket.Answered = null;
            if (kind == OwnerAnswerKind.Admitted && ticket.Ended != null)
            {
                ticket.Local = answer.OwnerSeen == peers.Local;
                ticket.OwnerPeer = answer.OwnerSeen;
                ticket.Owner = answer.Connection;
                if (effects.Count >= ListenerCapacity)
                    StopListening(effects.Values.OrderBy(t => t.ListenerUntil).First(), "Untracked");
                ticket.ListenerUntil = world.Now + ListenerSeconds;
                effects.Add(ticket.Id, ticket);
            }
            else ticket.Ended = null;
            Notify(callback, answer);
            if (ticket.EarlyEnds.TryGetValue((ticket.Owner, ticket.Token), out var early)) End(ticket, early);
            ticket.EarlyEnds.Clear();
            return ticket;
        }
        private void StopListening(OwnerRequestTicket t, string reason) =>
            End(t, new OwnerAnswer(t.Id, OwnerAnswerKind.ListenerEnded, t.OwnerPeer, reason));
        private void End(OwnerRequestTicket t, OwnerAnswer answer)
        {
            if (!effects.Remove(t.Id)) return;
            var callback = t.Ended;
            t.Ended = null;
            Notify(callback, answer);
        }
        internal void Cancel(OwnerRequestTicket t)
        {
            effects.Remove(t.Id);
            t.Ended = null;
            Finish(t, OwnerAnswerKind.Unavailable);
        }
        internal void InvokeWhenReady(OwnerWire m, double deadline, StillPending valid, Returned done)
        {
            // Native operations must execute outside protocol and consumer callbacks so ordinary health
            // rules and payments run. Public owner handlers retain their synchronous guarded dispatch.
            if (operations.ContainsKey(Name(m.Key)) && guard.InCallback)
            {
                if (work.Count < 128) work.Enqueue((m, deadline, valid, done));
                else done(new OwnerAnswer(m.Id, OwnerAnswerKind.Refused, peers.Local, "Owner queue full"));
            }
            else done(Invoke(m));
        }

        private OwnerAnswer Invoke(OwnerWire m)
        {
            long owner = world.Owner(m.Target);
            object body = owner == peers.Local ? world.Loaded(m.Target) : null;
            if (!world.Available) return new OwnerAnswer(m.Id, OwnerAnswerKind.Unavailable);
            if (body == null) return new OwnerAnswer(m.Id, OwnerAnswerKind.OwnerChanged, owner);
            operations.TryGetValue(Name(m.Key), out var operation);
            if (!handlers.TryGetValue(Name(m.Key), out var handler) && operation == null) return new OwnerAnswer(m.Id, OwnerAnswerKind.Refused, owner, "NoHandler");
            handled.Expire(world.Now);
            if (handled.Contains(m.Id) || handled.Count >= WindowCapacity)
                return new OwnerAnswer(m.Id, OwnerAnswerKind.Refused, owner, "Duplicate or full request window");
            handled.Remember(m.Id, world.Now);
            var request = new OwnerRequest(m.Id, m.From, m.Target, body, m.Payload,
                peers.IsServer && peers.IsCurrent(m.Requester) ? m.Requester : default)
                { Session = session, Token = m.Token, ReturnTo = peers.Connection(m.From.Peer) };
            OwnerVerdict verdict;
            string error = null;
            bool live = true;
            if (operation == null) live = handler.Callback.Call<object>(guard, request, null, null, null, out verdict, out error);
            else verdict = operation.Apply(request);
            if (error != null) world.Warn(error);
            if (!live || closed || error != null || (verdict.Reply?.Length ?? 0) > 512 || !OwnerWire.Fits(verdict.Reason, 512))
                return new OwnerAnswer(m.Id, OwnerAnswerKind.Refused, owner, "Handler failed");
            if (verdict.Accepted) request.Router = this;
            return new OwnerAnswer(m.Id, verdict.Accepted ? OwnerAnswerKind.Admitted : OwnerAnswerKind.Refused,
                owner, verdict.Reason ?? "", (byte[])verdict.Reply?.Clone());
        }
        internal void NotifyEnded(OwnerRequest request, string reason)
        {
            if (request?.Router != this || request.Session != peers.Session || !OwnerWire.Fits(reason, 512)) return;
            request.Router = null;
            var m = new OwnerWire { Op = OwnerOp.End, Id = request.Id, Token = request.Token, Reason = reason ?? "" };
            if (request.From.Peer == peers.Local) ReceiveEnd(m, peers.Connection(peers.Local));
            else channel.ToPeer(request.ReturnTo, m.Encode());
        }
        private void ReceiveEnd(OwnerWire m, PeerConnection sender)
        {
            var answer = new OwnerAnswer(m.Id, OwnerAnswerKind.Ended, sender.Peer, m.Reason, connection: sender);
            if (effects.TryGetValue(m.Id, out var t) && m.Token == t.Token && sender == t.Owner && peers.IsCurrent(sender)) End(t, answer);
            else if (pending.TryGetValue(m.Id, out var waiting) && waiting.Ended != null && waiting.EarlyEnds.Count < 8)
                waiting.EarlyEnds[(sender, m.Token)] = answer;
        }
        internal void Receive(ChannelMessage message) =>
            Receive(OwnerWire.Decode(message.Payload), message.Connection, message.FromServer);

        // Apply one decoded transition to this endpoint, using the channel's authenticated metadata.
        internal void Receive(OwnerWire m, PeerConnection sender, bool fromServer)
        {
            if (closed || !world.Available || session != peers.Session || m == null) return;
            if (!peers.IsCurrent(sender)) return;
            if (m.Op == OwnerOp.End) { ReceiveEnd(m, sender); return; }
            if (peers.IsServer) OnServer(m, sender);
            else if (fromServer) OnClient(m);
        }
        private void Start(OwnerWire m, PeerConnection caller)
        {
            if (!Valid(m.Key) || !m.Target.IsValid || m.Remaining <= 0) return;
            retiredStarts.Expire(world.Now);
            if (retiredStarts.Contains(m.Id)) return;
            if (!callers.TryGetValue(caller, out var budget)) callers.Add(caller, budget = new CallerBudget());
            budget.Finished.Expire(world.Now);
            if (budget.Finished.Contains(m.Id) || routes.Values.Any(r => r.Caller == caller && r.Request.Id == m.Id)) return;
            Trim(budget.Starts);
            if (budget.Starts.Count >= 20 || routes.Values.Count(r => r.Caller == caller) >= 8)
            {
                var refused = new OwnerAnswer(m.Id, OwnerAnswerKind.RateLimited);
                if (caller.Peer == 0) Finish(pending[m.Id], refused.Kind);
                else Post(caller, Answer(m.Id, default, refused, OwnerOp.Final), world.Now + m.Remaining);
                return;
            }
            budget.Starts.Enqueue(world.Now);
            long peer = caller.Peer == 0 ? peers.Local : caller.Peer;
            m.From = world.Identity(peer);
            var r = new Route { Request = m, Caller = caller, Token = world.NewId(), Started = world.Now, Deadline = caller.Peer == 0 ? pending[m.Id].Deadline : world.Now + m.Remaining };
            routes.Add(r.Token, r);
            if (m.From.Peer != peer || !OwnerWire.Fits(m.From.PlatformUser, 2048) || !OwnerWire.Fits(m.From.ReportedPlatformUser, 2048))
                Final(r, new OwnerAnswer(m.Id, OwnerAnswerKind.Unavailable));
            else if (caller.Peer == 0) WaitForDestination(r);
            else Post(caller, Packet(r, OwnerOp.Probe), r.Deadline);
        }
        private OwnerWire Packet(Route r, OwnerOp op) => new OwnerWire
        { Op = op, Id = r.Request.Id, Token = r.Token, Remaining = Math.Max(0, r.Deadline - world.Now) };
        private void WaitForDestination(Route r)
        {
            r.Waiting = true;
            r.WaitingOrder = ++arrival;
            r.Owner = default;
        }
        private void ServeDestinations()
        {
            bool anyWaiting = false;
            foreach (var r in routes.Values) anyWaiting |= r.Waiting;
            if (!anyWaiting) return;
            foreach (var group in routes.Values.Where(r => r.Waiting).ToArray().GroupBy(r => world.Owner(r.Request.Target)))
            {
                long owner = group.Key;
                if (!destinations.TryGetValue(owner, out var recent)) destinations.Add(owner, recent = new());
                while (recent.Count > 0 && recent.Peek().At <= world.Now - 1) recent.Dequeue();
                int active = routes.Values.Count(r => !r.Waiting && r.Owner.Peer == owner && owner != 0);
                var waiting = group.ToList();
                while (waiting.Count != 0 && recent.Count < 20 && active < 8)
                {
                    // A waiting caller with fewer grants in the trailing second goes first.
                    var r = waiting.OrderBy(candidate => recent.Count(g => g.Caller == candidate.Caller))
                        .ThenBy(candidate => candidate.WaitingOrder).First();
                    waiting.Remove(r);
                    recent.Enqueue((world.Now, r.Caller));
                    r.Waiting = false;
                    Forward(r, owner);
                    if (r.Owner.Peer != 0) active++;
                }
            }
        }
        private void Forward(Route r, long owner)
        {
            if (world.Now >= r.Deadline) return;
            if (!world.Available) { Final(r, new OwnerAnswer(r.Request.Id, OwnerAnswerKind.Unavailable)); return; }
            if (owner == 0 || owner == peers.Local)
            {
                r.Request.Token = r.Token;
                r.Request.Requester = r.Caller.Peer == 0 ? peers.Connection(peers.Local) : r.Caller;
                if (owner == 0) Final(r, new OwnerAnswer(r.Request.Id, OwnerAnswerKind.OwnerChanged));
                else InvokeWhenReady(r.Request, r.Deadline, () => routes.ContainsKey(r.Token) &&
                    (r.Caller.Peer == 0 || peers.IsCurrent(r.Caller)), a => Final(r, a.From(peers.Connection(peers.Local))));
                return;
            }
            routes.Remove(r.Token);
            r.Token = world.NewId();
            r.Attempts++;
            routes.Add(r.Token, r);
            r.Owner = peers.Connection(owner);
            if (!Post(r.Owner, Packet(r, OwnerOp.Offer), r.Deadline))
                Final(r, new OwnerAnswer(r.Request.Id, peers.HasLink(owner) ? OwnerAnswerKind.Unavailable : OwnerAnswerKind.OwnerLeft, owner));
        }
        private void OnServer(OwnerWire m, PeerConnection sender)
        {
            if (m.Op == OwnerOp.IdentityAck)
            {
                if (identities.TryGetValue(sender, out var stamp) && stamp.Revision == m.Seen)
                    identities[sender] = (stamp.Who, stamp.Revision, true, stamp.Next);
                return;
            }
            if (m.Op == OwnerOp.Start) { Start(m, sender); return; }
            if (!routes.TryGetValue(m.Token, out var r) || m.Id != r.Request.Id || world.Now >= r.Deadline) return;
            if (m.Op == OwnerOp.Permit && sender == r.Caller && !r.Permitted && r.Attempts == 0)
            {
                // The caller sampled its remaining time AFTER we sent Probe. This local bound
                // therefore cannot extend its deadline, even when clocks have different origins.
                r.Deadline = Math.Min(r.Deadline, r.Started + m.Remaining);
                r.Permitted = true;
                WaitForDestination(r);
            }
            else if (sender == r.Owner && r.RetryAt == 0)
            {
                if (m.Op == OwnerOp.Check)
                {
                    var exec = r.Request;
                    exec.Op = OwnerOp.Execute; exec.Token = r.Token; exec.Remaining = r.Deadline - world.Now;
                    exec.Reason = m.Reason;
                    Post(sender, exec, r.Deadline);
                }
                else if (m.Op == OwnerOp.Verdict && AllowedVerdict(m.Kind))
                {
                    if (m.Kind == OwnerAnswerKind.OwnerChanged && r.Attempts < 3)
                        r.RetryAt = world.Now + Math.Min(.5, (r.Deadline - world.Now) / 3);
                    else Final(r, new OwnerAnswer(m.Id, m.Kind, m.Kind == OwnerAnswerKind.OwnerChanged ? m.Seen : sender.Peer, m.Reason, m.Payload, sender));
                }
            }
        }
        private static bool AllowedVerdict(OwnerAnswerKind k) => k == OwnerAnswerKind.Admitted || k == OwnerAnswerKind.Refused ||
            k == OwnerAnswerKind.OwnerChanged || k == OwnerAnswerKind.Unavailable;
        private void Final(Route r, OwnerAnswer answer)
        {
            if (!routes.Remove(r.Token)) return;
            callers[r.Caller].Finished.Remember(answer.RequestId, world.Now);
            if (r.Caller.Peer == 0)
            {
                if (pending.TryGetValue(answer.RequestId, out var t))
                {
                    t.Token = r.Token;
                    Finish(t, answer.Kind, answer);
                }
                return;
            }
            var final = Answer(r.Request.Id, r.Token, answer, OwnerOp.Final);
            final.OwnerGeneration = answer.Connection.Generation;
            final.AnsweringPeer = answer.Connection.Peer;
            Post(r.Caller, final, r.Deadline);
        }
        private static OwnerWire Answer(Guid id, Guid token, OwnerAnswer answer, OwnerOp op) => new OwnerWire
        { Op = op, Id = id, Token = token, Kind = answer.Kind, Payload = answer.Reply, Reason = answer.Reason, Seen = answer.OwnerSeen };
        private void OnClient(OwnerWire m)
        {
            switch (m.Op)
            {
                case OwnerOp.Identity:
                    if (m.From.Peer != peers.Local || m.Seen < identityRevision) return;
                    identityRevision = m.Seen;
                    localIdentity = m.From;
                    m.Op = OwnerOp.IdentityAck;
                    channel.ToServer(m.Encode());
                    break;
                case OwnerOp.Probe:
                    if (pending.TryGetValue(m.Id, out var caller) && caller.Deadline > world.Now)
                    {
                        m.Op = OwnerOp.Permit;
                        m.Remaining = caller.Deadline - world.Now;
                        Post(peers.Connection(peers.Server), m, caller.Deadline);
                    }
                    break;
                case OwnerOp.Offer:
                    if (offers.ContainsKey(m.Token) || executed.Contains(m.Token) || offers.Count + executed.Count >= WindowCapacity) return;
                    var challenge = world.NewId();
                    offers.Add(m.Token, (world.Now, challenge));
                    m.Op = OwnerOp.Check;
                    m.Reason = challenge.ToString("N");
                    Post(peers.Connection(peers.Server), m, world.Now + m.Remaining);
                    break;
                case OwnerOp.Execute:
                    if (!offers.TryGetValue(m.Token, out var offer) || offer.Challenge.ToString("N") != m.Reason) return;
                    offers.Remove(m.Token);
                    if (world.Now >= offer.At + m.Remaining || !Valid(m.Key)) return;
                    executed.Remember(m.Token, world.Now);
                    var server = peers.Connection(peers.Server);
                    InvokeWhenReady(m, offer.At + m.Remaining, () => peers.IsCurrent(server), answer =>
                        Post(server, Answer(m.Id, m.Token, answer, OwnerOp.Verdict), offer.At + m.Remaining));
                    break;
                case OwnerOp.Final:
                    if (pending.TryGetValue(m.Id, out var ticket) && (AllowedVerdict(m.Kind) || m.Kind == OwnerAnswerKind.OwnerLeft || m.Kind == OwnerAnswerKind.RateLimited))
                    {
                        ticket.Token = m.Token;
                        long peer = m.AnsweringPeer;
                        var connection = peers.Connection(peer);
                        if (peer != peers.Local && peer != peers.Server && !peers.MatchesMembership(peer, m.OwnerGeneration))
                            connection = default;
                        Finish(ticket, m.Kind, new OwnerAnswer(m.Id, m.Kind, m.Seen, m.Reason, m.Payload, connection));
                    }
                    break;
            }
        }
        internal void Update()
        {
            if (session != peers.Session || !world.Available || closed)
            {
                session = peers.Session;
                foreach (var ticket in pending.Values.ToArray()) Finish(ticket, OwnerAnswerKind.Unavailable);
                foreach (var effect in effects.Values.ToArray()) StopListening(effect, "Disconnected");
                work.Clear();
                routes.Clear(); offers.Clear(); handled.Clear(); executed.Clear(); retiredStarts.Clear(); callers.Clear(); sends.Clear();
                destinations.Clear(); outbox.Clear(); identities.Clear(); localIdentity = default; identityRevision = 0;
                DrainSubmissions();
                return;
            }
            if (peers.IsServer) PublishIdentities();
            DrainSubmissions();
            Trim(sends);
            RetrySends();
            if (!guard.InCallback)
            {
                for (int i = work.Count; i > 0 && work.Count > 0; i--)
                {
                    var item = work.Dequeue();
                    if (world.Now < item.Deadline && item.Valid()) item.Done(Invoke(item.Request));
                }
            }
            // Idle frames allocate nothing: each sweep copies only what it changes, into a list kept between frames.
            if (pending.Count != 0)
            {
                scratchTickets.Clear();
                foreach (var t in pending.Values) if (t.Deadline <= world.Now) scratchTickets.Add(t);
                foreach (var t in scratchTickets) Finish(t, OwnerAnswerKind.NoAnswer);
            }
            if (effects.Count != 0)
            {
                scratchTickets.Clear();
                foreach (var t in effects.Values) scratchTickets.Add(t);
                foreach (var t in scratchTickets)
                {
                    if (!peers.IsCurrent(t.Owner)) StopListening(t, "OwnerLeft");
                    else if (world.Now >= t.ListenerUntil) StopListening(t, "ListenerExpired");
                }
            }
            if (routes.Count != 0)
            {
                scratchRoutes.Clear();
                foreach (var r in routes.Values) if (r.Deadline <= world.Now || r.Caller.Peer != 0 && !peers.IsCurrent(r.Caller)) scratchRoutes.Add(r);
                foreach (var r in scratchRoutes) routes.Remove(r.Token);
                scratchRoutes.Clear();
                foreach (var r in routes.Values) if (r.Owner.Peer != 0 && !peers.IsCurrent(r.Owner)) scratchRoutes.Add(r);
                foreach (var route in scratchRoutes) Final(route, new OwnerAnswer(route.Request.Id, OwnerAnswerKind.OwnerLeft, route.Owner.Peer));
                scratchRoutes.Clear();
                foreach (var r in routes.Values) if (r.RetryAt != 0) scratchRoutes.Add(r);
                foreach (var route in scratchRoutes)
                    if (world.Now >= route.RetryAt || world.Owner(route.Request.Target) != route.Owner.Peer)
                    {
                        route.RetryAt = 0;
                        WaitForDestination(route);
                    }
                scratchRoutes.Clear();
            }
            if (offers.Count != 0)
            {
                scratchIds.Clear();
                foreach (var pair in offers) if (pair.Value.At + 10 <= world.Now) scratchIds.Add(pair.Key);
                foreach (var token in scratchIds) offers.Remove(token);
            }
            ServeDestinations();
            if (callers.Count != 0)
            {
                scratchConnections.Clear();
                foreach (var caller in callers.Keys) if (caller.Peer != 0 && !peers.IsCurrent(caller)) scratchConnections.Add(caller);
                foreach (var caller in scratchConnections) callers.Remove(caller);
            }
            if (destinations.Count != 0)
            {
                scratchPeers.Clear();
                foreach (var pair in destinations)
                {
                    double last = double.NegativeInfinity;
                    foreach (var grant in pair.Value) last = grant.At;
                    if (pair.Value.Count == 0 || last <= world.Now - 1) scratchPeers.Add(pair.Key);
                }
                foreach (long dest in scratchPeers) destinations.Remove(dest);
            }
            executed.Expire(world.Now);
            handled.Expire(world.Now);
            retiredStarts.Expire(world.Now);
        }
        private readonly List<OwnerRequestTicket> scratchTickets = new();
        private readonly List<Route> scratchRoutes = new();
        private readonly List<Guid> scratchIds = new();
        private readonly List<PeerConnection> scratchConnections = new();
        private readonly List<long> scratchPeers = new();
        private void PublishIdentities()
        {
            if (identities.Count != 0)
            {
                scratchConnections.Clear();
                foreach (var c in identities.Keys) if (!peers.IsCurrent(c)) scratchConnections.Add(c);
                foreach (var old in scratchConnections) identities.Remove(old);
            }
            peers.FillReady(scratchPeers);
            foreach (long peer in scratchPeers)
            {
                var c = peers.Connection(peer);
                identities.TryGetValue(c, out var previous);
                if (world.Now < previous.Next) continue;
                var who = world.Identity(peer);
                bool changed = !who.Equals(previous.Who);
                long revision = changed ? previous.Revision + 1 : previous.Revision;
                bool ack = !changed && previous.Ack;
                if (!ack && who.Peer == peer && OwnerWire.Fits(who.PlatformUser, 2048) && OwnerWire.Fits(who.ReportedPlatformUser, 2048))
                    channel.ToPeer(c, new OwnerWire { Id = world.NewId(), Op = OwnerOp.Identity, From = who, Seen = revision }.Encode());
                identities[c] = (who, revision, ack, world.Now + 1);
            }
        }
        private void DrainSubmissions()
        {
            for (int n = submissions.Count; n > 0 && submissions.Count > 0; n--) submissions.Dequeue()();
        }
        internal void Close()
        {
            if (!closed) carried = Carry();
            closed = true;
            channel.Dispose();
            Update();
            handlers.Clear(); operations.Clear();
        }

        // Before the close clears them. Every window keeps its own ten-second expiry.
        private Carried Carry()
        {
            var c = new Carried { Identities = new(identities), LocalIdentity = localIdentity, IdentityRevision = identityRevision, Session = session };
            c.Handled.CopyFrom(handled, world.Now);
            c.Executed.CopyFrom(executed, world.Now);
            foreach (var token in offers.Keys) c.Executed.Remember(token, world.Now);
            c.Started.CopyFrom(retiredStarts, world.Now);
            foreach (var r in routes.Values) c.Started.Remember(r.Request.Id, world.Now);
            foreach (var budget in callers.Values) c.Started.CopyFrom(budget.Finished, world.Now);
            return c;
        }
    }
}
