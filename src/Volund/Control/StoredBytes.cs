using System;

namespace Volund.Control
{
    internal static class StoredBytes
    {
        internal static bool Same(byte[] a, byte[] b) =>
            ReferenceEquals(a, b) || a != null && b != null && a.AsSpan().SequenceEqual(b);
    }
}
