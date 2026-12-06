using System.Collections;
using System.Globalization;
using System.Linq;
using Bench.Harness;
using UnityEngine;
using Volund.Bodies;
using Volund.Game;
using Volund.Scenarios.Framework;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.BodiesScenarios))]

namespace Volund.Scenarios.Groups
{
    public sealed class BodiesScenarios : ScenarioGroup
    {
        private const string CapturePast = "volund.bodies.capture-past-body";
        private const string WiderClearance = "volund.bodies.wider-clearance";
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
        private const float NearestFloor = .6f, FarthestFloor = 1.6f;

        public override string Name => "bodies";

        public override void Register(Registrar r)
        {
            r.Scenario(CapturePast, CapturePastBody, 90f);
            r.HostOnly(CapturePast, "spawns and inspects a local creature, a dropped item and a built piece");
            r.Scenario(WiderClearance, WiderClearanceBody, 90f);
            r.HostOnly(WiderClearance, "drops an item and builds a floor beside it");
            r.FixturePrefab(Creatures.Boar);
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

        private static IEnumerator WiderClearanceBody(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var spot = ClearSpot(ctx, "clearance", 210f, SpotStep, ClearanceHalf);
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

                var floorAt = new Vector3(itemBody.position.x + FloorOffset, spot.Value.y + .2f, itemBody.position.z);
                var floor = ctx.SpawnPrefab(Floor, floorAt);
                if (floor == null) yield break;
                FixtureScenery.Track(ctx, floor, Floor);
                yield return Waits.FixedSteps(2);
                var floorParts = floor.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger).ToList();
                if (floorParts.Count == 0) { ctx.Fail($"fixture: the {Floor} has no solid collider"); yield break; }

                if (!LooseBodies.TryInspect(drop, out var control) || control.Path == null)
                {
                    ctx.Fail("fixture: the dropped item gives no path to inspect");
                    yield break;
                }
                var center = Unity(control.Center);
                float gap = floorParts.Min(c => Vector3.Distance(c.ClosestPoint(center), center));
                ctx.Log(F("item centre {0}; floor at {1}, nearest floor collider {2:R} m from the item centre", center, floorAt, gap));
                if (gap < NearestFloor || gap > FarthestFloor)
                {
                    ctx.Fail(F("fixture: the floor lies {0:R} m from the item, outside {1:0.##}-{2:0.##} m", gap, NearestFloor, FarthestFloor));
                    yield break;
                }
                float wide = gap + Beyond - ItemFootprint;
                ctx.AssertEqual(control.Path.Clearance(control.Center, control.Center, ItemFootprint, wide, default), BodyObstacle.Structure,
                    "fixture: one wide clearance on a fresh frame sees the floor");

                if (!LooseBodies.TryInspect(drop, out var frame) || frame.Path == null)
                {
                    ctx.Fail("fixture: the dropped item gives no second path to inspect");
                    yield break;
                }
                var at = frame.Center;
                ctx.AssertEqual(frame.Path.Clearance(at, at, ItemFootprint, NarrowClearance, default), BodyObstacle.None,
                    "fixture: the narrow clearance reaches nothing");
                ctx.AssertEqual(frame.Path.Clearance(at, at, ItemFootprint, wide, default), BodyObstacle.Structure,
                    "a wider clearance after a narrow one on the same frame sees the floor");
                ctx.AssertEqual(string.Join(" | ", problems.Lines), "", "Volund warnings and errors");
            }
        }

        private static Vector3 Unity(System.Numerics.Vector3 v) => new Vector3(v.X, v.Y, v.Z);

        private static Vector3? ClearSpot(TestContext ctx, string what, float startDegrees, float stepDegrees, float half)
        {
            string last = null;
            foreach (float distance in SpotDistances)
                for (int k = 0; k < SpotBearings; k++)
                {
                    float degrees = startDegrees + stepDegrees * k;
                    var centre = Creatures.Beside(ctx, distance, degrees);
                    last = Blocker(centre, half, out float height);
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

        private static string Blocker(Vector3 centre, float half, out float height)
        {
            height = float.MinValue;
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
                }
            return null;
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

        private static IEnumerator Rest(TestContext ctx, Rigidbody body, System.Action<bool> rested)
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
            ctx.Fail("fixture: the dropped item did not come to rest");
            rested(false);
        }

        private static string F(string format, params object[] args) => string.Format(CultureInfo.InvariantCulture, format, args);
    }
}
