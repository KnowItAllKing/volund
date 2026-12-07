using System.Numerics;

namespace Volund.Bodies
{
    internal readonly struct CorridorGather
    {
        internal readonly Vector3 Start, End;
        internal readonly float Margin, Depth;
        internal CorridorGather(Vector3 start, Vector3 end, float margin, float depth)
        { Start = start; End = end; Margin = margin; Depth = depth; }

        internal bool TryWiden(float radius, out CorridorGather wider)
        {
            bool widens = radius > Margin;
            wider = widens ? new CorridorGather(Start, End, radius, Depth) : this;
            return widens;
        }
    }
}
