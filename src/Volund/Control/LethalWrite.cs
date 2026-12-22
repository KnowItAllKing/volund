namespace Volund.Control
{
    internal static class LethalWrite
    {
        internal static bool Records(string whileAlive, float stored, string now) =>
            whileAlive != null && stored <= 0 && (now.Length == 0 || now == whileAlive);
    }
}
