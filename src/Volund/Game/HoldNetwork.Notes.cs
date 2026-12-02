using System;
using System.Reflection;
using Volund.Contracts;
using Volund.Net;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Game
{
    internal sealed partial class HoldNetwork
    {
        private static readonly GameMethod<Func<string, int>> Hash = Bind.Method<Func<string, int>>(HoldDependencies.Hash);
        private static readonly GameMethod<Func<ZDO, int, byte[], byte[]>> Note = Bind.Method<Func<ZDO, int, byte[], byte[]>>(HoldDependencies.Read);
        private static readonly GameMethod<Func<ZDO, int, bool>> Erase = Bind.Method<Func<ZDO, int, bool>>(HoldDependencies.Remove);
        private static readonly GameMethod<Action<ZDO>> Dirty = Bind.Method<Action<ZDO>>(HoldDependencies.Dirty);
        private static int field;

        private void InstallNotes()
        {
            field = Hash.Call("volund.body." + HoldNote.Name);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            var discard = typeof(HoldNetwork).GetMethod(nameof(DiscardNote), flags);
            var inspect = typeof(HoldNetwork).GetMethod(nameof(InspectNote), flags);
            var service = ServiceCatalog.BodyHolds;
            if (Hooks.Prefix(service, HoldDependencies.Incoming, discard) == null ||
                Hooks.Postfix(service, HoldDependencies.Incoming, inspect) == null ||
                Hooks.Prefix(service, HoldDependencies.Outgoing, inspect) == null ||
                Hooks.Postfix(service, HoldDependencies.Load, discard) == null)
            {
                Hooks.Remove(service);
                throw new InvalidOperationException("Could not install observer note cleanup.");
            }
        }

        public void Remove(ObjectKey target, Guid hold)
        {
            if (!objects.TryKey(target, out var key)) return;
            var zdo = BodyWorld.Get(key);
            if (zdo == null || HoldNote.Id(Note.Call(zdo, field, null)) != hold) return;
            long local = PeerNetwork.Instance.Protocol.Local;
            if (Erase.Call(zdo, field) && local != 0 && Owner(target) == local) Dirty.Call(zdo);
        }

        // Deserialize receives the entire field set. An omitted byte-array field need
        // not erase an earlier local value. Remove just our key before replacement.
        // Disk-loaded holds always belonged to the previous server session.
        private static void DiscardNote(ZDO __instance)
        {
            if (Service == null || !Api.IsUsable(ServiceNames.BodyHolds)) return;
            try { Erase.Call(__instance, field); }
            catch (Exception e) { ServiceStates.Fault(ServiceNames.BodyHolds, "removing an observer note", e); }
        }

        private static void InspectNote(ZDO __instance)
        {
            var service = Service;
            if (service == null || !Api.IsUsable(ServiceNames.BodyHolds)) return;
            try
            {
                var bytes = Note.Call(__instance, field, null);
                if (bytes == null) return;
                var peers = service.Peers;
                bool live = peers.Connection(peers.Server).Peer != 0 &&
                    HoldNote.Live(bytes, service.World.WorldUid, peers.Server, service.World.WorldTime);
                if (live && peers.IsServer)
                {
                    var key = PeerNetwork.Key(LooseBindings.Identity.Get(__instance));
                    live = service.Targets.TryGetValue(key, out var scope) && scope.MatchesNote(key, bytes);
                }
                if (!live) Erase.Call(__instance, field);
            }
            catch (Exception e) { ServiceStates.Fault(ServiceNames.BodyHolds, "checking an observer note", e); }
        }
    }
}
