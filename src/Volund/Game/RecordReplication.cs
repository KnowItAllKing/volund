using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using Volund.Registry.Dependencies;
using D = Volund.Registry.Dependencies.RecordDependencies;

namespace Volund.Game
{
    internal sealed partial class RecordService
    {
        private static readonly GameAccessor<ZDO, bool> Outside = Bind.Accessor<ZDO, bool>(D.Outside);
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
            privateWireIds.Add((UserKey.Get(id), ObjectId.Get(id)));
        }

        private bool PrivateWireId(ReadOnlySpan<byte> bytes) => privateWireIds.Contains((
            BinaryPrimitives.ReadInt64LittleEndian(bytes), BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8))));
        private static readonly GameField<ZDOConnection, ZDOID> LinkedId = Bind.Field<ZDOConnection, ZDOID>(D.LinkedId);
        private static void FilterConnection(ref ZDOConnection __8)
        {
            try
            {
                if (__8 != null && Current.Live && Current.privateIds.Contains(LinkedId.Get(__8))) __8 = null;
            }
            catch (Exception e) { __8 = null; Current.FilterFault(e); }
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
        private delegate string ReadKey(string key, out string value, out GlobalKeys modifier);
        private static readonly GameMethod<ReadKey> KeyValue = Bind.Method<ReadKey>(D.KeyValue);
        private static string ModifierName(string key)
        {
            KeyValue.Call(key, out _, out var modifier);
            string name = modifier.ToString();
            return name != nameof(GlobalKeys.NonServerOption) && Enum.IsDefined(typeof(GlobalKeys), modifier) ? name : null;
        }
        private static bool AllowKey(string __1)
        {
            try { return Current.Keys.Allows(__1, Current.Keys.Incoming); }
            catch (Exception e) { Current.FilterFault(e); return false; }
        }
        private bool filterFaulted;
        private void FilterFault(Exception e)
        {
            if (filterFaulted) return;
            filterFaulted = true;
            ServiceStates.Fault(ServiceNames.ServerRecords, "filtering replication", e);
            Warn("server-records: replication filter fault. The affected send was suppressed. " + e.Message);
        }
        private bool Live => privateIds.Count != 0 && ReferenceEquals(Manager.Get(), manager);
        private static bool AllowDeserialize(ZDO __instance)
        {
            try { return !Current.Live || !Current.privateIds.Contains(Id.Get(__instance)); }
            catch (Exception e) { Current.FilterFault(e); return false; }
        }

        private static void FilterSync(ZDOMan __instance, ZDOMan.ZDOPeer __0, List<ZDO> __1)
        {
            var s = Current;
            if (!ReferenceEquals(__instance, s.manager) || s.privateIds.Count == 0) return;
            try { s.visibility.Filter(__1, Invalid.Get(__0), Forced.Get(__0)); }
            catch (Exception e) { s.FilterFault(e); throw new AbortRecordSend(); }
        }

        private sealed class AbortRecordSend : Exception { }
        private static Exception EndSend(Exception __exception, ref bool __result)
        {
            if (!(__exception is AbortRecordSend)) return __exception;
            __result = false;
            return null;
        }

        private static bool FilterDestroyed(ZDOMan __instance)
        {
            var s = Current;
            if (!ReferenceEquals(__instance, s.manager) || s.privateIds.Count == 0) return true;
            try
            {
                var ids = DestroyQueue.Get(__instance);
                if (ids.Count != 0) s.visibility.ConsumePrivateDestroys(ids, s.DestroyLocally);
                return true;
            }
            catch (Exception e) { s.FilterFault(e); return false; }
        }

        private void DestroyLocally(ZDOID id)
        {
            Remove.Call(manager, id);
        }

        private static readonly Func<ZRoutedRpc.RoutedRPCData, bool> checkLocalRoute = FilterLocalRoute;
        private static bool FilterRoute(ZRoutedRpc.RoutedRPCData __0)
        {
            try { return Current.Keys.AllowRoute(__0, checkLocalRoute); }
            catch (Exception e) { Current.FilterFault(e); return false; }
        }

        private static bool FilterLocalRoute(ZRoutedRpc.RoutedRPCData __0)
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
