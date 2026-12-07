using System;

namespace Volund.Contracts
{
    /// <summary>Portable slot identifiers for deterministic world schedules.</summary>
    public static class Schedule
    {
        /// <summary>64-bit FNV-1a over the seed (4 bytes), key (UTF-16 code units), and index (8 bytes), all least significant
        /// byte first, followed by MurmurHash3 fmix64. The key may be empty; a null key throws <see cref="ArgumentNullException"/>.</summary>
        public static ulong Slot(int seed, string key, long index)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            ulong hash = 14695981039346656037UL;
            void Append(ulong value, int bytes)
            {
                for (int i = 0; i < bytes; i++)
                {
                    hash = unchecked((hash ^ (byte)value) * 1099511628211UL);
                    value >>= 8;
                }
            }
            Append(unchecked((uint)seed), 4);
            foreach (char unit in key) Append(unit, 2);
            Append(unchecked((ulong)index), 8);
            hash = unchecked((hash ^ (hash >> 33)) * 0xff51afd7ed558ccdUL);
            hash = unchecked((hash ^ (hash >> 33)) * 0xc4ceb9fe1a85ec53UL);
            return hash ^ (hash >> 33);
        }
    }
}
