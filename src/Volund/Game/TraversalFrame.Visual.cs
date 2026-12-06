using Volund.Control;
using System;
using System.Collections.Generic;
using UnityEngine;
using D = Volund.Registry.Dependencies.PresentationDependencies;
using N = System.Numerics.Vector3;

namespace Volund.Game
{
    public sealed partial class TraversalFrame
    {
        private const string EndKey = "volund.frame.end", UpKey = "volund.frame.up",
            FacingKey = "volund.frame.facing", OffsetKey = "volund.frame.offset";
        private static readonly GameMethod<Action<Character>> RestoreLook = Bind.Method<Action<Character>>(Registry.Dependencies.MotionDependencies.UpdateEyeRotation);
        private static readonly GameMethod<Func<Character, GameObject>> Visual = Bind.Method<Func<Character, GameObject>>(D.Visual);
        private static readonly GameMethod<Func<GameCamera, Player, Vector3>> BaseOffset =
            Bind.Method<Func<GameCamera, Player, Vector3>>(D.Camera);

        /// <summary>Measure the effective camera pivot before native smoothing and camera collision.</summary>
        public static bool TryCameraPivot(GameCamera camera, Player p, out Vector3 pivot)
        {
            pivot = default;
            if (!camera || !p || !Api.IsUsable(ServiceNames.OrientedPresentation)) return false;
            try
            {
                if (p != Local.Get()) return false;
                pivot = p.transform.position + BaseOffset.Call(camera, p);
                return true;
            }
            catch (Exception e) { Fault(ServiceNames.OrientedPresentation, nameof(TryCameraPivot), e); return false; }
        }

        private static readonly GameMethod<Func<Character, Vector3>> Head = Bind.Method<Func<Character, Vector3>>(D.Head);
        private static readonly GameMethod<Func<ZDO, string, long, long>> GetEnd = Bind.Method<Func<ZDO, string, long, long>>(D.GetEnd);
        private static readonly GameMethod<Action<ZDO, string, long>> SetEnd = Bind.Method<Action<ZDO, string, long>>(D.SetEnd);
        private static readonly GameMethod<Func<ZDO, string, Vector3, Vector3>> GetV = Bind.Method<Func<ZDO, string, Vector3, Vector3>>(D.GetVector);
        private static readonly GameMethod<Action<ZDO, string, Vector3>> SetV = Bind.Method<Action<ZDO, string, Vector3>>(D.SetVector);
        private static readonly GameMethod<Func<ZNet, double>> Clock = Bind.Method<Func<ZNet, double>>(D.Time);
        private static readonly GameStaticGetter<ZNet> Net = Bind.StaticGetter<ZNet>(D.Net);
        private static readonly Dictionary<Player, (Transform visual, Vector3 pos, Quaternion rot)> Originals = new();
        private Vector3 offset, up, facing;
        private long expires;
        private bool unsafePivot;
        /// <inheritdoc/>
        public bool CameraClear => IsActive && !unsafePivot;

        internal static void InstallVisual()
        {
            var service = Registry.ServiceCatalog.OrientedPresentation;
            Hook(service, Registry.Dependencies.MotionDependencies.PlayerOnDestroy, nameof(Depart));
            Hook(service, D.Camera, nameof(Pivot), true);
            Hook(service, D.CameraRay, nameof(CameraRay));
            Hook(service, D.Tilt, nameof(Tilt), true);
        }

        private static ZDO Data(Player p)
        {
            var view = p.GetComponent<ZNetView>();
            return view && CreatureBodies.Valid.Call(view) ? CreatureBodies.ViewData.Call(view) : null;
        }

        /// <summary>Place the boots at a world-space position in metres with outward unit normal and unit facing tangent.
        /// Expiry is an absolute time in ZNet seconds: other players stop showing the pose after it, while this player keeps
        /// showing it until Clear or the end of the frame. Ignored from inside a Volund callback, and when normal and facing
        /// are not perpendicular unit vectors or expiry is not finite.</summary>
        public void Place(N feet, N normal, N tangent, double expiry)
        {
            try
            {
                if (!useVisual || Callbacks.Guard.InCallback || !Shows(player) || !ReferenceEquals(current, this) || !double.IsFinite(expiry)) return;
                PlaceCore(feet, normal, tangent, expiry);
            }
            catch (Exception e) { Fault(ServiceNames.OrientedPresentation, nameof(Place), e); }
        }

