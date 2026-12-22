using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Bench.Harness;
using HarmonyLib;
using UnityEngine;
using Volund.Bodies;
using Volund.Game;
using Volund.Scenarios.Framework;
using C = Volund.Contracts;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.BodiesScenarios))]

namespace Volund.Scenarios.Groups
{
    public sealed class BodiesScenarios : ScenarioGroup
    {
        private const string CapturePast = "volund.bodies.capture-past-body";
        private const string WiderClearance = "volund.bodies.wider-clearance";
        private const string ShiftedClearance = "volund.bodies.shifted-clearance";
        private const string GateOutlivesLease = "volund.bodies.gate-outlives-lease";
        private const string StandingSeam = "volund.bodies.standing-seam";
        private const string DrivePose = "volund.bodies.drive-pose";
        private const string DeckRelease = "volund.bodies.deck-release";
        private const string Item = "Stone";
        private const string Floor = "wood_floor";
        private const float Gap = .5f, Tolerance = .1f, Alignment = .5f;
        private const string Rejected = "capture rejected: ";
        private const float CreatureHalf = 1f, FloorHalf = 1.25f, Probe = .25f, Above = 5f, SpotStep = 30f;
        private static readonly float[] SpotDistances = { 8f, 11f, 14f };
        private const int SpotBearings = 6;
        private const float Drop = .5f;
        private const int StandSteps = 15;
        private const float Still = .1f;
        private const float ClearanceHalf = 3.5f, FloorOffset = 2f, ItemFootprint = .1f, NarrowClearance = .1f, Beyond = .2f;
        private const float NearestFloor = .6f, FarthestFloor = 1.6f, FloorLift = .26f, LevelRise = .4f;
        private static readonly Vector3[] FloorSides = { Vector3.right, Vector3.forward, Vector3.left, Vector3.back };
        private static readonly float[] FloorProbes = { -1f, -.5f, 0f, .5f, 1f };
        private const float ShiftedReach = .75f, Shift = .6f, AboveFloor = .5f, BelowGround = .5f, BareDepth = 1f;
        private const float LeastRise = .05f, SameHeight = .01f;
        private const float ZoneSide = 64f, HighHalf = 18f, HighStep = 6f, HighRise = 4f, OverWater = 1f;
        private const int FarthestZone = 46, HighPlaces = 3;
        private const float StripReach = 5f;
        private const float RouteHalf = 1.5f, AimAhead = 1.2f, AimReach = 3f, RouteReach = 2.5f, BootWidth = .3f, RouteSkin = .1f;
        private const float RouteAlignment = .5f, CornerHalf = .8f, WalkableMargin = .05f, Sky = 1000f;
        private const float DiagonalStep = 4f, StandingHeight = 2f;
        private const int DiagonalSteps = 12;
        private static readonly int[][] DiagonalOffsets = Enumerable.Range(1, DiagonalSteps)
            .SelectMany(i => Enumerable.Range(1, DiagonalSteps).Select(j => new[] { i, j }))
            .OrderBy(p => p[0] * p[0] + p[1] * p[1]).ThenBy(p => p[0]).ToArray();
        private const string Runner = Creatures.Boar, Warrior = "FallenWarrior";
        private const string ForwardSpeed = "forward_speed", SidewaySpeed = "sideway_speed", OnGround = "onGround";
        private static readonly (string Name, AnimatorControllerParameterType Type)[] SpeedParameters =
        {
            (ForwardSpeed, AnimatorControllerParameterType.Float), (SidewaySpeed, AnimatorControllerParameterType.Float),
        };
        private const int AnimatorSalt = 438569;
        private const float Running = .5f, Rested = .05f, SetFloatDeadBand = .01f, LiftSpeed = 1f, RunSeconds = 8f;
        private const int CaughtSteps = 2;
        private const string Raft = "Raft";
        private const float ShipHalf = 4f, ShipDrop = .1f, MaxTilt = 10f;
        private const int LevelBearings = 12;
        private const float DeckCell = .25f, DeckProbe = 5f, DeckNormal = .7f, DeckStep = .2f;
        private const int DeckCells = 12, LaneCells = 8;
        private const float RoomRadius = .6f, RoomBottom = .15f, RoomTop = 1.7f;
        private const float Hover = .25f, Press = .05f, Arrived = .03f, DriveSpeed = 1.5f, LowerSpeed = .3f;
        private const float MinMoved = 1.5f, MaxStrayed = .3f;
        private const int LandedSteps = 5, ReleasedSteps = 25, LogEvery = 5;

        private static readonly Source Driver = new Source("volund.test", "bodies");
        private static readonly Source Rival = new Source("volund.test", "bodies.rival", 1);
        private static readonly Source Gatekeeper = new Source("volund.test", "bodies.gatekeeper");
        private static readonly FieldInfo LastAttachBody = AccessTools.Field(typeof(Character), "m_lastAttachBody");
        private static readonly FieldInfo LastAttachPos = AccessTools.Field(typeof(Character), "m_lastAttachPos");

        private static Character s_walker;
        private static int s_walks;

        public override string Name => "bodies";

        public override void Register(Registrar r)
        {
            r.Scenario(CapturePast, CapturePastBody, 90f);
            r.HostOnly(CapturePast, "spawns and inspects a local creature, a dropped item and a built piece");
            r.Scenario(WiderClearance, WiderClearanceBody, 90f);
            r.HostOnly(WiderClearance, "drops an item and builds a floor beside it");
            r.Scenario(ShiftedClearance, ShiftedClearanceBody, 240f);
            r.HostOnly(ShiftedClearance, "travels to high ground, drops an item, builds a floor beside it and removes the floor again");
            r.Scenario(GateOutlivesLease, GateOutlivesLeaseBody, 90f);
            r.HostOnly(GateOutlivesLease, "claims a local creature and a dropped item");
            r.Scenario(StandingSeam, StandingSeamBody, 120f);
            r.HostOnly(StandingSeam, "moves the local player between terrain tiles and measures its own standing route");
            r.Scenario(DrivePose, DrivePoseBody, 120f);
            r.HostOnly(DrivePose, "drives local creatures that run");
            r.Scenario(DeckRelease, DeckReleaseBody, 90f);
            r.HostOnly(DeckRelease, "drives a local creature along a local ship's deck");
            r.FixturePrefab(Runner);
            r.FixturePrefab(Warrior);
            r.FixturePrefab(Raft);
            r.FixturePrefab(Item);
            r.FixturePrefab(Floor);
        }

