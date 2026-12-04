using System;
using System.IO;
using System.Text;
using Volund.Contracts;

namespace Volund.Net
{
    internal enum OwnerOp : byte { Start, Probe, Permit, Offer, Check, Execute, Verdict, Final, End, Identity, IdentityAck }

    // Each hop has one bounded, versioned envelope. Only the server may send identity or execution authority.
    internal sealed class OwnerWire
    {
        internal OwnerOp Op;
        internal Guid Id, Token;
        internal Source Key;
        internal ObjectKey Target;
        internal byte[] Payload = Array.Empty<byte>();
        internal double Remaining;
        internal PeerIdentity From;
        internal OwnerAnswerKind Kind;
        internal long Seen, OwnerGeneration, AnsweringPeer;
        internal string Reason = "";
        // Not on the wire: the requester's connection on the machine that owns the body, known only to a server or host.
        internal PeerConnection Requester;
        internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal static bool Fits(string value, int maximum)
        {
            try { return value == null || value.Length <= maximum && Utf8.GetByteCount(value) <= maximum; }
            catch (EncoderFallbackException) { return false; }
        }
        private static void Write(BinaryWriter w, string s)
        {
            byte[] bytes = Utf8.GetBytes(s ?? "");
            w.Write((ushort)bytes.Length); w.Write(bytes);
        }
        private static byte[] Read(BinaryReader r, int size)
        {
            if (size > r.BaseStream.Length - r.BaseStream.Position) throw new EndOfStreamException();
            return r.ReadBytes(size);
        }
        private static string String(BinaryReader r, int maximum)
        {
            int n = r.ReadUInt16();
            if (n > maximum) throw new InvalidDataException();
            return Utf8.GetString(Read(r, n));
        }
        internal byte[] Encode()
        {
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            w.Write((byte)1); w.Write((byte)Op); w.Write(Id.ToByteArray()); w.Write(Token.ToByteArray());
            w.Write(Remaining); w.Write((byte)Kind); w.Write(Seen); Write(w, Reason);
            // Final does not carry a target. Its existing 64-bit slot binds admission to the server-side connection.
            w.Write(Op == OwnerOp.Final ? OwnerGeneration : Target.User); w.Write(Target.Id);
            Write(w, Key.PluginGuid); Write(w, Key.Name);
            w.Write(Op == OwnerOp.Final ? AnsweringPeer : From.Peer); Write(w, From.PlatformUser); Write(w, From.ReportedPlatformUser);
            w.Write((byte)From.Backend); w.Write(From.ReportedPlayerId);
            w.Write(From.ReportedCharacter.User); w.Write(From.ReportedCharacter.Id);
            w.Write((ushort)Payload.Length); w.Write(Payload);
            return stream.ToArray();
        }
        internal static OwnerWire Decode(byte[] data)
        {
            try
            {
                using var r = new BinaryReader(new MemoryStream(data, false));
                if (r.ReadByte() != 1) return null;
                var m = new OwnerWire { Op = (OwnerOp)r.ReadByte(), Id = new Guid(Read(r, 16)), Token = new Guid(Read(r, 16)),
                    Remaining = r.ReadDouble(), Kind = (OwnerAnswerKind)r.ReadByte(), Seen = r.ReadInt64(), Reason = String(r, 512),
                    Target = new ObjectKey(r.ReadInt64(), r.ReadUInt32()) };
                if (m.Op == OwnerOp.Final) m.OwnerGeneration = m.Target.User;
                string plugin = String(r, 512), name = String(r, 512);
                if (plugin.Length > 0 && name.Length > 0) m.Key = new Source(plugin, name);
                m.From = new PeerIdentity(r.ReadInt64(), String(r, 2048), String(r, 2048), (PeerBackend)r.ReadByte(),
                    r.ReadInt64(), new ObjectKey(r.ReadInt64(), r.ReadUInt32()));
                if (m.Op == OwnerOp.Final) m.AnsweringPeer = m.From.Peer;
                int n = r.ReadUInt16();
                if (n > 512 || m.Id == Guid.Empty || !(m.Remaining >= 0 && m.Remaining <= 10)) return null;
                m.Payload = Read(r, n);
                return r.BaseStream.Position == r.BaseStream.Length ? m : null;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is DecoderFallbackException) { return null; }
        }
    }
}
