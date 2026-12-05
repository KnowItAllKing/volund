using System;
using System.Collections.Generic;
using System.Globalization;

namespace Volund.Scenarios.Framework
{
    public static class TiltArc
    {
        public static double Angle(double x, double y, double z, double w) => 2.0 * Math.Atan2(Math.Sqrt(x * x + y * y + z * z), Math.Abs(w));

        public static List<string> Check(double[] a, double[] b, double arcTolerance, double apartBound, out string reading)
        {
            var problems = new List<string>();
            double ua = Angle(a[0], a[1], a[2], a[3]), ub = Angle(b[0], b[1], b[2], b[3]);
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
