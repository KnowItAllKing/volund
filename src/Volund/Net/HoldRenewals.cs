using System;
using System.Collections.Generic;
using System.IO;
using Volund.Contracts;

namespace Volund.Net
{
    // One owner clock sample covers the whole frame. Four unrelated scopes fit in
    // a 250-byte renewal without repeating their preparation or command data.
    internal static class HoldRenewals
    {
        internal const int BatchSize = 4;
        internal const int HeaderBytes = 42, EntryBytes = 52;
        internal const int MaxBytes = HeaderBytes + BatchSize * EntryBytes;

        internal static byte[] Encode(long session, long world, List<(ulong Scope, HoldFrame Frame)> entries)
        {
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            w.Write((byte)1); w.Write((byte)entries.Count); w.Write(session); w.Write(world);
            w.Write(entries[0].Frame.ProbeEpoch.ToByteArray()); w.Write(entries[0].Frame.Probe);
            foreach (var (scope, f) in entries)
            {
                w.Write(scope); w.Write(f.Target.User); w.Write(f.Target.Id); w.Write(f.Id.ToByteArray());
                w.Write(f.Revision); w.Write(f.ConfirmFor);
            }
            return stream.ToArray();
        }

        internal static void Read(byte[] bytes, long session, long world, Action<ulong, HoldFrame> receive)
        {
            if (bytes == null || bytes.Length < HeaderBytes || bytes[0] != 1 || bytes[1] < 1 ||
                bytes[1] > BatchSize || bytes.Length != HeaderBytes + bytes[1] * EntryBytes) return;
            using var stream = new MemoryStream(bytes, false);
            using var r = new BinaryReader(stream);
            stream.Position = 2;
            if (r.ReadInt64() != session || r.ReadInt64() != world) return;
            var epoch = new Guid(r.ReadBytes(16));
            double probe = r.ReadDouble();
            if (!double.IsFinite(probe)) return;
            for (int i = 0; i < bytes[1]; i++)
            {
                var scope = r.ReadUInt64();
                var f = new HoldFrame { WorldUid = world, Session = session, Target = new ObjectKey(r.ReadInt64(), r.ReadUInt32()),
                    Id = new Guid(r.ReadBytes(16)), Revision = r.ReadInt64(), ProbeEpoch = epoch,
                    Probe = probe, ConfirmFor = r.ReadDouble() };
                if (double.IsFinite(f.ConfirmFor) && f.ConfirmFor > 0) receive(scope, f);
            }
        }
    }
}
