using System.Collections;
using System.Globalization;
using System.Linq;
using Bench.Harness;
using UnityEngine;
using Volund.Game;
using Volund.Scenarios.Framework;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.BodiesScenarios))]

namespace Volund.Scenarios.Groups
{
    /// <summary>
    /// <c>FixedSurface.Capture</c> on a still creature in single player. <c>capture-past-body</c>: a dropped item (a body
    /// with a rigidbody) lying between the creature and the terrain, on the capture's ray within the gap, is looked past
    /// and the capture takes the terrain behind it. A built floor in front of the terrain carries no rigidbody, stays the
    /// hit, and the capture is refused as a piece. Each part runs on a spot with only terrain under it, waits for its
    /// creature to stand on the expected ground, and fails as a fixture fault if the capture's rays meet anything other
    /// than the creature, the fixture it placed, or terrain (a world-generated pickable once sat in the floor).
    /// </summary>
    public sealed class BodiesScenarios : ScenarioGroup
    {
        private const string CapturePast = "volund.bodies.capture-past-body";
        private const string Item = "Stone";
        private const string Floor = "wood_floor";
        private const float Gap = .5f, Tolerance = .1f, Alignment = .5f;
        private const string Rejected = "capture rejected: ";
        // Spot search: half-widths of the square checked for terrain (the floor is 2 m square), the probe spacing, the
        // probes' start height above the ground, and the fixed order of tries (each distance, then each bearing step).
        private const float CreatureHalf = 1f, FloorHalf = 1.25f, Probe = .25f, Above = 5f, SpotStep = 30f;
        private static readonly float[] SpotDistances = { 8f, 11f, 14f };
        private const int SpotBearings = 6;
        // A spawned boar starts this far above its ground, clear of anything on it, and falls into place.
        private const float Drop = .5f;
        // Standing: physics steps before the first look, and the speed under which the creature counts as settled.
        private const int StandSteps = 15;
        private const float Still = .1f;

        public override string Name => "bodies";

        public override void Register(Registrar r)
        {
            r.Scenario(CapturePast, CapturePastBody, 90f);
            r.HostOnly(CapturePast, "spawns and inspects a local creature, a dropped item and a built piece");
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

                // Part 1: a dropped item under the creature, terrain behind it.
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

                // Part 2: a built floor in front of the terrain, on a spot where only terrain lies under its footprint.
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
                // Without the floor the terrain would be a capture: it lies behind the floor on the ray and within the gap,
                // measured as the capture measures it, from the closest point on the part.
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

        // A spot near home where, over a square of half-width `half`, the first hit straight down from Above metres up is
        // terrain at every probe: nothing lies on the ground there and nothing hangs over it. The spot's height is the
        // highest terrain under the square. Spots are tried in a fixed order; with none clear, the row fails.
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

        // The first probe over the square whose first hit down is not terrain, described; null when every one is terrain.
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

        // A collider as a failure names it: its name, layer and prefab root (its network object, else its transform root).
        private static string Named(Collider c)
        {
            var view = c.GetComponentInParent<ZNetView>();
            return F("{0} (layer {1}, prefab root {2})", c.name, LayerMask.LayerToName(c.gameObject.layer),
                view ? view.name : c.transform.root.name);
        }

        // A spawned creature stands once physics has run long enough for a touch to count, its last ground collider is the
        // expected one, and it has settled. A fresh character reads as on the ground: IsOnGround is m_lastGroundTouch < .2 s,
        // which starts at 0 and grows only in FixedUpdate (Character.cs:412, 1436, 2860-2866). So the steps come first.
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

        // Every hit on the capture's rays (one per solid part on the creature's rigidbody, cast as FixedSurface.Capture casts
        // them) is the creature, the fixture this part placed, or terrain. Anything else fails the row, named: the world put
        // it there, and the capture's result would no longer say anything about the case the row sets up.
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

        // The row compares the capture with one part's ray, so it holds only while one collider casts: the capture casts from
        // every enabled, non-trigger collider on the creature's rigidbody and keeps the smallest gap across them.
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

        // The creature's largest solid collider on its own rigidbody: the part whose ray decides the capture here.
        private static Collider MainPart(Character creature, Rigidbody body) => body == null ? null :
            creature.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger && c.attachedRigidbody == body)
                .OrderByDescending(c => c.bounds.size.sqrMagnitude).FirstOrDefault();

        // The capture's own ray for one part: from its bounds centre, extents plus the gap long, every layer, no triggers.
        private static RaycastHit[] Ray(Collider part, Vector3 direction) =>
            Physics.RaycastAll(part.bounds.center, direction, part.bounds.extents.magnitude + Gap,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore).OrderBy(h => h.distance).ToArray();

        private static string Describe(RaycastHit h, Rigidbody own) => F(
            "collider={0} layer={1} distance={2:R} rigidbody={3}{4} piece={5} point={6}", h.collider.name,
            LayerMask.LayerToName(h.collider.gameObject.layer), h.distance, h.rigidbody ? h.rigidbody.name : "none",
            h.rigidbody == own ? " (own body)" : "", h.collider.GetComponentInParent<Piece>() != null, h.point);

        // The item is at rest once it moved less than a millimetre over ten physics steps.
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
