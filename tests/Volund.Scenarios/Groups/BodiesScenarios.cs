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
    /// hit, and the capture is refused as a piece.
    /// </summary>
    public sealed class BodiesScenarios : ScenarioGroup
    {
        private const string CapturePast = "volund.bodies.capture-past-body";
        private const string Item = "Stone";
        private const string Floor = "wood_floor";
        private const float Gap = .5f, Tolerance = .1f, Alignment = .5f;
        private const string Rejected = "capture rejected: ";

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
                Character creature = null;
                yield return Creatures.Spawn(ctx, Creatures.Boar, Creatures.Beside(ctx, 8f, 60f), c => creature = c);
                if (creature == null) yield break;
                bool standing = false;
                yield return Waits.Until(ctx, () => creature && creature.IsOnGround(), 5f, "the creature stands on the ground",
                    ok => standing = ok);
                if (!standing) yield break;
                var body = creature.GetComponent<Rigidbody>();
                var part = MainPart(creature, body);
                if (part == null) { ctx.Fail("the creature has no solid collider on its rigidbody"); yield break; }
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
                }

                // Part 2: a built floor in front of the terrain.
                var floorAt = Creatures.Beside(ctx, 8f, 150f) + Vector3.up * .2f;
                var floor = ctx.SpawnPrefab(Floor, floorAt);
                if (floor == null) yield break;
                FixtureScenery.Track(ctx, floor, Floor);
                yield return Waits.FixedSteps(2);
                var top = floor.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger)
                    .Select(c => c.bounds.max.y).DefaultIfEmpty(floorAt.y).Max();
                Character second = null;
                yield return Creatures.Spawn(ctx, Creatures.Boar, new Vector3(floorAt.x, top + .1f, floorAt.z), c => second = c);
                if (second == null) yield break;
                standing = false;
                yield return Waits.Until(ctx, () => second && second.IsOnGround(), 5f, "the second creature stands on the floor",
                    ok => standing = ok);
                if (!standing) yield break;
                var secondBody = second.GetComponent<Rigidbody>();
                var secondPart = MainPart(second, secondBody);
                if (secondPart == null) { ctx.Fail("the second creature has no solid collider on its rigidbody"); yield break; }
                var floorHits = Ray(secondPart, Vector3.down);
                foreach (var h in floorHits) ctx.Log("floor ray hit " + Describe(h, secondBody));
                var first = floorHits.FirstOrDefault(h => h.rigidbody == null);
                ctx.Assert(first.collider != null && first.collider.GetComponentInParent<Piece>() != null,
                    "the first hit without a rigidbody under the second creature is the built floor");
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
