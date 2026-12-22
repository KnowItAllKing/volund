using System;

namespace Volund.Control
{
    internal static class LethalWrite
    {
        internal static void DropEarlierDeath<TVictim>(TVictim living, string record, Action<TVictim> forget)
        {
            if (record.Length != 0) forget(living);
        }

        internal static bool Records(float stored, string record) => stored <= 0 && record.Length == 0;
    }
}