        private static IEnumerator CapturePastBody(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var refusals = LogCapture.Start(scope, e => e.Source?.SourceName == "Volund" &&
                    e.Data?.ToString().Contains(Rejected) == true);
                int terrain = LayerMask.GetMask("terrain");

                var ground = ClearSpot(ctx, "creature", 60f, -SpotStep, CreatureHalf);
                if (ground == null) yield break;
                Character creature = null;
                yield return Creatures.Spawn(ctx, Creatures.Boar, ground.Value + Vector3.up * Drop, c => creature = c);
                if (creature == null) yield break;
                bool standing = false;
                yield return Stand(ctx, creature, IsTerrain, "the creature stands on the terrain", ok => standing = ok);
                if (!standing) yield break;
                var body = creature.GetComponent<Rigidbody>();
                var part = MainPart(creature, body);
                if (part == null) { ctx.Fail("the creature has no solid collider on its rigidbody"); yield break; }
                if (!OneCaster(ctx, creature, body)) yield break;
                if (!Physics.Raycast(part.bounds.center, Vector3.down, out var below, 5f, terrain, QueryTriggerInteraction.Ignore))
                {
                    ctx.Fail("no terrain below the creature");
                    yield break;
                }
                var item = ctx.SpawnPrefab(Item, below.point + Vector3.up * .3f);
                if (item == null) yield break;
                FixtureScenery.Track(ctx, item, Item);
                var itemBody = item.GetComponent<Rigidbody>();
                var itemPart = itemBody ? item.GetComponentsInChildren<Collider>()
                    .Where(c => c.enabled && !c.isTrigger && c.attachedRigidbody == itemBody)
                    .OrderByDescending(c => c.bounds.size.sqrMagnitude).FirstOrDefault() : null;
                if (itemPart == null) { ctx.Fail($"the {Item} item has no solid collider on a rigidbody"); yield break; }
                bool rested = false;
                yield return Rest(ctx, itemBody, ok => rested = ok);
                if (!rested) yield break;

                var direction = (itemPart.bounds.center - part.bounds.center).normalized;
                ctx.Log(F("creature part={0} center={1} extents={2}; item at {3}; direction={4} ({5:0.#} degrees from down)",
                    part.name, part.bounds.center, part.bounds.extents, itemPart.bounds.center, direction,
                    Vector3.Angle(direction, Vector3.down)));
                if (Vector3.Angle(direction, Vector3.down) > 45f)
                {
                    ctx.Fail("fixture: the item did not come to rest under the creature");
                    yield break;
                }
                if (!OnlyKnownHits(ctx, creature, body, direction, item, Item)) yield break;
                var hits = Ray(part, direction);
                foreach (var h in hits) ctx.Log("ray hit " + Describe(h, body));
                var nearest = hits.FirstOrDefault(h => h.rigidbody != body);
                var behind = hits.FirstOrDefault(h => h.rigidbody == null);
                ctx.Assert(nearest.collider != null && nearest.rigidbody == itemBody,
                    "the nearest hit that is not the creature's own body is the dropped item (the hit 0.7.0 took and refused)");
                ctx.Assert(behind.collider != null && (1 << behind.collider.gameObject.layer & terrain) != 0 &&
                    behind.distance > nearest.distance, "behind the item, the first hit without a rigidbody is terrain");
                if (nearest.collider == null || behind.collider == null) yield break;
                ctx.Log(F("item distance={0:R} terrain distance={1:R}", nearest.distance, behind.distance));

                var capture = FixedSurface.Capture(creature, direction, Gap, Tolerance, Alignment, true);
                ctx.Assert(capture != null, "the capture looks past the dropped item and takes the terrain");
                if (capture != null)
                {
                    ctx.Log(F("capture point={0} normal={1} id={2}", capture.Point, capture.Normal, capture.Id));
                    ctx.Assert(Vector3.Distance(capture.Point, behind.point) <= .001f,
                        "the capture's point is the terrain hit behind the item");
                    ctx.Assert(behind.collider.attachedRigidbody == null, "the anchor's collider has no rigidbody");
                    ctx.AssertEqual(capture.Id, ZDOID.None, "the terrain anchor has no network identity");
                    ctx.Assert(capture.TryError(out _), "the capture's first recheck accepts it on the same frame");
                }

                var spot = ClearSpot(ctx, "floor", 150f, SpotStep, FloorHalf);
                if (spot == null) yield break;
                var floorAt = spot.Value + Vector3.up * .2f;
                var floor = ctx.SpawnPrefab(Floor, floorAt);
                if (floor == null) yield break;
                FixtureScenery.Track(ctx, floor, Floor);
                yield return Waits.FixedSteps(2);
                var floorParts = floor.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger).ToList();
                if (floorParts.Count == 0) { ctx.Fail($"fixture: the {Floor} has no solid collider"); yield break; }
                var extent = floorParts[0].bounds;
                foreach (var c in floorParts) extent.Encapsulate(c.bounds);
                if (Mathf.Max(floorAt.x - extent.min.x, extent.max.x - floorAt.x,
                    floorAt.z - extent.min.z, extent.max.z - floorAt.z) > FloorHalf)
                {
                    ctx.Fail(F("fixture: the {0} (bounds {1}) reaches past the {2:0.##} m footprint checked for terrain", Floor, extent,
                        FloorHalf));
                    yield break;
                }
                float top = extent.max.y;
                Character second = null;
                yield return Creatures.Spawn(ctx, Creatures.Boar, new Vector3(floorAt.x, top + Drop, floorAt.z), c => second = c);
                if (second == null) yield break;
                standing = false;
                yield return Stand(ctx, second, g => g.transform.IsChildOf(floor.transform), "the second creature stands on the floor",
                    ok => standing = ok);
                if (!standing) yield break;
                var secondBody = second.GetComponent<Rigidbody>();
                var secondPart = MainPart(second, secondBody);
                if (secondPart == null) { ctx.Fail("the second creature has no solid collider on its rigidbody"); yield break; }
                if (!OneCaster(ctx, second, secondBody)) yield break;
                if (!OnlyKnownHits(ctx, second, secondBody, Vector3.down, floor, Floor)) yield break;
                var floorHits = Ray(secondPart, Vector3.down);
                foreach (var h in floorHits) ctx.Log("floor ray hit " + Describe(h, secondBody));
                var first = floorHits.FirstOrDefault(h => h.rigidbody == null);
                ctx.Assert(first.collider != null && first.collider.GetComponentInParent<Piece>() != null,
                    "the first hit without a rigidbody under the second creature is the built floor");
                var under = floorHits.FirstOrDefault(h => IsTerrain(h.collider));
                float underGap = under.collider != null ? Vector3.Distance(secondPart.ClosestPoint(under.point), under.point) : float.NaN;
                ctx.Log(F("floor distance={0:R} terrain distance={1:R} terrain gap={2:R}/{3:R}", first.distance, under.distance,
                    underGap, Gap));
                ctx.Assert(first.collider != null && under.collider != null && under.distance > first.distance && underGap <= Gap,
                    "the terrain lies behind the floor on the ray and within the body's gap");
                int before = refusals.Lines.Count;
                var refused = FixedSurface.Capture(second, Vector3.down, Gap, Tolerance, Alignment, true);
                ctx.Assert(refused == null, "a built floor in front of the terrain still refuses the capture");
                var reasons = refusals.Lines.Skip(before).ToList();
                foreach (var line in reasons) ctx.Log("refusal: " + line);
                ctx.Assert(reasons.Any(l => l.Contains(Rejected + "piece")), "the refusal names the piece");
                ctx.AssertEqual(before, 0, "the first capture logged no refusal");
                ctx.AssertEqual(string.Join(" | ", problems.Lines), "", "Volund warnings and errors");
            }
        }

        private sealed class FloorBeside
        {
            internal ItemDrop Drop;
            internal GameObject Floor;
            internal Bounds Extent;
            internal Vector3 Center, Nearest;
            internal float Gap, Rise;
        }

        private static IEnumerator BuildFloorBeside(TestContext ctx, Vector3 spot, System.Action<FloorBeside> built)
        {
            var item = ctx.SpawnPrefab(Item, spot + Vector3.up * .3f);
            if (item == null) yield break;
            FixtureScenery.Track(ctx, item, Item);
            var drop = item.GetComponent<ItemDrop>();
            var itemBody = item.GetComponent<Rigidbody>();
            if (drop == null || itemBody == null) { ctx.Fail($"fixture: the {Item} item has no ItemDrop or rigidbody"); yield break; }
            bool rested = false;
            yield return Rest(ctx, itemBody, ok => rested = ok);
            if (!rested) yield break;

            var floorAt = FloorPlace(itemBody.position, out float rise);
            var floor = ctx.SpawnPrefab(Floor, floorAt);
            if (floor == null) yield break;
            FixtureScenery.Track(ctx, floor, Floor);
            yield return Waits.FixedSteps(2);
            var floorParts = floor.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger).ToList();
            if (floorParts.Count == 0) { ctx.Fail($"fixture: the {Floor} has no solid collider"); yield break; }

            if (!Inspect(ctx, drop, out var control)) yield break;
            var center = Unity(control.Center);
            var nearest = floorParts.Select(c => c.ClosestPoint(center)).OrderBy(at => Vector3.Distance(at, center)).First();
            float gap = Vector3.Distance(nearest, center);
            ctx.Log(F("item centre {0}; floor at {1} over terrain that rises {2:0.###} m, nearest floor collider {3:R} m from the item centre",
                center, floorAt, rise, gap));
            if (gap < NearestFloor || gap > FarthestFloor)
            {
                ctx.Fail(F("fixture: the floor lies {0:R} m from the item, outside {1:0.##}-{2:0.##} m", gap, NearestFloor, FarthestFloor));
                yield break;
            }
            var extent = floorParts[0].bounds;
            foreach (var c in floorParts) extent.Encapsulate(c.bounds);
            built(new FloorBeside { Drop = drop, Floor = floor, Extent = extent, Center = center, Nearest = nearest, Gap = gap, Rise = rise });
        }

        private static Vector3 FloorPlace(Vector3 item, out float rise)
        {
            float ground = ZoneSystem.instance.GetGroundHeight(item);
            var best = FloorSides.Select(side => item + FloorOffset * side)
                .Select(at => (At: at, Heights: FloorProbes.SelectMany(x => FloorProbes.Select(z =>
                    ZoneSystem.instance.GetGroundHeight(at + new Vector3(x, 0f, z)))).ToList()))
                .Select(place => (place.At, Low: place.Heights.Min(), High: place.Heights.Max()))
                .OrderBy(place => SolidOver(place.At, place.Low, place.High))
                .ThenBy(place => Mathf.Max(place.High - ground, ground - place.Low)).First();
            rise = best.High - best.Low;
            return new Vector3(best.At.x, Mathf.Max(best.High, ground) + FloorLift, best.At.z);
        }

        private static bool SolidOver(Vector3 at, float low, float high)
        {
            float half = FloorProbes.Max();
            var column = new Bounds();
            column.SetMinMax(new Vector3(at.x - half, low - BelowGround, at.z - half), new Vector3(at.x + half, high + 2f * AboveFloor, at.z + half));
            return InStrip(column).Any(c => !c.isTrigger);
        }

        private static bool Inspect(TestContext ctx, ItemDrop drop, out BodyFrame frame)
        {
            if (LooseBodies.TryInspect(drop, out frame) && frame.Path != null) return true;
            ctx.Fail("fixture: the dropped item gives no path to inspect");
            return false;
        }

        private static IEnumerator WiderClearanceBody(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var spot = ClearSpot(ctx, "clearance", 210f, SpotStep, ClearanceHalf);
                if (spot == null) yield break;
                FloorBeside beside = null;
                yield return BuildFloorBeside(ctx, spot.Value, b => beside = b);
                if (beside == null) yield break;

                float wide = beside.Gap + Beyond - ItemFootprint;
                if (!Inspect(ctx, beside.Drop, out var control)) yield break;
                ctx.AssertEqual(control.Path.Clearance(control.Center, control.Center, ItemFootprint, wide, default), BodyObstacle.Structure,
                    "fixture: one wide clearance on a fresh frame sees the floor");

                if (!Inspect(ctx, beside.Drop, out var frame)) yield break;
                var at = frame.Center;
                ctx.AssertEqual(frame.Path.Clearance(at, at, ItemFootprint, NarrowClearance, default), BodyObstacle.None,
                    "fixture: the narrow clearance reaches nothing");
                ctx.AssertEqual(frame.Path.Clearance(at, at, ItemFootprint, wide, default), BodyObstacle.Structure,
                    "a wider clearance after a narrow one on the same frame sees the floor");
                ctx.AssertEqual(string.Join(" | ", problems.Lines), "", "Volund warnings and errors");
            }
        }

        private static IEnumerator ShiftedClearanceBody(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                Vector3? spot = null;
                yield return SpotOverWaterBox(ctx, "shifted clearance", ClearanceHalf, at => spot = at);
                if (spot == null) yield break;
                FloorBeside beside = null;
                yield return BuildFloorBeside(ctx, spot.Value, b => beside = b);
                if (beside == null) yield break;

                if (beside.Rise > LevelRise)
                {
                    ctx.Fail(F("fixture: the terrain under the floor rises {0:0.###} m, more than {1:0.##} m", beside.Rise, LevelRise));
                    yield break;
                }

                var toward = beside.Nearest - beside.Center;
                float clearance = ShiftedReach * Mathf.Max(Mathf.Abs(toward.x), Mathf.Abs(toward.y), Mathf.Abs(toward.z)) - ItemFootprint;
                ctx.Log(F("the floor lies {0} from the item; radius {1:0.###} m, the shifted point is {2:0.###} m from the floor",
                    toward, clearance + ItemFootprint, (1f - Shift) * toward.magnitude));
                var shifted = Numeric(beside.Center + Shift * toward);
                var item = Numeric(beside.Center);
                BodyObstacle Clear(IBodyPath path, System.Numerics.Vector3 at) => path.Clearance(at, at, ItemFootprint, clearance, default);

                if (!Inspect(ctx, beside.Drop, out var fresh)) yield break;
                ctx.AssertEqual(Clear(fresh.Path, shifted), BodyObstacle.Structure,
                    "fixture: the shifted clearance alone on a fresh frame sees the floor");
                if (!Inspect(ctx, beside.Drop, out fresh)) yield break;
                ctx.AssertEqual(Clear(fresh.Path, item), BodyObstacle.None, "fixture: the clearance at the item reaches nothing");
                if (ctx.Failed) yield break;

                if (!Inspect(ctx, beside.Drop, out var frame)) yield break;
                ctx.AssertEqual(Clear(frame.Path, item), BodyObstacle.None, "first on the frame, the clearance at the item reaches nothing");
                ctx.AssertEqual(Clear(frame.Path, shifted), BodyObstacle.Structure,
                    "after the clearance at the item, the shifted one on the same frame sees the floor");

                int terrain = LayerMask.GetMask("terrain");
                var above = new Vector3(beside.Extent.center.x, beside.Extent.max.y + AboveFloor, beside.Extent.center.z);
                if (!Physics.Raycast(above, Vector3.down, out var under, Above, terrain, QueryTriggerInteraction.Ignore) ||
                    !Physics.Raycast(beside.Center, Vector3.down, out var bare, BareDepth, terrain, QueryTriggerInteraction.Ignore) ||
                    under.collider != bare.collider)
                {
                    ctx.Fail("fixture: the item and the floor do not stand over one terrain tile");
                    yield break;
                }
                var over = Numeric(above);
                float depth = under.distance + BelowGround;
                if (!Inspect(ctx, beside.Drop, out fresh)) yield break;
                bool found = fresh.Path.DrySupport(over, depth, out float top);
                ctx.Log(F("over the floor at {0}: support {1:R}, terrain {2:R}", above, top, under.point.y));
                if (!found || top - under.point.y < LeastRise || !Physics.Raycast(above, Vector3.down, out var stands, Above,
                    Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) ||
                    !stands.collider.transform.IsChildOf(beside.Floor.transform) || Mathf.Abs(top - stands.point.y) > SameHeight)
                {
                    ctx.Fail("fixture: on a fresh frame the support over the floor is not the floor's top, clear of the terrain");
                    yield break;
                }

                if (!Inspect(ctx, beside.Drop, out frame)) yield break;
                bool dry = frame.Path.DrySupport(item, BareDepth, out float ground);
                if (!dry || Mathf.Abs(ground - bare.point.y) > SameHeight)
                {
                    ctx.Fail(F("fixture: the support under the item is {0:R}, not the terrain at {1:R}", ground, bare.point.y));
                    yield break;
                }
                ctx.AssertEqual(Clear(frame.Path, item), BodyObstacle.None, "after the support under the item, the clearance beside the floor reaches nothing");
                found = frame.Path.DrySupport(over, depth, out float height);
                ctx.Assert(found && Mathf.Abs(height - top) <= SameHeight,
                    F("over the floor the support is its top {0:R} as on a fresh frame: {1:R}, terrain {2:R}", top, height, under.point.y));
                var strip = new Bounds(above, new Vector3(2f * ItemFootprint, 0f, 2f * ItemFootprint));
                strip.Encapsulate(under.point + Vector3.down * BelowGround);
                var met = InStrip(strip);
                ctx.Log("the strip over the floor meets " + Listed(met));
                if (met.Count == 0 || met.Any(c => !c.transform.IsChildOf(beside.Floor.transform)))
                {
                    ctx.Fail("fixture: the strip over the floor does not meet the floor alone, but " + Listed(met));
                    yield break;
                }
                ctx.Assert(!((IBodyCorridor)frame.Path).TryLandingFloor(over, over, ItemFootprint, depth, out _),
                    "on the same frame a strip with the floor under it is not certified as terrain");

                Remove(beside.Floor);
                yield return Waits.Until(ctx, () => !beside.Floor, 5f, "fixture: the floor is gone");
                if (ctx.Failed) yield break;
                yield return Waits.FixedSteps(2);
                met = InStrip(strip);
                if (met.Count > 0) { ctx.Fail("fixture: with the floor gone the strip still meets " + Listed(met)); yield break; }
                if (!Inspect(ctx, beside.Drop, out fresh)) yield break;
                fresh.Path.DrySupport(item, BareDepth, out _);
                ((IBodyCorridor)fresh.Path).Prepare(over, over, clearance, depth);
                ctx.Assert(((IBodyCorridor)fresh.Path).TryLandingFloor(over, over, ItemFootprint, depth, out _),
                    "control: with the floor gone, the prepared strip over the same ground is certified");
                ctx.AssertEqual(string.Join(" | ", problems.Lines), "", "Volund warnings and errors");
            }
        }

        private static IEnumerator GateOutlivesLeaseBody(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var ground = ClearSpot(ctx, "creature", 60f, -SpotStep, CreatureHalf);
                if (ground == null) yield break;
                Character creature = null;
                yield return Creatures.Spawn(ctx, Creatures.Boar, ground.Value + Vector3.up * Drop, c => creature = c);
                if (creature == null) yield break;
                bool standing = false;
                yield return Stand(ctx, creature, IsTerrain, "the creature stands on the terrain", ok => standing = ok);
                if (!standing) yield break;
                yield return GateAcrossLeases(ctx, scope, "the " + Creatures.Boar,
                    source => CreatureBodies.Claim(creature, source, (frame, dt) => System.Numerics.Vector3.Zero, null),
                    source => creature && CreatureBodies.CanClaim(creature, source), null);
                if (ctx.Failed) yield break;

                var spot = ClearSpot(ctx, "item", 210f, SpotStep, CreatureHalf);
                if (spot == null) yield break;
                var item = ctx.SpawnPrefab(Item, spot.Value + Vector3.up * .3f);
                if (item == null) yield break;
                FixtureScenery.Track(ctx, item, Item);
                var drop = item.GetComponent<ItemDrop>();
                var itemBody = item.GetComponent<Rigidbody>();
                if (drop == null || itemBody == null) { ctx.Fail($"fixture: the {Item} item has no ItemDrop or rigidbody"); yield break; }
                bool rested = false;
                yield return Rest(ctx, itemBody, ok => rested = ok);
                if (!rested) yield break;
                int stack = LooseBodies.Stack(drop);
                yield return GateAcrossLeases(ctx, scope, "the dropped " + Item,
                    source => LooseBodies.Claim(drop, source, (frame, dt) => System.Numerics.Vector3.Zero, null),
                    source => drop && LooseBodies.CanClaim(drop, source), () =>
                    {
                        drop.SetStack(stack + 1);
                        ctx.AssertEqual(LooseBodies.Stack(drop), stack + 1, $"fixture: the {Item} stack is changed between the leases");
                    });
                ctx.AssertEqual(string.Join(" | ", problems.Lines), "", "Volund warnings and errors");
            }
        }

        private static IEnumerator GateAcrossLeases(TestContext ctx, Scope scope, string what, System.Func<Source, BodyLease> claim,
            System.Func<Source, bool> free, System.Action between)
        {
            yield return Waits.Until(ctx, () => free(Driver), 5f, $"fixture: {what} can be claimed");
            if (ctx.Failed) yield break;
            var first = scope.Add("the first lease on " + what, claim(Driver));
            if (first == null) { ctx.Fail($"fixture: the first claim on {what} was refused"); yield break; }
            int asked = 0;
            var gate = scope.Add("the gate on " + what, first.Subject.Gate(Gatekeeper, new[] { Rival }, _ => { asked++; return "kept"; }));
            ctx.Assert(claim(Rival) == null, $"{what}: with the first lease held, the gate refuses the rival");
            ctx.AssertEqual(asked, 1, $"{what}: the gate was asked once for the first refused claim");
            ctx.Assert(first.IsActive, $"{what}: the first lease is still held");
            first.Dispose();
            between?.Invoke();
            yield return Waits.FixedSteps(2);
            yield return Waits.Until(ctx, () => free(Rival), 5f, $"fixture: {what} is free for the rival, gates aside");
            if (ctx.Failed) yield break;

            ctx.Assert(claim(Rival) == null, $"{what}: with no lease left, the gate still refuses the rival");
            ctx.AssertEqual(asked, 2, $"{what}: the gate was asked once for the second refused claim");
            gate.Dispose();
            var second = scope.Add("the rival's lease on " + what, claim(Rival));
            ctx.Assert(second != null, $"{what}: with the gate disposed, the rival is admitted");
            ctx.AssertEqual(asked, 2, $"{what}: a disposed gate is not asked");
            if (second == null) yield break;
            ctx.Assert(ReferenceEquals(first.Subject, second.Subject), $"{what}: both leases are on the same loaded body");
            ctx.Assert(second.Activate(), $"{what}: the rival's lease is activated");
            yield return Waits.Until(ctx, () => second.CommandsApplied > 0, 5f, $"{what}: the rival's lease moves the body");
            second.Dispose();
        }

        private static Vector3 Unity(System.Numerics.Vector3 v) => new Vector3(v.X, v.Y, v.Z);

        private static IEnumerator StandingSeamBody(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var spot = ClearSpot(ctx, "route", 330f, SpotStep, RouteHalf);
                if (spot == null) yield break;
                yield return ctx.TeleportTo(spot.Value);
                if (ctx.Failed) yield break;
                var player = Player.m_localPlayer;
                if (player == null) { ctx.Fail("no local player"); yield break; }
                bool standing = false;
                yield return Stand(ctx, player, IsTerrain, "the player stands on terrain at the route spot", ok => standing = ok);
                if (!standing) yield break;
                var tile = player.GetLastGroundCollider();

                var heading = Vector3.ProjectOnPlane(player.transform.forward, Vector3.up).normalized;
                if (heading == Vector3.zero) heading = Vector3.forward;
                var ahead = player.transform.position + heading * AimAhead;
                if (!Physics.Raycast(ahead + Vector3.up * Above, Vector3.down, out var aimed, 2f * Above, Physics.DefaultRaycastLayers,
                    QueryTriggerInteraction.Ignore) || aimed.collider != tile)
                {
                    ctx.Fail(F("fixture: the ground {0:0.##} m ahead of the player is not the tile under the player", AimAhead));
                    yield break;
                }
                var footprint = FixedSurface.Aim(player, aimed.point, AimReach, RouteSkin, RouteAlignment, out var aimRefusal);
                if (footprint == null) { ctx.Fail("fixture: aiming at the terrain ahead gave no footprint: " + aimRefusal); yield break; }
                var sampled = footprint.Sample(default, new System.Numerics.Vector3(heading.x, heading.y, heading.z), RouteReach, BootWidth,
                    RouteSkin, out _, out _, out _);
                if (sampled != C.SurfaceResult.Clear)
                {
                    ctx.Fail(F("fixture: sampling the footing in place gave {0} ({1})", sampled, footprint.LastRefusal));
                    yield break;
                }
                var route = footprint.FindWalkOnRoute(RouteSkin);
                if (route == null) { ctx.Fail("fixture: no walk-on route on the terrain under the player: " + footprint.LastRefusal); yield break; }
                var destination = Unity(route.Destination);
                if (!Physics.Raycast(destination, Vector3.down, out var support, 2f * Above, Physics.DefaultRaycastLayers,
                    QueryTriggerInteraction.Ignore) || support.collider != tile)
                {
                    ctx.Fail(F("fixture: the ground under the route's destination {0} is not the tile under the player", destination));
                    yield break;
                }
                ctx.Log(F("route on {0}, bounds {1}; destination {2}", Named(tile), tile.bounds, destination));
                ctx.Assert(MeasureGrounded(ctx, route, "on the support's own tile"),
                    "standing on the support's own terrain tile, the route reports grounded");

                var across = Diagonal(ctx, tile, footprint.WalkableNormalY);
                if (across == null) yield break;
                yield return ctx.TeleportTo(across.Value.point);
                if (ctx.Failed) yield break;
                standing = false;
                yield return Stand(ctx, player, g => g == across.Value.collider, "the player stands on the diagonal terrain tile",
                    ok => standing = ok);
                if (!standing) yield break;
                ctx.Assert(!MeasureGrounded(ctx, route, "on a tile that shares no edge with the support's"),
                    "standing on a terrain tile that shares no edge with the support's tile, the route does not report grounded");
                ctx.AssertEqual(string.Join(" | ", problems.Lines), "", "Volund warnings and errors");
            }
        }

        private static IEnumerator DrivePoseBody(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                if (!BodyHoldScenarios.FindFollowLane(ctx, out var start, out var goal))
                {
                    ctx.Fail("fixture: no dry, clear and gentle lane near home for a creature to run along");
                    yield break;
                }
                var target = new GameObject("Drive pose follow target");
                scope.Undo("the follow target", () => Object.Destroy(target));
                target.transform.position = goal;

                yield return DrivenPose(ctx, scope, Runner, start, target, mustRun: true, mustGround: false);
                yield return DrivenPose(ctx, scope, Warrior, start, target, mustRun: false, mustGround: true);
                ctx.AssertEqual(string.Join(" | ", problems.Lines), "", "Volund warnings and errors");
            }
        }

        private static IEnumerator DrivenPose(TestContext ctx, Scope scope, string prefab, Vector3 start, GameObject target, bool mustRun, bool mustGround)
        {
            Character creature = null;
            scope.Undo("the " + prefab, () => Remove(creature ? creature.gameObject : null));
            yield return Creatures.Spawn(ctx, prefab, start, c => creature = c);
            if (creature == null) yield break;
            var sync = creature.GetComponent<ZSyncAnimation>();
            var body = creature.GetComponent<Rigidbody>();
            var animator = creature.GetComponentInChildren<Animator>();
            var data = creature.GetComponent<ZNetView>().GetZDO();
            if (!sync || !body || !animator || data == null || !(creature.GetBaseAI() is MonsterAI ai))
            {
                ctx.Fail(F("fixture: {0} needs a ZSyncAnimation, a rigidbody, an animator, a ZDO and a MonsterAI", prefab));
                yield break;
            }
            bool hasGround = sync.HasParameter(OnGround, AnimatorControllerParameterType.Bool);
            var missing = SpeedParameters.Where(p => !sync.HasParameter(p.Name, p.Type)).Select(p => p.Type + " " + p.Name).ToList();
            if (mustGround && !hasGround) missing.Add(AnimatorControllerParameterType.Bool + " " + OnGround);
            if (missing.Count != 0)
            {
                ctx.Fail(F("fixture: {0}'s animator lacks {1}; it has {2}", prefab, string.Join(", ", missing),
                    animator.parameterCount == 0 ? "none" : string.Join(", ", animator.parameters.Select(p => p.type + " " + p.name))));
                yield break;
            }
            ctx.Log(F("{0}'s animator has {1}{2}", prefab, hasGround ? "" : "no ", OnGround));
            int forward = ZSyncAnimation.GetHash(ForwardSpeed), sideway = ZSyncAnimation.GetHash(SidewaySpeed), onGround = ZSyncAnimation.GetHash(OnGround);

            ai.MakeTame();
            ai.SetFollowTarget(target);
            ai.enabled = true;
            bool Stands() => creature && creature.IsOnGround() && CreatureBodies.CanClaim(creature, Driver) && (!hasGround || animator.GetBool(onGround));
            bool Runs() => Stands() && animator.GetFloat(forward) > Running;
            bool ran, ready = true;
            float end = Time.realtimeSinceStartup + RunSeconds;
            while (!(ran = Runs()) && Time.realtimeSinceStartup < end) yield return null;
            string who = ran ? prefab : F("{0} (the running part was {1}'s)", prefab, Runner);
            if (!ran && mustRun)
            {
                ctx.Fail(F("control: {0} runs and its animator shows it: not seen within {1} s", prefab, RunSeconds));
                yield break;
            }
            if (!ran) yield return Waits.Until(ctx, Stands, 5f, F("control: {0} stands on the ground and its animator shows it", who), ok => ready = ok);
            if (!ready) yield break;

            var velocity = Vector3.zero;
            var lease = scope.Add("the lease on " + prefab, CreatureBodies.Claim(creature, Driver, (frame, dt) => Numeric(velocity), null));
            if (lease == null || !lease.Activate()) { ctx.Fail(F("{0} could not be claimed and activated", who)); yield break; }
            float forwardCaught = animator.GetFloat(forward), sidewayCaught = animator.GetFloat(sideway);
            ctx.Log(F("{0} caught with {1} {2:R} and {3} {4:R}", who, ForwardSpeed, forwardCaught, SidewaySpeed, sidewayCaught));
            if (ran) ctx.Assert(forwardCaught > Running, F("control: {0}'s {1} is above {2} when the drive starts", who, ForwardSpeed, Running));

            void Rests(string state, string name, int hash, float caught)
            {
                float shown = animator.GetFloat(hash), sent = data.GetFloat(AnimatorSalt + hash, Mathf.Abs(caught) > Running ? float.NaN : 0f);
                ctx.Log(F("{0} {1}: {2} {3:R} on the animator, {4:R} in the ZDO", who, state, name, shown, sent));
                ctx.Assert(Mathf.Abs(shown) <= Rested, F("{0} {1}: the animator's {2} rests", who, state, name));
                // ZSyncAnimation.SetFloat sends nothing while the animator is already within its dead band of the new value.
                ctx.Assert(sent == 0f || Mathf.Abs(caught) < SetFloatDeadBand && Mathf.Abs(sent) <= Rested,
                    F("{0} {1}: the other clients get {2} 0", who, state, name));
            }

            yield return Waits.FixedSteps(CaughtSteps);
            if (hasGround) ctx.Assert(creature && creature.IsOnGround() && animator.GetBool(onGround),
                F("{0} just caught: on the ground, and the animator's {1} is true", who, OnGround));
            int second = Mathf.CeilToInt(1f / Time.fixedDeltaTime);
            yield return Waits.FixedSteps(second);
            if (!creature || !lease.IsActive) { ctx.Fail(F("the drive ended while {0} was held still", who)); yield break; }
            Rests("held still", ForwardSpeed, forward, forwardCaught);
            Rests("held still", SidewaySpeed, sideway, sidewayCaught);
            ctx.Log(F("{0} held still: on the ground {1}", who, creature.IsOnGround()));
            if (hasGround) ctx.AssertEqual(animator.GetBool(onGround), creature.IsOnGround(), F("{0} held still: the animator's {1} is the real state", who, OnGround));

            float from = body.position.y;
            velocity = Vector3.up * LiftSpeed;
            yield return Waits.FixedSteps(second);
            if (!creature || !lease.IsActive) { ctx.Fail(F("the drive ended while {0} was lifted", who)); yield break; }
            ctx.Log(F("{0} lifted {1:0.###} m in a second", who, body.position.y - from));
            Rests("lifted", ForwardSpeed, forward, forwardCaught);
            Rests("lifted", SidewaySpeed, sideway, sidewayCaught);
            ctx.Assert(!creature.IsOnGround(), F("{0} lifted: not on the ground", who));
            if (hasGround) ctx.Assert(!animator.GetBool(onGround), F("{0} lifted: the animator's {1} is false", who, OnGround));
            lease.Dispose();
            Remove(creature.gameObject);
        }

        private static IEnumerator DeckReleaseBody(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var harmony = new Harmony(ScenarioPlugin.Guid + ".bodies.deck-release");
                scope.Undo("the walking-step postfix", () => { harmony.UnpatchSelf(); s_walker = null; s_walks = 0; });
                harmony.Patch(AccessTools.Method(typeof(Character), "UpdateWalking"),
                    postfix: new HarmonyMethod(typeof(BodiesScenarios), nameof(CountWalk)));

                var spot = LevelSpot(ctx, "ship", ShipHalf);
                if (spot == null) yield break;
                var raft = ctx.SpawnPrefab(Raft, spot.Value + Vector3.up * DeckProbe);
                if (raft == null) yield break;
                FixtureScenery.Track(ctx, raft, Raft);
                scope.Undo("the ship", () => Remove(raft));
                var ship = raft.GetComponent<Ship>();
                var hull = raft.GetComponent<Rigidbody>();
                if (!ship || !hull) { ctx.Fail($"fixture: the {Raft} has no Ship or rigidbody"); yield break; }
                SetDown(raft, hull, spot.Value.y + ShipDrop);
                bool ok = false;
                yield return Rest(ctx, hull, held => ok = held, "the ship");
                if (!ok) yield break;
                float tilt = Vector3.Angle(raft.transform.up, Vector3.up);
                ctx.Log(F("the {0} rests at {1}, tilted {2:0.##} degrees", Raft, hull.position, tilt));
                if (tilt > MaxTilt || !ship.IsOwner()) { ctx.Fail("fixture: the ship does not lie flat, or is not owned here"); yield break; }
                if (!FindDeckLane(hull, out var start, out var end)) { ctx.Fail("fixture: no free lane on the ship's deck"); yield break; }
                ctx.Log(F("deck lane from {0} to {1} in the ship's space", start, end));

                Character creature = null;
                yield return Creatures.Spawn(ctx, Creatures.Boar, hull.transform.TransformPoint(start) + Vector3.up * Drop, c => creature = c);
                if (creature == null) yield break;
                scope.Undo("the creature", () => Remove(creature ? creature.gameObject : null));
                var body = creature.GetComponent<Rigidbody>();
                yield return Stand(ctx, creature, g => g.attachedRigidbody == hull, "the creature stands on the ship's deck", held => ok = held);
                if (!ok) yield break;
                yield return Waits.Until(ctx, () => creature && creature.GetStandingOnShip() == ship &&
                    (Rigidbody)LastAttachBody.GetValue(creature) == hull && CreatureBodies.CanClaim(creature, Driver), 5f,
                    "control: the game has stored the creature's spot on the ship");
                if (ctx.Failed) yield break;
                var stored = (Vector3)LastAttachPos.GetValue(creature);

                var way = new[] { hull.transform.InverseTransformPoint(body.position) + Vector3.up * Hover, end + Vector3.up * Hover, end + Vector3.down * Press };
                int leg = 0, landing = way.Length - 1;
                var lease = scope.Add("the lease", CreatureBodies.Claim(creature, Driver, (frame, dt) =>
                {
                    var gap = hull.transform.TransformPoint(way[leg]) - body.position;
                    if (leg < landing && gap.magnitude < Arrived) gap = hull.transform.TransformPoint(way[++leg]) - body.position;
                    return Numeric(Vector3.ClampMagnitude(gap / dt, leg == landing ? LowerSpeed : DriveSpeed));
                }, null));
                if (lease == null || !lease.Activate()) { ctx.Fail("the standing creature could not be claimed and activated"); yield break; }
                yield return Waits.Until(ctx, () => leg == landing && creature && creature.GetStandingOnShip() == ship, 15f,
                    "the drive sets the creature down on the deck again");
                if (ctx.Failed) yield break;
                yield return Waits.FixedSteps(LandedSteps);
                if (!creature || !hull || !lease.IsActive) { ctx.Fail("the drive ended before the release"); yield break; }

                var released = hull.transform.InverseTransformPoint(body.position);
                float moved = Vector3.Distance(released, stored);
                ctx.Log(F("released at {0} in the ship's space, {1:0.###} m from the stored spot {2}", released, moved, stored));
                ctx.Assert(creature.GetStandingOnShip() == ship, "at the release the creature stands on the ship");
                ctx.Assert(moved >= MinMoved, F("at the release the creature is at least {0} m from its stored spot", MinMoved));
                s_walks = 0;
                s_walker = creature;
                lease.Dispose();

                float strayed = float.NaN;
                for (int step = 0, logged = 0; s_walks < ReleasedSteps && step < 4 * ReleasedSteps; step++)
                {
                    yield return new WaitForFixedUpdate();
                    if (!creature || !hull) { ctx.Fail("the creature or the ship is gone after the release"); yield break; }
                    strayed = Vector3.Distance(hull.transform.InverseTransformPoint(body.position), released);
                    if (s_walks < logged + LogEvery) continue;
                    logged = s_walks;
                    ctx.Log(F("after {0} walking steps: {1:0.###} m from where it was released", s_walks, strayed));
                }
                ctx.AssertEqual(s_walks, ReleasedSteps, "the game ran its walking steps after the release");
                ctx.Assert(strayed <= MaxStrayed, F("the creature stays within {0} m of where it was released", MaxStrayed));
                ctx.AssertEqual(string.Join(" | ", problems.Lines), "", "Volund warnings and errors");
            }
        }

        private static void CountWalk(Character __instance, bool __runOriginal)
        {
            if (__runOriginal && s_walker && __instance == s_walker) s_walks++;
        }

        private static System.Numerics.Vector3 Numeric(Vector3 v) => new System.Numerics.Vector3(v.x, v.y, v.z);

        private static void Remove(GameObject placed)
        {
            var view = placed ? placed.GetComponent<ZNetView>() : null;
            if (view && ZNetScene.instance && view.IsValid() && view.IsOwner()) view.Destroy();
        }

        private static void SetDown(GameObject placed, Rigidbody body, float bottom)
        {
            float lowest = placed.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger).Min(c => c.bounds.min.y);
            var to = placed.transform.position + Vector3.up * (bottom - lowest);
            body.position = to;
            placed.transform.position = to;
            Physics.SyncTransforms();
        }

        private static Vector3? LevelSpot(TestContext ctx, string what, float half)
        {
            var best = LevelSpot(half, (distance, degrees) => Creatures.Beside(ctx, distance, degrees), out float rise);
            if (best == null) ctx.Fail(F("fixture: no clear terrain for the {0} near home", what));
            else ctx.Log(F("{0} spot: {1}, terrain rises {2:0.###} m across it", what, best.Value, rise));
            return best;
        }

        private static Vector3? LevelSpot(float half, System.Func<float, float, Vector3> at, out float least)
        {
            Vector3? best = null;
            least = float.PositiveInfinity;
            foreach (float distance in SpotDistances)
                for (int k = 0; k < LevelBearings; k++)
                {
                    var centre = at(distance, 360f / LevelBearings * k);
                    if (Blocker(centre, half, out float height, out float rise) != null || rise >= least) continue;
                    least = rise;
                    best = new Vector3(centre.x, height, centre.z);
                }
            return best;
        }

        private static IEnumerator SpotOverWaterBox(TestContext ctx, string what, float half, System.Action<Vector3> found)
        {
            var boxes = WaterVolume.Instances.Where(v => v && v.m_heightmap).Select(v => v.GetComponent<Collider>()).Where(c => c).ToList();
            if (boxes.Count == 0 || WorldGenerator.instance == null) { ctx.Fail("fixture: no zone water or no world generator"); yield break; }
            float top = boxes.Max(c => c.bounds.max.y);
            ctx.Log(F("the zones' water boxes reach up to {0:R}, home lies at {1:R}", top, ctx.HomePosition.y));
            var places = HighMeadows(ctx.HomePosition, top + OverWater);
            foreach (var place in places)
            {
                yield return ctx.TeleportTo(place);
                if (ctx.Failed) yield break;
                yield return Waits.FixedSteps(2);
                var best = LevelSpot(half, (distance, degrees) => Around(place, distance, degrees), out float rise);
                if (best == null || best.Value.y - rise <= top)
                {
                    ctx.Log(F("no clear terrain above {0:0.#} m for the {1} at {2}", top, what, place));
                    continue;
                }
                ctx.Log(F("{0} spot: {1}, terrain rises {2:0.###} m across it", what, best.Value, rise));
                found(best.Value);
                yield break;
            }
            ctx.Fail(F("fixture: no clear terrain above {0:0.#} m for the {1} at {2} places within {3} zones of home", top, what, places.Count,
                FarthestZone));
        }

        private static List<Vector3> HighMeadows(Vector3 home, float least)
        {
            var middle = ZoneSystem.GetZonePos(ZoneSystem.GetZone(home));
            var steps = Enumerable.Range(-FarthestZone, 2 * FarthestZone + 1).ToList();
            return steps.SelectMany(x => steps.Select(z => new Vector3(x * ZoneSide, 0f, z * ZoneSide)))
                .OrderBy(offset => offset.sqrMagnitude).Select(offset => middle + offset)
                .Where(at => IsHighMeadow(at, least)).Take(HighPlaces)
                .Select(at => new Vector3(at.x, WorldGenerator.instance.GetHeight(at.x, at.z), at.z)).ToList();
        }

        private static bool IsHighMeadow(Vector3 middle, float least)
        {
            var world = WorldGenerator.instance;
            if (world.GetHeight(middle.x, middle.z) < least) return false;
            bool Meadow(float x, float z) => world.GetBiome(middle.x + x, middle.z + z) == Heightmap.Biome.Meadows;
            const float edge = ZoneSide / 2f;
            if (!Meadow(-edge, -edge) || !Meadow(-edge, edge) || !Meadow(edge, -edge) || !Meadow(edge, edge)) return false;
            float lowest = float.PositiveInfinity, highest = float.NegativeInfinity;
            for (float x = -HighHalf; x <= HighHalf; x += HighStep)
                for (float z = -HighHalf; z <= HighHalf; z += HighStep)
                {
                    float height = world.GetHeight(middle.x + x, middle.z + z);
                    lowest = Mathf.Min(lowest, height);
                    highest = Mathf.Max(highest, height);
                }
            return lowest >= least && highest - lowest <= HighRise;
        }

        private static Vector3 Around(Vector3 origin, float distance, float degrees)
        {
            var at = origin + Quaternion.Euler(0f, degrees, 0f) * Vector3.forward * distance;
            if (ZoneSystem.instance.GetGroundHeight(at, out float height)) at.y = height;
            return at;
        }

        private static List<Collider> InStrip(Bounds strip)
        {
            int water = LayerMask.GetMask("WaterVolume");
            int layers = water | LayerMask.GetMask("static_solid", "Default", "Default_small", "piece", "blocker");
            return Physics.OverlapSphere(strip.center, StripReach, layers, QueryTriggerInteraction.Collide)
                .Where(c => ((1 << c.gameObject.layer) & water) != 0 || (!c.isTrigger && c.attachedRigidbody == null))
                .Where(c => c.bounds.Intersects(strip)).ToList();
        }

        private static string Listed(List<Collider> colliders) => colliders.Count == 0 ? "nothing" :
            string.Join(", ", colliders.Select(c => F("{0} from {1:0.##} to {2:0.##}", Named(c), c.bounds.min.y, c.bounds.max.y)));

        private static bool FindDeckLane(Rigidbody hull, out Vector3 start, out Vector3 end)
        {
            var cells = new Dictionary<(int, int), Vector3?>();
            Vector3? Cell(int x, int z)
            {
                if (!cells.TryGetValue((x, z), out var deck)) cells[(x, z)] = deck = Deck(hull, x * DeckCell, z * DeckCell);
                return deck;
            }
            foreach (var (dx, dz) in new[] { (0, 1), (1, 0) })
                for (int x = -DeckCells; x <= DeckCells; x++)
                    for (int z = -DeckCells; z <= DeckCells; z++)
                    {
                        if (!(Cell(x, z) is Vector3 first)) continue;
                        bool Level(int along, int across) =>
                            Cell(x + dx * along + dz * across, z + dz * along + dx * across) is Vector3 deck && Mathf.Abs(deck.y - first.y) <= DeckStep;
                        if (!Enumerable.Range(-1, LaneCells + 3).All(along => Enumerable.Range(-1, 3).All(across => Level(along, across)))) continue;
                        start = first;
                        end = Cell(x + dx * LaneCells, z + dz * LaneCells).Value;
                        return true;
                    }
            start = end = default;
            return false;
        }

        private static Vector3? Deck(Rigidbody hull, float x, float z)
        {
            var from = hull.transform.TransformPoint(new Vector3(x, DeckProbe, z));
            foreach (var hit in Physics.RaycastAll(from, Vector3.down, 2f * DeckProbe, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
                .Where(h => h.rigidbody == hull && h.normal.y >= DeckNormal).OrderByDescending(h => h.point.y))
                if (!Physics.CheckCapsule(hit.point + Vector3.up * (RoomBottom + RoomRadius), hit.point + Vector3.up * (RoomTop - RoomRadius), RoomRadius,
                    Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                    return hull.transform.InverseTransformPoint(hit.point);
            return null;
        }

        private static bool MeasureGrounded(TestContext ctx, C.IStandingRoute route, string where)
        {
            bool clear = route.Measure(out var center, out bool grounded);
            var refusal = (route as C.ISurfaceDiagnostics)?.LastRefusal;
            ctx.Log(F("measure {0}: clear={1} grounded={2} refusal={3} centre={4}", where, clear, grounded, refusal, center));
            ctx.Assert(refusal != null && refusal != C.SurfaceRefusal.Unavailable && refusal != C.SurfaceRefusal.SupportChanged &&
                refusal != C.SurfaceRefusal.Wet, F("fixture: the measure {0} reached the ground test (refusal {1})", where, refusal));
            return grounded;
        }

        private static RaycastHit? Diagonal(TestContext ctx, Collider tile, float walkable)
        {
            var box = tile.bounds;
            int terrain = LayerMask.GetMask("terrain");
            foreach (var offset in DiagonalOffsets)
                for (int sx = -1; sx <= 1; sx += 2)
                    for (int sz = -1; sz <= 1; sz += 2)
                    {
                        var at = new Vector3((sx > 0 ? box.max.x : box.min.x) + sx * DiagonalStep * offset[0], box.max.y + Above,
                            (sz > 0 ? box.max.z : box.min.z) + sz * DiagonalStep * offset[1]);
                        string why = null;
                        if (!Physics.Raycast(at, Vector3.down, out var hit, Sky, terrain, QueryTriggerInteraction.Ignore))
                            why = "nothing below";
                        else if (!IsTerrain(hit.collider)) why = Named(hit.collider);
                        else if (hit.collider == tile) why = "the support's own tile";
                        else if (!Apart(box, hit.collider.bounds))
                            why = F("a tile that may share an edge (bounds {0})", hit.collider.bounds);
                        else if (hit.normal.y < walkable + WalkableMargin) why = F("too steep (normal {0})", hit.normal);
                        else if (Floating.GetLiquidLevel(hit.point, 1f, LiquidType.All) is var level && level >= hit.point.y)
                            why = F("under water (liquid level {0:0.##} above ground {1:0.##})", level, hit.point.y);
                        else why = Occupant(hit.point, CornerHalf, Physics.DefaultRaycastLayers & ~terrain);
                        if (why == null)
                        {
                            ctx.Log(F("diagonal spot {0} on {1}, bounds {2}", hit.point, Named(hit.collider), hit.collider.bounds));
                            return hit;
                        }
                        ctx.Log(F("diagonal ({0},{1}) {2}: {3}", sx, sz, at, why));
                    }
            ctx.Fail(F("fixture: none of {0} spots lies on a usable terrain tile diagonal to the support's tile",
                4 * DiagonalOffsets.Length));
            return null;
        }

        private static bool Apart(Bounds a, Bounds b) =>
            Mathf.Abs(b.center.x - a.center.x) >= .75f * a.size.x && Mathf.Abs(b.center.z - a.center.z) >= .75f * a.size.z;

        private static Vector3? ClearSpot(TestContext ctx, string what, float startDegrees, float stepDegrees, float half)
        {
            string last = null;
            foreach (float distance in SpotDistances)
                for (int k = 0; k < SpotBearings; k++)
                {
                    float degrees = startDegrees + stepDegrees * k;
                    var centre = Creatures.Beside(ctx, distance, degrees);
                    last = Blocker(centre, half, out float height, out _);
                    if (last == null)
                    {
                        ctx.Log(F("{0} spot: {1:0.#} m at {2:0.#} degrees, terrain up to {3:R}", what, distance, degrees, height));
                        return new Vector3(centre.x, height, centre.z);
                    }
                    ctx.Log(F("{0} spot {1:0.#} m at {2:0.#} degrees is not clear: {3}", what, distance, degrees, last));
                }
            ctx.Fail(F("fixture: no clear terrain for the {0} in {1} spots near home (last: {2})", what,
                SpotDistances.Length * SpotBearings, last));
            return null;
        }

        internal static string Blocker(Vector3 centre, float half, out float height, out float rise)
        {
            height = float.MinValue;
            rise = 0f;
            float lowest = float.MaxValue;
            int n = Mathf.CeilToInt(2f * half / Probe);
            for (int i = 0; i <= n; i++)
                for (int j = 0; j <= n; j++)
                {
                    var from = new Vector3(centre.x - half + 2f * half * i / n, centre.y + Above, centre.z - half + 2f * half * j / n);
                    if (!Physics.Raycast(from, Vector3.down, out var hit, 2f * Above, Physics.DefaultRaycastLayers,
                        QueryTriggerInteraction.Ignore))
                        return F("nothing within {0:0.#} m below {1}", 2f * Above, from);
                    if (!IsTerrain(hit.collider)) return F("{0} at {1}", Named(hit.collider), hit.point);
                    height = Mathf.Max(height, hit.point.y);
                    lowest = Mathf.Min(lowest, hit.point.y);
                }
            rise = height - lowest;
            return null;
        }

        private static string Occupant(Vector3 ground, float half, int layers)
        {
            var space = new Vector3(half, StandingHeight / 2f, half);
            var inside = Physics.OverlapBox(ground + Vector3.up * space.y, space, Quaternion.identity,
                layers, QueryTriggerInteraction.Ignore);
            return inside.Length == 0 ? null : F("{0} within {1:0.#} m above {2}", Named(inside[0]), StandingHeight, ground);
        }

        private static bool IsTerrain(Collider c) => c.GetComponentInParent<Heightmap>() != null;

        private static string Named(Collider c)
        {
            var view = c.GetComponentInParent<ZNetView>();
            return F("{0} (layer {1}, prefab root {2})", c.name, LayerMask.LayerToName(c.gameObject.layer),
                view ? view.name : c.transform.root.name);
        }

        private static IEnumerator Stand(TestContext ctx, Character creature, System.Func<Collider, bool> expected, string what,
            System.Action<bool> stood)
        {
            yield return Waits.FixedSteps(StandSteps);
            var body = creature ? creature.GetComponent<Rigidbody>() : null;
            bool ok = false;
            yield return Waits.Until(ctx, () => creature && body && creature.IsOnGround() &&
                creature.GetLastGroundCollider() is Collider g && g && expected(g) && body.linearVelocity.magnitude < Still,
                5f, what, held => ok = held);
            var ground = creature ? creature.GetLastGroundCollider() : null;
            ctx.Log(F("{0}: last ground {1}", what, ground ? Named(ground) : "none"));
            stood(ok);
        }

        private static bool OnlyKnownHits(TestContext ctx, Character creature, Rigidbody body, Vector3 direction,
            GameObject placed, string placedName)
        {
            foreach (var part in creature.GetComponentsInChildren<Collider>()
                .Where(c => c.enabled && !c.isTrigger && c.attachedRigidbody == body))
                foreach (var h in Ray(part, direction))
                {
                    var c = h.collider;
                    if (c.attachedRigidbody == body || c.GetComponentInParent<Character>() == creature || IsTerrain(c) ||
                        placed && c.transform.IsChildOf(placed.transform)) continue;
                    ctx.Fail(F("fixture: the capture ray from {0} hits {1} at {2:R} m, which is not the creature, the placed {3} " +
                        "or terrain", part.name, Named(c), h.distance, placedName));
                    return false;
                }
            ctx.Assert(true, F("the capture's rays hit only the creature, the placed {0} and terrain", placedName));
            return true;
        }

        private static bool OneCaster(TestContext ctx, Character creature, Rigidbody body)
        {
            var casters = creature.GetComponentsInChildren<Collider>()
                .Where(c => c.enabled && !c.isTrigger && c.attachedRigidbody == body).ToList();
            if (casters.Count == 1)
            {
                ctx.Assert(true, F("exactly 1 collider on the creature's rigidbody casts a capture ray ({0})", casters[0].name));
                return true;
            }
            ctx.Fail(F("fixture: {0} colliders on the creature's rigidbody would cast a capture ray ({1}); the row checks one " +
                "part's ray and needs exactly one", casters.Count, string.Join(", ", casters.Select(c => c.name))));
            return false;
        }

        private static Collider MainPart(Character creature, Rigidbody body) => body == null ? null :
            creature.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger && c.attachedRigidbody == body)
                .OrderByDescending(c => c.bounds.size.sqrMagnitude).FirstOrDefault();

        private static RaycastHit[] Ray(Collider part, Vector3 direction) =>
            Physics.RaycastAll(part.bounds.center, direction, part.bounds.extents.magnitude + Gap,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore).OrderBy(h => h.distance).ToArray();

        private static string Describe(RaycastHit h, Rigidbody own) => F(
            "collider={0} layer={1} distance={2:R} rigidbody={3}{4} piece={5} point={6}", h.collider.name,
            LayerMask.LayerToName(h.collider.gameObject.layer), h.distance, h.rigidbody ? h.rigidbody.name : "none",
            h.rigidbody == own ? " (own body)" : "", h.collider.GetComponentInParent<Piece>() != null, h.point);

        private static IEnumerator Rest(TestContext ctx, Rigidbody body, System.Action<bool> rested, string what = "the dropped item")
        {
            yield return Waits.FixedSteps(10);
            for (int i = 0; i < 50; i++)
            {
                if (!body) break;
                var at = body.position;
                yield return Waits.FixedSteps(10);
                if (body && Vector3.Distance(at, body.position) < .001f)
                {
                    rested(true);
                    yield break;
                }
            }
            ctx.Fail($"fixture: {what} did not come to rest");
            rested(false);
        }

        private static string F(string format, params object[] args) => string.Format(CultureInfo.InvariantCulture, format, args);
    }
}
