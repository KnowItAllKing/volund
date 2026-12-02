using System;
using System.Buffers.Binary;
using System.Text;
using Volund.Contracts;

namespace Volund
{
    /// <summary>Compact public facts on the target record. Preparation and command data travel privately to the owner.</summary>
    public readonly struct HoldObservation : IEquatable<HoldObservation>
    {
        internal HoldObservation(ObjectKey target, Guid id, long player, double start, double deadline, long revision)
        { Target = target; HoldId = id; PayerPlayerId = player; Start = start; Deadline = deadline; Revision = revision; }
        /// <summary>The loaded body's session key.</summary>
        public ObjectKey Target { get; }
        /// <summary>Original operation.</summary>
        public Guid HoldId { get; }
        /// <summary>Reported payer identity.</summary>
        public long PayerPlayerId { get; }
        /// <summary>Start in world seconds.</summary>
        public double Start { get; }
        /// <summary>Expiry in world seconds.</summary>
        public double Deadline { get; }
        /// <summary>Server revision.</summary>
        public long Revision { get; }
        /// <summary>Equal when every field is equal.</summary>
        public bool Equals(HoldObservation other) => Target == other.Target && HoldId == other.HoldId && PayerPlayerId == other.PayerPlayerId &&
            Start.Equals(other.Start) && Deadline.Equals(other.Deadline) && Revision == other.Revision;
        /// <inheritdoc/>
        public override bool Equals(object value) => value is HoldObservation other && Equals(other);
        /// <inheritdoc/>
        public override int GetHashCode() => HashCode.Combine(Target, HoldId, PayerPlayerId, Start, Deadline, Revision);
        /// <summary>Compare two observations.</summary>
        public static bool operator ==(HoldObservation a, HoldObservation b) => a.Equals(b);
        /// <summary>Compare two observations.</summary>
        public static bool operator !=(HoldObservation a, HoldObservation b) => !a.Equals(b);
    }
}

namespace Volund.Net
{
    // The version is part of the ZDO field name. The target is the containing ZDO.
    internal static class HoldNote
    {
        internal const string Name = "hold-note.v1";
        internal const int Size = 72;
        internal static ulong Scope(string key)
        {
            ulong value = 14695981039346656037UL;
            foreach (byte b in Encoding.UTF8.GetBytes(key)) value = unchecked((value ^ b) * 1099511628211UL);
            return value;
        }
        internal static byte[] Encode(HoldFrame frame, ulong scope)
        {
            var bytes = new byte[Size];
            frame.Id.TryWriteBytes(bytes);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16), scope);
            Write(bytes, 24, frame.WorldUid);
            Write(bytes, 32, frame.Session);
            Write(bytes, 40, frame.Player);
            Write(bytes, 48, BitConverter.DoubleToInt64Bits(frame.Start));
            Write(bytes, 56, BitConverter.DoubleToInt64Bits(frame.Deadline));
            Write(bytes, 64, frame.Revision);
            return bytes;
        }
        private static void Write(byte[] bytes, int offset, long value) =>
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset), value);
        private static long Long(byte[] bytes, int offset) => BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset));
        internal static Guid Id(byte[] bytes) => bytes?.Length == Size ? new Guid(bytes.AsSpan(0, 16)) : Guid.Empty;
        internal static bool Live(byte[] bytes, long world, long server, double now)
        {
            if (bytes?.Length != Size || Long(bytes, 24) != world || Long(bytes, 32) != server) return false;
            double start = BitConverter.Int64BitsToDouble(Long(bytes, 48));
            double deadline = BitConverter.Int64BitsToDouble(Long(bytes, 56));
            return double.IsFinite(start) && double.IsFinite(deadline) && deadline >= start &&
                deadline <= start + 60 && now < deadline;
        }
        internal static bool Read(byte[] bytes, ObjectKey target, ulong scope, long world, long server, double now,
            out HoldObservation note)
        {
            note = default;
            if (!Live(bytes, world, server, now) || BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(16)) != scope) return false;
            note = new HoldObservation(target, Id(bytes), Long(bytes, 40), BitConverter.Int64BitsToDouble(Long(bytes, 48)),
                BitConverter.Int64BitsToDouble(Long(bytes, 56)), Long(bytes, 64));
            return note.HoldId != Guid.Empty;
        }
    }
}
