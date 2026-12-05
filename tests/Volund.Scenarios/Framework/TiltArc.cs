using System;
using System.Collections.Generic;
using System.Globalization;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// Two ground tilts (s_tiltrot quaternions as x, y, z, w) compared between two passes of one row. Arithmetic only, so the
    /// off-game tests compile this same file (tests/Volund.Tests, TiltArcTests).
    /// </summary>
    public static class TiltArc
    {
        /// <summary>The rotation angle of quaternion (x, y, z, w), radians, by atan2 so it stays exact near zero.</summary>
        public static double Angle(double x, double y, double z, double w) => 2.0 * Math.Atan2(Math.Sqrt(x * x + y * y + z * z), Math.Abs(w));

        /// <summary>
        /// The problems between tilts <paramref name="a"/> and <paramref name="b"/>; none when they pass. Arc: the angle between
        /// them equals the difference of their angles from upright within <paramref name="arcTolerance"/> degrees, as for two
        /// tilts toward one ground normal. Apart: the angle between them is at most <paramref name="apartBound"/> degrees, so
        /// two tilts on one arc but far along it (1 against 90 degrees about one axis) do not pass.
        /// </summary>
        public static List<string> Check(double[] a, double[] b, double arcTolerance, double apartBound, out string reading)
        {
            var problems = new List<string>();
            double ua = Angle(a[0], a[1], a[2], a[3]), ub = Angle(b[0], b[1], b[2], b[3]);
            // conj(a) * b: w = a.b, xyz = aw*b - bw*a - a x b.
            double rw = a[3] * b[3] + a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
            double rx = a[3] * b[0] - b[3] * a[0] - (a[1] * b[2] - a[2] * b[1]);
            double ry = a[3] * b[1] - b[3] * a[1] - (a[2] * b[0] - a[0] * b[2]);
            double rz = a[3] * b[2] - b[3] * a[2] - (a[0] * b[1] - a[1] * b[0]);
            double between = Angle(rx, ry, rz, rw) * 180.0 / Math.PI, apart = Math.Abs(ua - ub) * 180.0 / Math.PI;
            reading = $"tilt from upright {R(ua * 180.0 / Math.PI)} and {R(ub * 180.0 / Math.PI)} degrees, {R(between)} apart " +
                $"(bound {R(apartBound)}), arc residual {R(Math.Abs(between - apart))} (tolerance {R(arcTolerance)})";
            if (!(Math.Abs(between - apart) <= arcTolerance))
                problems.Add($"the tilts are {R(between)} degrees apart but differ by {R(apart)} from upright: not on one arc toward the same ground");
            if (!(between <= apartBound))
                problems.Add($"the tilts are {R(between)} degrees apart, above {R(apartBound)}");
            return problems;
        }

        private static string R(double v) => v.ToString("R", CultureInfo.InvariantCulture);
    }
}