        private void PlaceCore(N feet, N normal, N tangent, double expiry)
        {
            var z = Data(player);
            if (z == null) return;
            var off = new Vector3(feet.X, feet.Y, feet.Z) - player.transform.position;
            var n = new Vector3(normal.X, normal.Y, normal.Z);
            var f = new Vector3(tangent.X, tangent.Y, tangent.Z);
            if (!(n.sqrMagnitude > .99f && f.sqrMagnitude > .99f && Mathf.Abs(Vector3.Dot(n, f)) < .02f)) return;
            long end = (long)(expiry * 1000);
            if ((off - offset).sqrMagnitude > .0001f || (f - facing).sqrMagnitude > .0004f ||
                (n - up).sqrMagnitude > .0004f || end != expires)
            {
                SetV.Call(z, OffsetKey, off);
                SetV.Call(z, UpKey, n);
                SetV.Call(z, FacingKey, f);
                SetEnd.Call(z, EndKey, end);
                expires = end;
                offset = off; up = n; facing = f;
            }
            Orient(player, off, n, f);
        }

        private static void Orient(Player p, Vector3 off, Vector3 n, Vector3 f, float blend = 1f)
        {
            var model = Visual.Call(p);
            if (!model || model.transform == p.transform) return;
            var t = model.transform;
            if (!Originals.ContainsKey(p)) Originals.Add(p, (t, t.localPosition, t.localRotation));
            var pos = Vector3.Lerp(t.position, p.transform.position + off, blend);
            var rot = Quaternion.Slerp(t.rotation, Quaternion.LookRotation(f, n), blend);
            t.SetPositionAndRotation(pos, rot);
            if (Shows(p)) RestoreLook.Call(p);
        }

        private static void Tilt(Character __instance, float dt)
        {
            if (__instance is not Player p || Callbacks.Guard.ShutdownPending || !Api.IsUsable(ServiceNames.OrientedPresentation)) return;
            try { UpdateVisual(p, dt); }
            catch (Exception e) { Fault(ServiceNames.OrientedPresentation, nameof(Tilt), e); }
        }

        private static void UpdateVisual(Player p, float dt)
        {
            if (Shows(p))
            {
                if (current.expires != 0) Orient(p, current.offset, current.up, current.facing);
                return;
            }
            var z = Data(p);
            long end = z == null ? 0 : GetEnd.Call(z, EndKey, 0);
            if (end != 0 && p == Local.Get() && CreatureBodies.OwnsView(p)) SetEnd.Call(z, EndKey, 0);
            else if (end > 0 && Net.Get() is ZNet net && Clock.Call(net) * 1000 < end)
            {
                var n = GetV.Call(z, UpKey, default);
                var f = GetV.Call(z, FacingKey, default);
                var off = GetV.Call(z, OffsetKey, default);
                if (float.IsFinite(off.sqrMagnitude) && Mathf.Abs(n.sqrMagnitude - 1) < .02f &&
                    Mathf.Abs(f.sqrMagnitude - 1) < .02f && Mathf.Abs(Vector3.Dot(f, n)) < .02f)
                {
                    Orient(p, off, n, f, 1 - Mathf.Exp(-16 * dt));
                    return;
                }
            }
            Restore(p);
        }

        private static void Restore(Player p)
        {
            if (!Originals.TryGetValue(p, out var original)) return;
            Originals.Remove(p);
            if (!original.visual) return;
            original.visual.localPosition = original.pos;
            original.visual.localRotation = original.rot;
        }
        private static void RestoreAll()
        {
            foreach (var p in new List<Player>(Originals.Keys))
            {
                try { Restore(p); }
                catch (Exception e) { VolundPlugin.Warn("Volund: could not restore a traversal rig: " + e.Message); }
            }
        }

        /// <summary>Drop the published pose and restore the rig. The frame and its input remain active for another Place.
        /// Ignored from inside a Volund callback.</summary>
        public void Clear()
        {
            if (IsActive && useVisual && !Callbacks.Guard.InCallback) ClearSafely();
        }

        private void ClearSafely()
        {
            expires = 0;
            unsafePivot = false;
            try
            {
                try
                {
                    if (OwnsPlayer && Data(player) is ZDO z) SetEnd.Call(z, EndKey, 0);
                }
                finally { Restore(player); }
            }
            catch (Exception e) { Fault(ServiceNames.OrientedPresentation, nameof(Clear), e); }
        }

        private static void Pivot(Player player, ref Vector3 __result)
        {
            try
            {
                if (!Shows(player) || current.expires == 0) return;
                var head = Head.Call(player);
                current.unsafePivot = !FixedSurface.Footprint.PivotClear(player, head);
                if (!current.unsafePivot) __result = head - player.transform.position;
            }
            catch (Exception e) { Fault(ServiceNames.OrientedPresentation, nameof(Pivot), e); }
        }
        private static void CameraRay(ref Vector3 eyePos)
        {
            try
            {
                if (current != null && Shows(current.player) && !current.unsafePivot && current.expires != 0)
                    eyePos = Head.Call(current.player);
            }
            catch (Exception e) { Fault(ServiceNames.OrientedPresentation, nameof(CameraRay), e); }
        }
    }
}
