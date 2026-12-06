using System;
using UnityEngine;
using D = Volund.Registry.Dependencies.BodyDependencies;

namespace Volund.Game
{
    /// <summary>Experimental. Local visibility and object resolution for network body claims.</summary>
    public static class BodyWorld
    {
        private static readonly GameMethod<Func<ZDOMan, ZDOID, ZDO>> Lookup = Bind.Method<Func<ZDOMan, ZDOID, ZDO>>(D.Lookup);
        private static readonly GameMethod<Func<ZDO, long>> Owner = Bind.Method<Func<ZDO, long>>(D.Owner);
        private static readonly GameMethod<Func<ZNetScene, ZDOID, UnityEngine.GameObject>> Find = Bind.Method<Func<ZNetScene, ZDOID, UnityEngine.GameObject>>(D.Find);
        private static readonly GameMethod<Func<ZDO, string, byte[], byte[]>> Record = Bind.Method<Func<ZDO, string, byte[], byte[]>>(D.Record);
        private static readonly GameMethod<Action<ZDO, string, byte[]>> Publish = Bind.Method<Action<ZDO, string, byte[]>>(D.Publish);
        private static readonly GameMethod<Func<Character, UnityEngine.Vector3>> Eye = Bind.Method<Func<Character, UnityEngine.Vector3>>(D.Eye);
        internal static readonly GameMethod<Func<Character, UnityEngine.CapsuleCollider>> Capsule = Bind.Method<Func<Character, UnityEngine.CapsuleCollider>>(D.Capsule);
        private static readonly GameMethod<Func<Character, ZDOID>> ObjectId = Bind.Method<Func<Character, ZDOID>>(D.ObjectId);
        private static readonly GameMethod<Func<ZDO, string, long, long>> PlayerId = Bind.Method<Func<ZDO, string, long, long>>(D.PlayerId);
        internal static readonly GameStaticGetter<ZNetScene> Scene = Bind.StaticGetter<ZNetScene>(D.Scene);
        private static readonly GameStaticGetter<ZDOMan> Data = Bind.StaticGetter<ZDOMan>(D.Data);
        private static readonly GameMethod<Func<ZDO, string, bool, bool>> SavedFlag = Bind.Method<Func<ZDO, string, bool, bool>>(D.SavedFlag);
        internal static readonly GameMethod<Func<Vector3, Vector3, float, int, QueryTriggerInteraction, RaycastHit[]>> Raycast =
            Bind.Method<Func<Vector3, Vector3, float, int, QueryTriggerInteraction, RaycastHit[]>>(D.Raycast);
        internal static readonly GameMethod<Func<Collider, Vector3, Vector3>> Closest = Bind.Method<Func<Collider, Vector3, Vector3>>(D.Closest);

        /// <summary>Wave height at a water sample. Missing volumes and overlapping tar provide no water support.</summary>
        public static bool TryWaterSurface(Vector3 sample, out float height, out bool inTar)
        {
            inTar = false;
            height = 0;
            if (Registry.Dependencies.LooseDependencies.Liquid.Resolved == null) return false;
            inTar = LooseBindings.Liquid.Call(sample, 1f, LiquidType.Tar) > -10000f;
            if (inTar) return false;
            height = LooseBindings.Liquid.Call(sample, 1f, LiquidType.Water);
            return height > -10000f;
        }

        private delegate float WaterLevel(Vector3 sample, ref WaterVolume volume);
        private static readonly GameMethod<WaterLevel> VolumeAt = Bind.Method<WaterLevel>(D.WaterVolumeAt);
        private static readonly GameField<WaterVolume, float> WaterOffset = Bind.Field<WaterVolume, float>(D.WaterOffset);
        private static readonly int FootingLayers = LayerMask.GetMask("terrain", "piece", "static_solid", "Default", "Default_small", "blocker", "vehicle");

        /// <summary>Nearest fixed footing under the feet and its local waterline. The waterline is the live wave height,
        /// lowered to the volume's still-water line when the footing lies below the wave and that line can be read. A crest
        /// therefore does not cover a shore flush with still water; a trough can expose it. Wave height comes from
        /// TryWaterSurface.</summary>
        public static bool TryWaterFooting(Player player, Vector3 feet, float reach, float wave, out RaycastHit hit, out float waterline)
        {
            const float skin = .01f;
            hit = default;
            waterline = wave;
            if (!player || Registry.Dependencies.LooseDependencies.Ground.Resolved == null ||
                !FixedSurface.Footprint.First(player, feet + Vector3.up * skin, Vector3.down, reach + 2 * skin,
                    out hit, out _, FootingLayers) || hit.rigidbody || hit.collider.GetComponentInParent<Ship>()) return false;
            if (hit.point.y < wave && TryStillWaterline(feet - Vector3.up * reach, wave, out float still))
                waterline = Mathf.Min(wave, still);
            return true;
        }

