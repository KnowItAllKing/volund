using System;
using System.Collections.Generic;

namespace Volund.Net
{
    internal sealed class PeerTable<TPeer, TConnection> where TConnection : class
    {
        private const double RelinkSeconds = 1;
        private readonly Dictionary<long, TConnection> connected = new Dictionary<long, TConnection>();
        private readonly List<long> departed = new List<long>();
        private readonly Dictionary<TConnection, double> unlinkedAt = new Dictionary<TConnection, double>();
        private readonly List<TConnection> released = new List<TConnection>();
        private readonly Func<TPeer, bool> ready;
        private readonly Func<TConnection, bool> open;
        private readonly Func<TPeer, long> numberOf;
        private readonly Func<TPeer, TConnection> connectionOf;
        private readonly Action<long, TConnection> register;

        internal PeerTable(Func<TPeer, bool> ready, Func<TConnection, bool> open, Func<TPeer, long> numberOf,
            Func<TPeer, TConnection> connectionOf, Action<long, TConnection> register)
        {
            this.ready = ready;
            this.open = open;
            this.numberOf = numberOf;
            this.connectionOf = connectionOf;
            this.register = register;
        }

        internal bool TryGet(long number, out TConnection connection) => connected.TryGetValue(number, out connection);

        internal bool TryGetOpen(long number, out TConnection connection)
        {
            if (TryGet(number, out connection) && open(connection)) return true;
            connection = null;
            return false;
        }

        internal bool IsReadyAndOpen(TPeer peer) => ready(peer) && open(connectionOf(peer));

        internal void Clear()
        {
            connected.Clear();
            unlinkedAt.Clear();
        }

        internal void Reconcile(List<TPeer> list, bool isServer, PeerProtocol protocol)
        {
            departed.Clear();
            foreach (var pair in connected)
            {
                bool live = false;
                foreach (var p in list)
                    if (numberOf(p) == pair.Key && ReferenceEquals(connectionOf(p), pair.Value)) { live = true; break; }
                if (!live) departed.Add(pair.Key);
            }
            foreach (long peer in departed)
            {
                connected.Remove(peer, out var connection);
                if (Lists(list, connection)) unlinkedAt[connection] = protocol.Now;
                protocol.Disconnect(peer);
            }
            if (unlinkedAt.Count != 0) ReleaseWaiting(list, protocol.Now);
            foreach (var peer in list)
            {
                if (!ready(peer)) continue;
                long number = numberOf(peer);
                var connection = connectionOf(peer);
                if ((!isServer && number != protocol.Server) || connected.ContainsKey(number) || unlinkedAt.ContainsKey(connection) ||
                    !protocol.Admits(number)) continue;
                connected.Add(number, connection);
                register(number, connection);
                protocol.Connect(number);
            }
        }

        private bool Lists(List<TPeer> list, TConnection connection)
        {
            foreach (var peer in list)
                if (ReferenceEquals(connectionOf(peer), connection)) return true;
            return false;
        }

        private void ReleaseWaiting(List<TPeer> list, double now)
        {
            released.Clear();
            foreach (var pair in unlinkedAt)
                if (pair.Value <= now - RelinkSeconds || !Lists(list, pair.Key)) released.Add(pair.Key);
            foreach (var connection in released) unlinkedAt.Remove(connection);
            released.Clear();
        }
    }
}
