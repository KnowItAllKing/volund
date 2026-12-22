# Volund.Testing

`Volund.Testing` is an off-game test harness for Volund's motion (`PlayerMotion`) and health services, designed for unit-testing consumer mods without launching Valheim.

Your controller runs against a scripted player body inside a fixed-step simulation loop. Under the hood, Volund's actual production control code (`src/Volund/Control`) is compiled directly into this library—not copied—so claims, ranking, gates, payment ordering, end notifications, the callback guard, and post-callback decisions behave exactly as they do in game.

Pass your compiled `Volund.Contracts.Step` delegate to `MotionKit.Start`; the live game accepts the exact same method through `PlayerMotion.Start`. For a complete example covering payments, refusal reasons, and shallow-water contact, see the Glider example in the [source repository](https://github.com/KnowItAllKing/volund) (`docs/volund-guide.md`).

## What it simulates

- **A scripted player body:** Position (at the feet), velocity, facing direction, movement input, crouch state, run speed, ownership, destruction, and blocked states (with a reason, either active now or about to begin).
- **A fixed-step loop:** `MotionKit.Step` (default `0.02` s) runs in the same order as the live motion driver:
  1. The `UpdateMotion` check and claim gates.
  2. The walking or swimming branch with the current frame.
  3. The lease holder's step and returned command.
  4. A deterministic physics step.
  5. The per-frame watchdog.
- **Faithful frames:** `KitFrame` mirrors `MotionFrame` field for field—including the previous command, freshness flags, contacts following a `Drive`, the game's `0.2` s ground grace rule and ground contact age, and per-source wind contributions.
- **Contract-accurate commands:**
  - `Walk` runs the stand-in walking or swimming branch and applies drift only while walking.
  - `Drive` sets velocity with either engine or controller gravity.
  - `Finish` ends the lease as `Released` and lets the game's branch run.
- **Simple world geometry:** Constant gravity, a flat ground plane, optional flat planes as walls, and a configurable water level with swim depth.
- **Injectable edge cases:** Wind sources and per-player wind factors, claim gates, competing consumers, blocked states (immediate or upcoming), ownership loss, player destruction, provider shutdown, and failing or throwing payment callbacks.

## What it does not simulate

`Volund.Testing` does **not** reproduce Valheim's physics engine or real movement feel:

- Wall collisions use the body’s radius and push it out of a plane when it penetrates. The simulation has no steps, friction, moving platforms, capsule shapes, or PhysX contact timing.
- Vanilla walking and swimming are rough stand-ins (instant ground speed, simple air steering, and a spring force back to the water surface).
- There is no landing damage, stamina, animation, networking, visual presentation, or Harmony patching. Hook ordering, ownership caching during Valheim's update loop, and anything involving live game internals are out of scope.

Use `Volund.Testing` to prove your mod's gameplay rules and contract usage. Keep in-game tests for verifying real physics and integration with Valheim. A scenario ID in the checker report names a manual in-game check; read its assumption to see what to verify. The kit does not include a scenario runner.

## Testing health rules

Use `HealthKit` to unit-test damage interception and healing rules:

1. Create a `HealthKit(100)` and register your rule with `Intercept`.
2. Call `Hit("Fall", 10, retained: 0.5f)` to run routed and fall rules, apply the supplied shield or scaling fraction, and then execute `Final`. (A direct hit skips `BeforeResistance`.)
3. Pass the same object as `identity` twice to apply one hit object twice. The second call is a new hit with a new ID once the first has ended, and does nothing from inside the first.
4. Trigger a new vanilla hit inside a rule to test modifying HP without re-invoking rules.
5. Set `Owned` or `Exists` to `false` inside a quote or payment callback to exercise ownership checks and settlement behavior.
6. Call `SplitHit("EnemyHit", new DamageSplit(fire, spirit, poison, poisonRemaining))` to run a `BeforeStatusDamage` rule on a hit's fire, spirit and poison, already after resistance, armour and the damage-taken rate. It returns the parts the game would hand to its effects. Pass the same `identity` as the next `Hit` call to give both the same hit ID; each keeps its own payment. The kit models no effect and no tick.

Like `MotionKit`, `HealthKit` compiles Volund's production delivery, ordering, payment, settlement, and heal-admission logic. The live hook resets the heal context in the game adapter. Its target flags and HP stand in for the live character and game view, while your test supplies the residual fraction, heal scaling, and any shield diversion. For example, calling `TryHeal(2, source, scaling: HealScaling.Exact, scale: 3, tryPay: pay)` exercises capped HP payment.

Use `HitWithCredit` and `RecordContribution` to exercise exact owner rows and zero-damage displacement. `ApplyEffect(hash, player, accepted)` takes the fixture's observation of an explicit hit. `ObserveEffect` runs the same decision as the game adapter for a fresh instance, explicit add or reset, environmental refresh, fire, spirit or poison. Supply the effect's observed presence, incoming dose and post-application poison remainder. The kit does not run Valheim's effect assets.

`Floor` evaluates stable predicates for the simulated body. Use `NetKit` to request a hit across a handoff, deliver the frozen report over the real channel protocol, and inspect the server's summary and corpse reads. `CopyKillTo` models the game's decision to create a corpse. Read the raw living summary from `record.DataSeenBy(machine, "volund.health.summary.v1")`. Wait for the prospective owner's `PositionSeenBy` before it initiates a handoff. Holding the server-to-owner link after the first summary lets a test distinguish a pending, in-flight or received repeat. The kit shares the production encoders, expiry and callback rules. Its HP, attacker-name flags, local and remote kill registrations and ownership are models. Only the in-game gate can establish native parity, Harmony stack correctness, corpse creation, headless startup or measured network cost.