        /// <summary>Still-water line of the volume that supplied this wave sample. Pass the current wave height at this
        /// sample point; returns false if the volume's surface there differs from it.</summary>
        public static bool TryStillWaterline(Vector3 sample, float wave, out float still)
        {
            still = 0;
            if (D.WaterVolumeAt.Resolved == null || D.WaterOffset.Resolved == null ||
                Registry.Dependencies.LooseDependencies.WaterSurface.Resolved == null) return false;

            WaterVolume volume = null;
            VolumeAt.Call(sample, ref volume);
            if (!volume || !Mathf.Approximately(LooseBindings.WaterSurface.Call(volume, sample, 1f), wave)) return false;
            still = volume.transform.position.y + WaterOffset.Get(volume);
            return true;
        }

        /// <summary>Reads replicated player life without loading the body on the server.</summary>
        public static bool LivePlayer(ZDOID id)
        {
            var data = Get(id);
            return data != null && PlayerId.Call(data, "playerID", 0) != 0 && !SavedFlag.Call(data, "dead", false);
        }

        internal static ZDO Get(ZDOID id)
        {
            var data = Data.Get();
            return data == null ? null : Lookup.Call(data, id);
        }

        /// <summary>True when world data for the subject still exists, even in an unloaded zone.</summary>
        public static bool Exists(ZDOID id) => Get(id) != null;

        /// <summary>Current simulator peer id, or zero when no peer owns the object.</summary>
        public static long CurrentOwner(ZDOID id)
        {
            var zdo = Get(id);
            return zdo == null ? 0 : Owner.Call(zdo);
        }

        /// <summary>Persistent character id on a player object, or zero when absent.</summary>
        public static long CharacterIdentity(ZDOID id)
        {
            var zdo = Get(id);
            return zdo == null ? 0 : PlayerId.Call(zdo, "playerID", 0);
        }

        /// <summary>Network identity of this loaded character.</summary>
        public static ZDOID Id(Character c) => ObjectId.Call(c);

        /// <summary>Current local scene incarnation, or null in an unloaded zone.</summary>
        public static Component LoadedBody(ZDOID id)
        {
            var go = Find.Call(Scene.Get(), id);
            return go == null ? null : (Component)go.GetComponent<Character>() ?? go.GetComponent<ItemDrop>();
        }

        /// <summary>Look up the character with the given network identity in the loaded scene.</summary>
        public static Character Loaded(ZDOID id)
        {
            var go = Find.Call(Scene.Get(), id);
            return go == null ? null : go.GetComponent<Character>();
        }

        /// <summary>Returns a copy of a bounded consumer record. A missing record returns null.</summary>
        public static byte[] ReadRecord(ZDOID id, string key)
        {
            var zdo = Get(id);
            var bytes = zdo == null ? null : Record.Call(zdo, "volund.body." + key, null);
            return bytes == null || bytes.Length > 4096 ? null : (byte[])bytes.Clone();
        }

        /// <summary>Replaces one namespaced record on the locally owned non-player view. Returns false for a null record,
        /// one over 4,096 bytes, or a character that is not this machine's loaded, owned incarnation.</summary>
        public static bool WriteRecord(Character c, string key, byte[] bytes)
        {
            if (Control.Callbacks.Guard.ShutdownPending || c == null || c is Player || bytes == null ||
                bytes.Length > 4096 || !CreatureBodies.OwnsView(c)) return false;
            var zdo = Get(Id(c));
            if (zdo == null || !ReferenceEquals(Loaded(Id(c)), c)) return false;
            Publish.Call(zdo, "volund.body." + key, (byte[])bytes.Clone());
            return true;
        }

        /// <summary>Write the byte record under the given key on the item's network data. Returns false for a null record,
        /// one over 4,096 bytes, or a drop that is not this machine's loaded, owned incarnation.</summary>
        public static bool WriteRecord(ItemDrop item, string key, byte[] bytes)
        {
            if (!LooseBodies.Owns(item) || bytes == null || bytes.Length > 4096) return false;
            var id = LooseBodies.Id(item);
            var zdo = Get(id);
            if (zdo == null || !ReferenceEquals(LoadedBody(id), item)) return false;
            Publish.Call(zdo, "volund.body." + key, (byte[])bytes.Clone());
            return true;
        }

        private static readonly int Mask = LayerMask.GetMask("item", "piece", "piece_nonsolid", "Default",
            "static_solid", "Default_small", "character", "character_net", "terrain", "vehicle", "character_ghost");

