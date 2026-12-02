using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using Volund.Registry.Dependencies;
using D = Volund.Registry.Dependencies.RecordDependencies;

namespace Volund.Game
{
    internal sealed partial class RecordService
    {
        private static readonly GameProperty<bool> Outside = Bind.Property<bool>(D.Outside);
        private static readonly GameField<ZDOMan.ZDOPeer, HashSet<ZDOID>> Invalid = Bind.Field<ZDOMan.ZDOPeer, HashSet<ZDOID>>(D.Invalid);
        private static readonly GameField<ZDOMan.ZDOPeer, HashSet<ZDOID>> Forced = Bind.Field<ZDOMan.ZDOPeer, HashSet<ZDOID>>(D.Forced);
        private static readonly GameField<ZDOMan, List<ZDOID>> DestroyQueue = Bind.Field<ZDOMan, List<ZDOID>>(D.DestroyQueue);
        private static readonly GameField<ZRoutedRpc.RoutedRPCData, ZDOID> Target = Bind.Field<ZRoutedRpc.RoutedRPCData, ZDOID>(D.Target);
        private static readonly GameField<ZRoutedRpc.RoutedRPCData, int> Method = Bind.Field<ZRoutedRpc.RoutedRPCData, int>(D.Hash);
        private static readonly GameField<ZRoutedRpc.RoutedRPCData, ZPackage> Args = Bind.Field<ZRoutedRpc.RoutedRPCData, ZPackage>(D.Args);
        private static readonly GameMethod<Func<ZPackage, byte[]>> PacketBytes = Bind.Method<Func<ZPackage, byte[]>>(NetDependencies.Bytes);
        private static readonly GameProperty<long> UserKey = Bind.Property<long>(NetDependencies.KeyUser);
        private static readonly GameProperty<uint> ObjectId = Bind.Property<uint>(NetDependencies.KeyId);
        private readonly HashSet<(long, uint)> privateWireIds = new HashSet<(long, uint)>();

        private void Remember(ZDOID id)
        {
            privateIds.Add(id);
            loadedIds.Add(id);
            privateWireIds.Add((UserKey.Get(id), ObjectId.Get(id)));
        }

        // Reading a peer-supplied ZDOID through the game interns its user ID. Membership checks must be read-only.
        private bool PrivateWireId(ReadOnlySpan<byte> bytes) => privateWireIds.Contains((
            BinaryPrimitives.ReadInt64LittleEndian(bytes), BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8))));
        private static readonly GameField<ZDOConnection, ZDOID> LinkedId = Bind.Field<ZDOConnection, ZDOID>(D.LinkedId);
        private static void FilterConnection(ref ZDOConnection __8)
        {
            if (__8 != null && Current.Live && Current.privateIds.Contains(LinkedId.Get(__8))) __8 = null;
        }
        private static void ResolveFilters()
        {
            Invalid.Resolve();
            Forced.Resolve();
            DestroyQueue.Resolve();
            Id.Resolve();
            Target.Resolve();
            Method.Resolve();
            Args.Resolve();
            LinkedId.Resolve();
            _ = PacketBytes.Call;
            _ = Remove.Call;
            package = Bind.Constructor<byte[], ZPackage>(NetDependencies.Package);
        }
        private static Func<byte[], ZPackage> package;
        private static void EnterRoute(out bool __state) => __state = Current.Keys.Enter(true);
        private static void EnterLocalRoute(out bool __state) => __state = Current.Keys.Enter(false);
        private static void ExitRoute(bool __state) => Current.Keys.Restore(__state);
        private static bool AllowKey(string __1) => Current.Keys.Allows(__1, Current.Keys.Incoming);
        private bool Live => privateIds.Count != 0 && ReferenceEquals(Manager.Get(), manager);
        private static bool AllowDeserialize(ZDO __instance) =>
            !Current.Live || !Current.privateIds.Contains(Id.Get(__instance));

        private static void FilterSync(ZDOMan __instance, ZDOMan.ZDOPeer __0, List<ZDO> __1)
        {
            var s = Current;
            if (!ReferenceEquals(__instance, s.manager) || s.privateIds.Count == 0) return;
            s.visibility.Filter(__1, Invalid.Get(__0), Forced.Get(__0));
        }

        private static void FilterDestroyed(ZDOMan __instance)
        {
            var s = Current;
            if (!ReferenceEquals(__instance, s.manager) || s.privateIds.Count == 0) return;
            var ids = DestroyQueue.Get(__instance);
            if (ids.Count != 0) s.visibility.ConsumePrivateDestroys(ids, s.DestroyLocally);
        }

        private void DestroyLocally(ZDOID id)
        {
            Remove.Call(manager, id);
            loadedIds.Remove(id);
        }

        // Server-generated notices were filtered before packaging. Peer-originated broadcasts may also pass
        // through RouteRPC. Replace private IDs with None in the forwarded copy, preserving unrelated notices.
        private static bool FilterRoute(ZRoutedRpc.RoutedRPCData __0)
        {
            var s = Current;
            if (!s.Live) return true;
            if (s.privateIds.Contains(Target.Get(__0))) return false;
            int method = Method.Get(__0);
            if (method == s.requestHash)
            {
                var request = PacketBytes.Call(Args.Get(__0));
                return request.Length == 12 && !s.PrivateWireId(request);
            }
            if (method != s.destroyHash) return true;
            var bytes = PacketBytes.Call(Args.Get(__0));
            if (bytes.Length < 8) return false;
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            if (length != bytes.Length - 4) return false;
            int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
            // ZPackage encodes each ZDOID as Int64 followed by UInt32.
            if (count < 0 || 4L + 12L * count != length) return false;
            bool changed = false;
            for (int i = 0; i < count; i++)
            {
                if (!s.PrivateWireId(bytes.AsSpan(8 + i * 12, 12))) continue;
                Array.Clear(bytes, 8 + i * 12, 12);
                changed = true;
            }
            if (changed) Args.Set(__0, package(bytes));
            return true;
        }
    }
}
