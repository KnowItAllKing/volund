using System;

namespace Volund.Net
{
    internal sealed class ObjectSyncFlush
    {
        internal const string What = "flushing kept frames before the object sync";
        private readonly Action<string, Exception> fault;

        internal ObjectSyncFlush(Action<string, Exception> fault) { this.fault = fault; }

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
                catch { }
            }
        }
    }
}
