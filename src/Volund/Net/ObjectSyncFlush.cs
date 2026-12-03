using System;

namespace Volund.Net
{
    /// <summary>
    /// The body of the server's hook immediately before the game's per-peer object sync checks one peer's socket queue
    /// (ZDOMan.SendZDOs). It offers that peer's kept frames first, so they take queue room in the same frame ahead of
    /// the sync. With nothing kept it reads one counter and returns: no allocation, no lookup. It never throws into the
    /// game: a fault switches the flush off for the session and is reported once through <c>fault</c>; the per-frame
    /// flush from the library's update carries on.
    /// </summary>
    internal sealed class ObjectSyncFlush
    {
        internal const string What = "flushing kept frames before the object sync";
        private readonly Action<string, Exception> fault;

        internal ObjectSyncFlush(Action<string, Exception> fault) { this.fault = fault; }

        /// <summary>True after a fault: the hook does nothing for the rest of the session.</summary>
        internal bool Off { get; private set; }

        internal void Before<T>(PeerProtocol protocol, Func<T, long> peerOf, T peer)
        {
            if (protocol == null || protocol.KeptCount == 0 || Off) return;
            try
            {
                protocol.FlushBeforeSync(peerOf(peer));
            }
            catch (Exception e)
            {
                Off = true;
                try { fault?.Invoke(What, e); }
                catch { /* Reporting must never reach the game's sync. */ }
            }
        }
    }
}
