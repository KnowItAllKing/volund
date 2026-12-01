using System;
using System.Globalization;
using Volund;

namespace WhetstoneExample
{
    /// <summary>One stone improves the weapon by one point. The caller selects the weapon and stone from its bag.</summary>
    public static class Whetstone
    {
        public static ItemResult Sharpen(ItemSession items, Guid request, ItemRef weapon, ItemRef stones)
        {
            int level = 0;
            if (weapon == null || stones == null || (weapon.Value != null &&
                !int.TryParse(weapon.Value, NumberStyles.None, CultureInfo.InvariantCulture, out level)) ||
                level == int.MaxValue) return ItemResult.Invalid;
            return items.Commit(request, weapon, (level + 1).ToString(CultureInfo.InvariantCulture), stones, stones.Value, 1);
        }
    }
}
