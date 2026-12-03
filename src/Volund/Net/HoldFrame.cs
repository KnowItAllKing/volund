using System;
using System.IO;
using Volund.Contracts;

namespace Volund.Net
{
    internal enum HoldOp : byte
    {
        Request, Offer, Ready, Decline, Confirm, Paid, Unpaid, Live, Empty,
        Started, Rejected, Release, Committed, Aborted, Ended, Probe, Query, Seen, Settled, Missing, Refresh, Revoke, Revoked
    }

    internal sealed class HoldFrame
    {
        internal const int ProbeBytes = 42;
        internal HoldOp Op;
        internal Guid Id, Receipt, ProbeEpoch;
        internal ObjectKey Target;
        internal long WorldUid, Session, Player, Requester, Revision, Sequence;
        internal double Seconds, Start, Deadline, Probe, ConfirmFor;
        internal byte[] Payload = Array.Empty<byte>(), Data = Array.Empty<byte>();
        internal string Reason = "";
        internal static string ReplyReason(string reason) => OwnerWire.Fits(reason, 256) ? reason ?? "" : "Refused";
        internal HoldFrame Copy(HoldOp op)
        {
            var f = (HoldFrame)MemberwiseClone();
            f.Op = op;
            return f;
        }
        internal HoldFrame WithoutData()
        {
            Payload = Data = Array.Empty<byte>();
            return this;
        }
        internal byte[] Encode()
        {
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            w.Write((byte)1); w.Write((byte)Op);
            if (Op == HoldOp.Probe)
            {
                w.Write(WorldUid); w.Write(Session); w.Write(ProbeEpoch.ToByteArray()); w.Write(Probe);
                return stream.ToArray();
            }
            w.Write(Id.ToByteArray()); w.Write(Receipt.ToByteArray()); w.Write(ProbeEpoch.ToByteArray());
            w.Write(Target.User); w.Write(Target.Id); w.Write(WorldUid); w.Write(Session); w.Write(Player); w.Write(Requester);
            w.Write(Sequence); w.Write(Revision); w.Write(Seconds); w.Write(Start); w.Write(Deadline); w.Write(Probe); w.Write(ConfirmFor);
            Write(w, Payload); Write(w, Data);
            Write(w, OwnerWire.Utf8.GetBytes(ReplyReason(Reason)));
            return stream.ToArray();
        }
        private static void Write(BinaryWriter w, byte[] bytes) { w.Write((ushort)bytes.Length); w.Write(bytes); }
        private static byte[] Read(BinaryReader r, int max)
        {
            int size = r.ReadUInt16();
            if (size > max || size > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException();
            return r.ReadBytes(size);
        }
        internal static HoldFrame Decode(byte[] bytes)
        {
            try
            {
                using var stream = new MemoryStream(bytes, false);
                using var r = new BinaryReader(stream);
                if (r.ReadByte() != 1) return null;
                var op = (HoldOp)r.ReadByte();
                if (op == HoldOp.Probe)
                {
                    var probe = new HoldFrame { Op = op, WorldUid = r.ReadInt64(), Session = r.ReadInt64(),
                        ProbeEpoch = new Guid(r.ReadBytes(16)), Probe = r.ReadDouble() };
                    return stream.Position == stream.Length && double.IsFinite(probe.Probe) ? probe : null;
                }
                var f = new HoldFrame { Op = op, Id = new Guid(r.ReadBytes(16)), Receipt = new Guid(r.ReadBytes(16)), ProbeEpoch = new Guid(r.ReadBytes(16)),
                    Target = new ObjectKey(r.ReadInt64(), r.ReadUInt32()), WorldUid = r.ReadInt64(), Session = r.ReadInt64(), Player = r.ReadInt64(),
                    Requester = r.ReadInt64(), Sequence = r.ReadInt64(), Revision = r.ReadInt64(), Seconds = r.ReadDouble(), Start = r.ReadDouble(),
                    Deadline = r.ReadDouble(), Probe = r.ReadDouble(), ConfirmFor = r.ReadDouble(), Payload = Read(r, 1024), Data = Read(r, 1024),
                    Reason = OwnerWire.Utf8.GetString(Read(r, 256)) };
                return stream.Position == stream.Length && f.Op <= HoldOp.Revoked && double.IsFinite(f.Probe) && double.IsFinite(f.ConfirmFor) &&
                    double.IsFinite(f.Start) && double.IsFinite(f.Deadline) && double.IsFinite(f.Seconds) ? f : null;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException) { return null; }
        }
    }
}
