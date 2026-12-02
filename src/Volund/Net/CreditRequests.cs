using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Volund.Contracts;
using Volund.Control;

namespace Volund
{
    /// <summary>Owner-side gate context for a requested hit.</summary>
    public sealed class CreditRequest
    {
        internal CreditRequest(OwnerRequest request, object hit, CreditTag credit)
        { Request = request; Hit = hit; Credit = credit; }
        /// <summary>Requester identity, target key and loaded owner body.</summary>
        public OwnerRequest Request { get; }
        /// <summary>A private copy of the proposed HitData for this gate, or its kit equivalent.</summary>
        public object Hit { get; }
        /// <summary>Requested credit supplied by the caller.</summary>
        public CreditTag Credit { get; }
    }
}

namespace Volund.Net
{
    internal interface ICreditHits
    {
        bool Live(OwnerRequest request);
        object Decode(byte[] data, ObjectKey attacker);
        bool Apply(OwnerRequest request, byte[] data, ObjectKey attacker, CreditTag credit);
        void Warn(string message);
    }

    internal static class WeakSpots
    {
        // The owner instance's weak spot at the index the requester resolved, or null when this instance has none there.
        internal static T At<T>(T[] spots, short index) where T : class =>
            spots != null && index >= 0 && index < spots.Length ? spots[index] : null;
    }

    internal sealed class CreditRequests : IOwnerOperation
    {
        internal static readonly Source Key = new Source("volund", "requested-hit.v1");
        internal const string CreditTooLarge = "CreditTooLarge";
        private readonly ICreditHits hits;
        private readonly CallbackGuard guard;
        private readonly RankedSet<Gate> gates = new RankedSet<Gate>();
        private sealed class Gate : IDisposable
        {
            internal CreditRequests Owner;
            internal ConsumerFunc<CreditRequest,object,string> Check;
            public void Dispose() => Owner.guard.Defer(() => Owner.gates.Remove(this));
        }
        internal CreditRequests(ICreditHits hits, CallbackGuard guard)
        {
            this.hits = hits; this.guard = guard;
        }
        internal IDisposable Accept(Source owner, Func<CreditRequest,string> gate)
        {
            if (!owner.IsValid) throw new ArgumentException("Credit gates need a source.", nameof(owner));
            var registration = new Gate { Owner = this, Check = ConsumerFunc<CreditRequest,object,string>.Narrowed<CreditRequest>(gate) };
            guard.DeferRegistration(() => { if (!gates.Add(owner, registration)) hits.Warn("Duplicate credit gate " + owner); });
            return registration;
        }

        public OwnerVerdict Apply(OwnerRequest request)
        {
            if (gates.Count == 0) return OwnerVerdict.Refuse("No credit gate");
            if (!DecodeRequest(request.Payload, out var credit, out var bytes) ||
                !InspectHit(bytes, out var attacker) || !hits.Live(request)) return OwnerVerdict.Refuse("Invalid hit");
            // Only the gates of the plugin named by the credit's source judge it; another plugin's gates never see it.
            bool judged = false;
            foreach (var entry in gates.Snapshot)
            {
                if (!string.Equals(entry.Source.PluginGuid, credit.Source.PluginGuid, StringComparison.Ordinal)) continue;
                judged = true;
                var copy = hits.Decode(bytes, attacker);
                if (copy == null) return OwnerVerdict.Refuse("Invalid attacker or hit");
                var context = new CreditRequest(request, copy, credit);
                bool live = entry.Value.Check.Call(guard, context, null, hits.Live, request, out string reason, out string error);
                if (error != null) hits.Warn(error);
                if (!live || error != null) return OwnerVerdict.Refuse("Credit gate failed or target changed");
                if (reason != null) return OwnerVerdict.Refuse(OwnerWire.Fits(reason, 512) ? reason : "Credit refused");
            }
            if (!judged) return OwnerVerdict.Refuse("No credit gate");
            return hits.Live(request) && hits.Apply(request, bytes, attacker, credit) ? OwnerVerdict.Admit() : OwnerVerdict.Refuse("Hit unavailable");
        }

        internal static byte[] Encode(CreditTag credit, byte[] hit)
        {
            if (!credit.Fits || !InspectHit(hit, out _)) return null;
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream, OwnerWire.Utf8);
            w.Write((byte)1); w.Write(credit.PlayerId); w.Write(credit.Source.PluginGuid); w.Write(credit.Source.Name);
            w.Write(credit.Source.Priority); w.Write(credit.Marker); w.Write(hit);
            return stream.Length <= 512 ? stream.ToArray() : null;
        }
        internal static string ReadText(BinaryReader r)
        {
            int n = r.ReadByte();
            if (n > 64 || n > r.BaseStream.Length - r.BaseStream.Position) throw new FormatException();
            return OwnerWire.Utf8.GetString(r.ReadBytes(n));
        }
        private static bool DecodeRequest(byte[] payload, out CreditTag credit, out byte[] hit)
        {
            credit = default; hit = null;
            if (payload == null || payload.Length > 512) return false;
            try
            {
                using var r = new BinaryReader(new MemoryStream(payload, false), OwnerWire.Utf8);
                if (r.ReadByte() != 1) return false;
                long player = r.ReadInt64();
                var source = new Source(ReadText(r), ReadText(r), r.ReadInt32());
                credit = new CreditTag(player, source, ReadText(r));
                hit = r.ReadBytes((int)(r.BaseStream.Length - r.BaseStream.Position));
                return credit.Fits;
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is FormatException) { return false; }
        }

        // Inspect the native HitData wire before handing bytes to the game. In particular ReadZDOID
        // interns its user ID; an unknown remote user must never reach that read.
        internal static bool InspectHit(byte[] bytes, out ObjectKey attacker)
        {
            attacker = default;
            if (bytes == null || bytes.Length > 192) return false;
            try
            {
                using var r = new BinaryReader(new MemoryStream(bytes, false), OwnerWire.Utf8);
                uint flags = r.ReadUInt32();
                if ((flags & ~0x1ffffu) != 0) return false;
                float Number()
                {
                    float value = r.ReadSingle();
                    if (float.IsInfinity(value) || float.IsNaN(value)) throw new FormatException();
                    return value;
                }
                float total = 0;
                for (int bit = 0; bit <= 10; bit++) if ((flags & (1u << bit)) != 0) total += Number();
                if ((flags & 65536) != 0) total += Number();
                if (float.IsInfinity(total) || float.IsNaN(total)) return false;
                r.ReadInt16();
                for (int bit = 11; bit <= 13; bit++) if ((flags & (1u << bit)) != 0) Number();
                if (r.ReadByte() > 15) return false;
                for (int i = 0; i < 6; i++) Number();
                r.ReadInt32();
                if ((flags & 16384) != 0) attacker = new ObjectKey(r.ReadInt64(), r.ReadUInt32());
                r.ReadInt16();
                if ((flags & 32768) != 0) Number();
                r.ReadChar(); Number(); r.ReadInt16(); r.ReadByte(); r.ReadByte();
                Number(); Number(); Number(); r.ReadInt16();
                return r.BaseStream.Position == r.BaseStream.Length;
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is FormatException) { return false; }
        }
    }
}
