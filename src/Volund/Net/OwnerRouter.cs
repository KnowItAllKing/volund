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
        }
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
        private readonly Window<(PeerConnection, Guid)> finished = new Window<(PeerConnection, Guid)>();
        private readonly Window<Guid> executed = new Window<Guid>();
        private readonly Queue<double> sends = new Queue<double>();
        private long session;
        private bool closed;
        private readonly Dictionary<Source, IOwnerOperation> operations = new Dictionary<Source, IOwnerOperation>();
        private delegate void Returned(OwnerAnswer answer);
        private delegate bool StillPending();
        private readonly Queue<(OwnerWire Request, double Deadline, StillPending Valid, Returned Done)> work =
            new Queue<(OwnerWire, double, StillPending, Returned)>();
        internal void Register(Source key, IOwnerOperation operation)
        {
            if (handlers.ContainsKey(Name(key))) throw new ArgumentException("Duplicate owner handler.", nameof(key));
            operations.Add(Name(key), operation);
        }

        internal OwnerRouter(IOwnerWorld world, PeerProtocol peers, CallbackGuard guard, Action<ChannelMessage> receive = null)
        {
            this.world = world; this.peers = peers; this.guard = guard;
            channel = peers.Open(new Source("volund", "owner-requests.v1"), 8192, receive ?? Receive);
            session = peers.Session;
        }
        private static Source Name(Source key) => new Source(key.PluginGuid, key.Name);
        private static bool Valid(Source key) => key.IsValid && OwnerWire.Fits(key.PluginGuid, 512) && OwnerWire.Fits(key.Name, 512);
        internal OwnerRequestTicket Refuse(string reason, Action<OwnerAnswer> answered)
        {
            var ticket = new OwnerRequestTicket(world.NewId(), this, answered, null) { Deadline = double.PositiveInfinity };
            return Finish(ticket, OwnerAnswerKind.Refused, new OwnerAnswer(ticket.Id, OwnerAnswerKind.Refused, reason:reason));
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
            Update();
            var ticket = new OwnerRequestTicket(world.NewId(), this, answered, ended) { Deadline = world.Now + seconds };
            if (closed || !world.Available || peers.Local == 0 || (!peers.IsServer && !Current(peers.Server)) ||
                !Valid(key) || !target.IsValid || payload == null || payload.Length > 512 || !(seconds > 0 && seconds <= 10))
                return Finish(ticket, OwnerAnswerKind.Unavailable);
            if (pending.Count >= 8 || sends.Count >= 20) return Finish(ticket, OwnerAnswerKind.RateLimited);
            sends.Enqueue(world.Now);
            pending.Add(ticket.Id, ticket);
            var m = new OwnerWire { Op = OwnerOp.Start, Id = ticket.Id, Key = key, Target = target,
                Payload = (byte[])payload.Clone(), Remaining = seconds };
            guard.Defer(() => Dispatch(ticket, m));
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
                ticket.Token = m.Token = world.NewId();
                m.From = world.Identity(peers.Local);
                InvokeWhenReady(m, ticket.Deadline, () => ticket.Pending, a => Finish(ticket, a.Kind, a));
            }
            else if (peers.IsServer) Start(m, default);
            else if (!Sent(channel.ToServer(m.Encode()))) Finish(ticket, OwnerAnswerKind.Unavailable);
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
                ticket.Owner = peers.Connection(answer.OwnerSeen);
                effects.Add(ticket.Id, ticket);
            }
            else ticket.Ended = null;
            Notify(callback, answer);
            if (ticket.EarlyEnds.TryGetValue((ticket.Owner, ticket.Token), out var early)) End(ticket, early);
            ticket.EarlyEnds.Clear();
            return ticket;
        }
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
        private void InvokeWhenReady(OwnerWire m, double deadline, StillPending valid, Returned done)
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
            var request = new OwnerRequest(m.Id, m.From, m.Target, body, m.Payload)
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
            var answer = new OwnerAnswer(m.Id, OwnerAnswerKind.Ended, sender.Peer, m.Reason);
            if (effects.TryGetValue(m.Id, out var t) && m.Token == t.Token && sender == t.Owner && peers.IsCurrent(sender)) End(t, answer);
            else if (pending.TryGetValue(m.Id, out var waiting) && waiting.Ended != null && waiting.EarlyEnds.Count < 8)
                waiting.EarlyEnds[(sender, m.Token)] = answer;
        }
        internal void Receive(ChannelMessage message)
        {
            if (closed || !world.Available || session != peers.Session) return;
            var m = OwnerWire.Decode(message.Payload);
            if (m == null) return;
            var sender = message.Connection;
            if (!peers.IsCurrent(sender)) return;
            if (m.Op == OwnerOp.End) { ReceiveEnd(m, sender); return; }
            if (peers.IsServer) OnServer(m, sender);
            else if (message.FromServer) OnClient(m);
        }
        private void Start(OwnerWire m, PeerConnection caller)
        {
            if (!Valid(m.Key) || !m.Target.IsValid || m.Remaining <= 0 ||
                finished.Contains((caller, m.Id)) || finished.Count + routes.Count >= WindowCapacity ||
                routes.Values.Any(r => r.Caller == caller && r.Request.Id == m.Id) ||
                routes.Values.Count(r => r.Caller == caller) >= 8) return;
            long peer = caller.Peer == 0 ? peers.Local : caller.Peer;
            m.From = world.Identity(peer);
            var r = new Route { Request = m, Caller = caller, Token = world.NewId(), Started = world.Now, Deadline = caller.Peer == 0 ? pending[m.Id].Deadline : world.Now + m.Remaining };
            routes.Add(r.Token, r);
            if (m.From.Peer != peer || !OwnerWire.Fits(m.From.PlatformUser, 2048) || !OwnerWire.Fits(m.From.ReportedPlatformUser, 2048))
                Final(r, new OwnerAnswer(m.Id, OwnerAnswerKind.Unavailable));
            else if (caller.Peer == 0) Forward(r);
            else channel.ToPeer(caller, Packet(r, OwnerOp.Probe).Encode());
        }
        private OwnerWire Packet(Route r, OwnerOp op) => new OwnerWire
        { Op = op, Id = r.Request.Id, Token = r.Token, Remaining = Math.Max(0, r.Deadline - world.Now) };
        private void Forward(Route r)
        {
            if (world.Now >= r.Deadline) return;
            long owner = world.Owner(r.Request.Target);
            if (!world.Available) { Final(r, new OwnerAnswer(r.Request.Id, OwnerAnswerKind.Unavailable)); return; }
            if (owner == 0 || owner == peers.Local)
            {
                r.Request.Token = r.Token;
                if (owner == 0) Final(r, new OwnerAnswer(r.Request.Id, OwnerAnswerKind.OwnerChanged));
                else InvokeWhenReady(r.Request, r.Deadline, () => routes.ContainsKey(r.Token) &&
                    (r.Caller.Peer == 0 || peers.IsCurrent(r.Caller)), a => Final(r, a));
                return;
            }
            routes.Remove(r.Token);
            r.Token = world.NewId();
            r.Attempts++;
            routes.Add(r.Token, r);
            r.Owner = peers.Connection(owner);
            if (!Sent(channel.ToPeer(r.Owner, Packet(r, OwnerOp.Offer).Encode())))
                Final(r, new OwnerAnswer(r.Request.Id, OwnerAnswerKind.Unavailable, owner));
        }
        private void OnServer(OwnerWire m, PeerConnection sender)
        {
            if (m.Op == OwnerOp.Start) { Start(m, sender); return; }
            if (!routes.TryGetValue(m.Token, out var r) || m.Id != r.Request.Id || world.Now >= r.Deadline) return;
            if (m.Op == OwnerOp.Permit && sender == r.Caller && r.Attempts == 0)
            {
                // The caller sampled its remaining time AFTER we sent Probe. This local bound
                // therefore cannot extend its deadline, even when clocks have different origins.
                r.Deadline = Math.Min(r.Deadline, r.Started + m.Remaining);
                Forward(r);
            }
            else if (sender == r.Owner)
            {
                if (m.Op == OwnerOp.Check)
                {
                    var exec = r.Request;
                    exec.Op = OwnerOp.Execute; exec.Token = r.Token; exec.Remaining = r.Deadline - world.Now;
                    exec.Reason = m.Reason;
                    channel.ToPeer(sender, exec.Encode());
                }
                else if (m.Op == OwnerOp.Verdict && AllowedVerdict(m.Kind))
                {
                    if (m.Kind == OwnerAnswerKind.OwnerChanged && r.Attempts < 3) Forward(r);
                    else Final(r, new OwnerAnswer(m.Id, m.Kind, m.Kind == OwnerAnswerKind.OwnerChanged ? m.Seen : sender.Peer, m.Reason, m.Payload));
                }
            }
        }
        private static bool AllowedVerdict(OwnerAnswerKind k) => k == OwnerAnswerKind.Admitted || k == OwnerAnswerKind.Refused ||
            k == OwnerAnswerKind.OwnerChanged || k == OwnerAnswerKind.Unavailable;
        private void Final(Route r, OwnerAnswer answer)
        {
            routes.Remove(r.Token);
            finished.Remember((r.Caller, answer.RequestId), world.Now);
            if (r.Caller.Peer == 0)
            {
                if (pending.TryGetValue(answer.RequestId, out var t))
                {
                    t.Token = r.Token;
                    Finish(t, answer.Kind, answer);
                }
                return;
            }
            channel.ToPeer(r.Caller, Answer(r.Request.Id, r.Token, answer, OwnerOp.Final).Encode());
        }
        private static OwnerWire Answer(Guid id, Guid token, OwnerAnswer answer, OwnerOp op) => new OwnerWire
        { Op = op, Id = id, Token = token, Kind = answer.Kind, Payload = answer.Reply, Reason = answer.Reason, Seen = answer.OwnerSeen };
        private void OnClient(OwnerWire m)
        {
            switch (m.Op)
            {
                case OwnerOp.Probe:
                    if (pending.TryGetValue(m.Id, out var caller) && caller.Deadline > world.Now)
                    {
                        m.Op = OwnerOp.Permit;
                        m.Remaining = caller.Deadline - world.Now;
                        channel.ToServer(m.Encode());
                    }
                    break;
                case OwnerOp.Offer:
                    if (offers.ContainsKey(m.Token) || executed.Contains(m.Token) || offers.Count + executed.Count >= WindowCapacity) return;
                    var challenge = world.NewId();
                    offers.Add(m.Token, (world.Now, challenge));
                    m.Op = OwnerOp.Check;
                    m.Reason = challenge.ToString("N");
                    channel.ToServer(m.Encode());
                    break;
                case OwnerOp.Execute:
                    if (!offers.TryGetValue(m.Token, out var offer) || offer.Challenge.ToString("N") != m.Reason) return;
                    offers.Remove(m.Token);
                    if (world.Now >= offer.At + m.Remaining || !Valid(m.Key)) return;
                    executed.Remember(m.Token, world.Now);
                    var server = peers.Connection(peers.Server);
                    InvokeWhenReady(m, offer.At + m.Remaining, () => peers.IsCurrent(server), answer =>
                        channel.ToPeer(server, Answer(m.Id, m.Token, answer, OwnerOp.Verdict).Encode()));
                    break;
                case OwnerOp.Final:
                    if (pending.TryGetValue(m.Id, out var ticket) && AllowedVerdict(m.Kind))
                    {
                        ticket.Token = m.Token;
                        Finish(ticket, world.Now >= ticket.Deadline ? OwnerAnswerKind.NoAnswer : m.Kind,
                            new OwnerAnswer(m.Id, m.Kind, m.Seen, m.Reason, m.Payload));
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
                work.Clear(); effects.Clear(); routes.Clear(); offers.Clear(); handled.Clear(); executed.Clear(); finished.Clear(); sends.Clear();
                return;
            }
            if (!guard.InCallback)
            {
                for (int i = work.Count; i > 0 && work.Count > 0; i--)
                {
                    var item = work.Dequeue();
                    if (world.Now < item.Deadline && item.Valid()) item.Done(Invoke(item.Request));
                }
            }
            if (sends.Count == 0 && pending.Count == 0 && effects.Count == 0 && routes.Count == 0 &&
                offers.Count == 0 && handled.Count == 0 && finished.Count == 0 && executed.Count == 0) return;
            while (sends.Count > 0 && sends.Peek() <= world.Now - 1) sends.Dequeue();
            foreach (var t in pending.Values.Where(t => t.Deadline <= world.Now).ToArray()) Finish(t, OwnerAnswerKind.NoAnswer);
            foreach (var t in effects.Values.Where(t => !t.Local && !peers.IsCurrent(t.Owner)).ToArray()) effects.Remove(t.Id);
            foreach (var r in routes.Values.Where(r => r.Deadline <= world.Now || r.Caller.Peer != 0 && !peers.IsCurrent(r.Caller)).ToArray()) routes.Remove(r.Token);
            foreach (var route in routes.Values.Where(r => r.Owner.Peer != 0 && !peers.IsCurrent(r.Owner)).ToArray())
                Final(route, new OwnerAnswer(route.Request.Id, OwnerAnswerKind.Unavailable));
            foreach (var token in offers.Where(k => k.Value.At + 10 <= world.Now).Select(k => k.Key).ToArray()) offers.Remove(token);
            finished.Expire(world.Now);
            executed.Expire(world.Now);
            handled.Expire(world.Now);
        }
        internal void Close()
        {
            closed = true;
            channel.Dispose();
            Update();
            handlers.Clear(); operations.Clear();
        }
    }
}
