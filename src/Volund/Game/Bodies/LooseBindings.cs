using System;
using System.Collections.Generic;
using UnityEngine;
using D = Volund.Registry.Dependencies.LooseDependencies;

namespace Volund.Game
{
    internal static class LooseBindings
    {
        internal static readonly GameAccessor<Rigidbody, Vector3> AngularVelocity =
            Bind.Accessor<Rigidbody, Vector3>(Registry.Dependencies.MotionDependencies.AngularVelocity);
        internal delegate bool SweepBody(Rigidbody body, Vector3 direction, out RaycastHit hit, float distance, QueryTriggerInteraction triggers);
        internal delegate int GroundRay(Vector3 origin, Vector3 direction, RaycastHit[] hits, float distance, int mask, QueryTriggerInteraction triggers);
        internal static readonly GameMethod<SweepBody> Sweep = Bind.Method<SweepBody>(D.Sweep);
        internal delegate int BoxCast(Vector3 center, Vector3 halfSize, Vector3 direction, RaycastHit[] results,
            Quaternion rotation, float distance, int mask, QueryTriggerInteraction triggers);
        internal static readonly GameMethod<BoxCast> BoxSweep = Bind.Method<BoxCast>(D.BoxSweep);
        internal static readonly GameMethod<Func<List<Player>>> Players = Bind.Method<Func<List<Player>>>(D.Players);
        internal static readonly GameMethod<GroundRay> Ground = Bind.Method<GroundRay>(D.Ground);
        internal delegate bool Penetration(Collider a, Vector3 atA, Quaternion rotationA, Collider b,
            Vector3 atB, Quaternion rotationB, out Vector3 direction, out float depth);
        internal static readonly GameMethod<Penetration> Intersects = Bind.Method<Penetration>(D.Penetration);
        internal static readonly GameMethod<Func<Vector3, Vector3, float, Collider[], int, QueryTriggerInteraction, int>> Nearby =
            Bind.Method<Func<Vector3, Vector3, float, Collider[], int, QueryTriggerInteraction, int>>(D.Nearby);
        internal static readonly GameField<Heightmap, int> Width = Bind.Field<Heightmap, int>(D.Width);
        internal static readonly GameField<Heightmap, float> Scale = Bind.Field<Heightmap, float>(D.Scale);
        internal static readonly GameMethod<Func<Heightmap, int, int, float>> Vertex = Bind.Method<Func<Heightmap, int, int, float>>(D.Vertex);
        internal static readonly GameMethod<Func<WaterVolume, Vector3, float, float>> WaterSurface = Bind.Method<Func<WaterVolume, Vector3, float, float>>(D.WaterSurface);
        internal static readonly GameMethod<Func<LiquidSurface, Vector3, float>> LiquidSurface = Bind.Method<Func<LiquidSurface, Vector3, float>>(D.LiquidSurface);
        internal static readonly GameField<PrivateArea, float> WardRadius = Bind.Field<PrivateArea, float>(D.WardRadius);
        internal static readonly GameStaticGetter<ZoneSystem> Zones = Bind.StaticGetter<ZoneSystem>(D.Zones);
        internal static readonly GameMethod<Func<ZoneSystem, Vector3, bool>> Loaded = Bind.Method<Func<ZoneSystem, Vector3, bool>>(D.Loaded);
        internal static readonly GameMethod<Func<Vector3, Vector2s>> Zone = Bind.Method<Func<Vector3, Vector2s>>(D.Zone);
        internal static readonly GameMethod<Func<ZNetScene, Vector3, bool>> Ready = Bind.Method<Func<ZNetScene, Vector3, bool>>(D.Ready);
        internal static readonly GameStaticField<List<PrivateArea>> Wards = Bind.StaticField<List<PrivateArea>>(D.Wards);
        internal static readonly GameMethod<Func<PrivateArea, bool>> Enabled = Bind.Method<Func<PrivateArea, bool>>(D.Enabled);
        internal static readonly GameMethod<Func<PrivateArea, Vector3, float, bool>> Inside = Bind.Method<Func<PrivateArea, Vector3, float, bool>>(D.Inside);
        internal static readonly GameMethod<Func<Vector3, float, LiquidType, float>> Liquid = Bind.Method<Func<Vector3, float, LiquidType, float>>(D.Liquid);
        internal static readonly GameField<ZDO, ZDOID> Identity = Bind.Field<ZDO, ZDOID>(D.Identity);
        internal static readonly GameMethod<Func<ItemDrop, bool>> Placed = Bind.Method<Func<ItemDrop, bool>>(D.Placed);
        internal static readonly GameStaticField<List<ItemDrop>> Drops = Bind.StaticField<List<ItemDrop>>(D.Drops);
    }
}
