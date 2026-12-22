using System;

namespace Volund.Control
{
    internal static class LethalWrite
    {
        internal static bool DropEarlierDeath<TVictim>(TVictim living, string record, Action<TVictim> forget)
        {
            if (record.Length == 0) return false;
            forget(living);
            return true;
        }

        internal static bool Records(float stored, string record) => stored <= 0 && record.Length == 0;
    }
}
