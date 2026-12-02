using System;
using System.Reflection;
using System.Collections.Generic;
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
        private static readonly GameMethod<Func<List<int>, int>> Sweep = Bind.Method<Func<List<int>, int>>(HoldDependencies.Sweep);
        private static int field;

        private void InstallNotes()
        {
            field = Hash.Call("volund.body." + HoldNote.Name);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            var discard = typeof(HoldNetwork).GetMethod(nameof(DiscardNote), flags);
            var inspect = typeof(HoldNetwork).GetMethod(nameof(InspectNote), flags);
            var loaded = typeof(HoldNetwork).GetMethod(nameof(WorldLoaded), flags);
            var service = ServiceCatalog.BodyHolds;
            if (Hooks.Prefix(service, HoldDependencies.Incoming, discard) == null ||
                Hooks.Postfix(service, HoldDependencies.Incoming, inspect) == null ||
                Hooks.Prefix(service, HoldDependencies.Outgoing, inspect) == null ||
                Hooks.Prefix(service, HoldDependencies.Loaded, loaded) == null)
            {
                Hooks.Remove(service);
                throw new InvalidOperationException("Could not install observer note cleanup.");
            }
        }

        public void Remove(ObjectKey target, Guid hold, bool publish = true, bool confirmAbsence = false)
        {
            if (!objects.TryKey(target, out var key)) return;
            var zdo = BodyWorld.Get(key);
            if (zdo == null) return;
            var bytes = Note.Call(zdo, field, null);
            if (bytes == null ? !confirmAbsence : HoldNote.Id(bytes) != hold) return;
            bool changed = bytes == null || Erase.Call(zdo, field);
            long local = PeerNetwork.Instance.Protocol.Local;
            if (changed && publish && local != 0 && Owner(target) == local) Dirty.Call(zdo);
        }

        // Deserialize receives the entire field set. An omitted byte-array field need
        // not erase an earlier local value. Remove just our key before replacement.
        private static void DiscardNote(ZDO __instance)
        {
            if (Service == null || !Api.IsUsable(ServiceNames.BodyHolds)) return;
            try { Erase.Call(__instance, field); }
            catch (Exception e) { ServiceStates.Fault(ServiceNames.BodyHolds, "removing an observer note", e); }
        }

        private static void WorldLoaded()
        {
            if (Service == null || !Api.IsUsable(ServiceNames.BodyHolds)) return;
            try { Sweep.Call(new List<int> { field }); }
            catch (Exception e) { ServiceStates.Fault(ServiceNames.BodyHolds, "clearing saved observer notes", e); }
        }

        private static void InspectNote(ZDO __instance)
        {
            var service = Service;
            if (service == null || !Api.IsUsable(ServiceNames.BodyHolds)) return;
            try
            {
                var bytes = Note.Call(__instance, field, null);
                if (bytes == null) return;
                var key = PeerNetwork.Key(LooseBindings.Identity.Get(__instance));
                if (!service.NoteIsLive(key, bytes)) Erase.Call(__instance, field);
            }
            catch (Exception e) { ServiceStates.Fault(ServiceNames.BodyHolds, "checking an observer note", e); }
        }
    }
}