        private static Collider First(Character caster, Vector3 origin, Vector3 direction, float reach)
        {
            RaycastHit[] hits = Raycast.Call(origin, direction, reach, Mask, QueryTriggerInteraction.Ignore);
            Collider closest = null;
            float nearest = float.PositiveInfinity;
            foreach (var hit in hits)
            {
                if (hit.distance >= nearest || hit.collider.GetComponentInParent<Character>() == caster) continue;
                nearest = hit.distance;
                closest = hit.collider;
            }
            return closest;
        }

        /// <summary>Returns the first visible creature on the crosshair ray within reach of the eyes, in metres.</summary>
        public static Character Select(Character caster, Vector3 cameraOrigin, Vector3 direction, float reach) =>
            SelectBody(caster, cameraOrigin, direction, reach) as Character;

        /// <summary>Select a visible character, or while the loose-body service is available a visible item drop, within reach
        /// along the aim ray. A selected drop may not be eligible for loose-body control: check LooseBodies.IsLoose.</summary>
        public static Component SelectBody(Character caster, Vector3 cameraOrigin, Vector3 direction, float reach) =>
            SelectBody(caster, cameraOrigin, direction, reach, reach);

        /// <summary>First interaction-layer collider under the crosshair. Pass a unit direction. Reach is measured from the
        /// eyes' projection onto the aim ray, or from the camera when the eyes lie behind it.</summary>
        public static Collider AimedCollider(Character caster, Vector3 cameraOrigin, Vector3 direction, float reach)
        {
            float cameraOffset = Mathf.Max(0, Vector3.Dot(Eye.Call(caster) - cameraOrigin, direction));
            return First(caster, cameraOrigin + direction * cameraOffset, direction, reach);
        }

        /// <summary>Select a visible character within reach, or while the loose-body service is available a visible item drop
        /// within itemReach, along the aim ray. A selected drop may not be eligible for loose-body control: check
        /// LooseBodies.IsLoose.</summary>
        public static Component SelectBody(Character caster, Vector3 cameraOrigin, Vector3 direction, float reach, float itemReach)
        {
            var hit = AimedCollider(caster, cameraOrigin, direction, Mathf.Max(reach, itemReach));
            var target = hit == null ? null : hit.GetComponentInParent<Character>();
            if (target != null) return VisibleContact(caster, target, reach, out _) ? target : null;
            var item = hit == null ? null : hit.GetComponentInParent<ItemDrop>();
            return LooseBodies.Available && item != null && VisibleContact(caster, item, itemReach, out _) ? item : null;
        }

        /// <summary>Measures eye distance to the nearest body collider and checks the segment for obstructions.</summary>
        public static bool VisibleContact(Character caster, Character target, float reach, out float distance)
        {
            return VisibleContact(caster, target, Capsule.Call(target), reach, out distance, out _);
        }

        /// <summary>Check whether the first visible contact reaches the target and report its distance.</summary>
        public static bool VisibleContact(Character caster, ItemDrop target, float reach, out float distance) =>
            VisibleContact(caster, target, reach, out distance, out _);

        /// <summary>The first collider encountered on the sight line, when a ray was necessary.</summary>
        public static bool VisibleContact(Character caster, ItemDrop target, float reach, out float distance, out Collider firstHit)
        {
            var collider = Array.Find(target.GetComponentsInChildren<Collider>(), c => c.enabled && !c.isTrigger && c.attachedRigidbody == target.GetComponent<Rigidbody>());
            return VisibleContact(caster, target, collider, reach, out distance, out firstHit);
        }

        private static bool VisibleContact(Character caster, Component target, Collider collider, float reach, out float distance, out Collider firstHit)
        {
            firstHit = null;
            distance = float.PositiveInfinity;
            if (collider == null || !collider.enabled) return false;
            Vector3 origin = Eye.Call(caster);
            Vector3 ray = Closest.Call(collider, origin) - origin;
            foreach (var part in target.GetComponentsInChildren<Collider>())
            {
                if (part == collider || part.isTrigger || !part.enabled || part.attachedRigidbody != collider.attachedRigidbody) continue;
                Vector3 next = Closest.Call(part, origin) - origin;
                if (next.sqrMagnitude < ray.sqrMagnitude) ray = next;
            }
            distance = ray.magnitude;
            if (distance > reach) return false;
            if (distance < .001f) return true;
            firstHit = First(caster, origin, ray / distance, distance + .01f);
            return firstHit != null && firstHit.GetComponentInParent(target.GetType()) == target;
        }
    }
}
