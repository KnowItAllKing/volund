using System.Collections.Generic;

namespace Volund.Net
{
    internal static class Sweep
    {
        internal static void Departed<TValue>(Dictionary<PeerConnection, TValue> map, PeerProtocol peers, List<PeerConnection> scratch)
        {
            if (map.Count == 0) return;
            scratch.Clear();
            foreach (var connection in map.Keys) if (!peers.IsCurrent(connection)) scratch.Add(connection);
            foreach (var connection in scratch) map.Remove(connection);
            scratch.Clear();
        }
    }
}
