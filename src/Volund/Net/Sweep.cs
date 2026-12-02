using System.Collections.Generic;

namespace Volund.Net
{
    /// <summary>Per-frame clean-up of per-connection state that allocates nothing when nothing departed.</summary>
    internal static class Sweep
    {
        /// <summary>Removes every connection that is no longer current, using a list the caller keeps between frames.</summary>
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
