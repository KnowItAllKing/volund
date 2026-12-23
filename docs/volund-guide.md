# Writing a Mod with Volund

Use Volund whenever your Valheim mod needs to change how the local player moves or contribute wind while another mod is driving movement. Volund owns the Harmony hooks, checks player ownership, and arbitrates competing requests. You write the movement logic and decide when players can use it.

Since 0.7.0 Volund also carries the mechanics that span machines: messages between peers and admin checks, requests to the machine that owns a body, world time and sleep limits, character and world records kept by the server, kill credit, and timed holds on bodies another machine simulates. The [network sections](#sending-messages-between-peers) below cover them.

Your mod remains responsible for its own controls, resource costs, gameplay rules, message contents, damage policy, and compatibility with any mods that patch Valheim's movement methods directly.

## Depending on Volund

This repository targets **Valheim 1.0.32**, **Unity 6**, **BepInEx 5**, and **.NET Standard 2.1**. To try the examples locally, configure your external reference assemblies by following [the build instructions](../README.md#build-from-source), then build the Glider example with:

```sh
dotnet build examples/Glider
```

Build-time game references stay local to your machine. The example project below inherits the reference path and C# language version from the repository's `Directory.Build.props`.

### Referencing and installing

- **In-repo projects:** Reference the Volund project with copy-local disabled (`Private="false"`).
- **External mod repositories:** Reference the matching `Volund.dll` and `Volund.Contracts.dll` with copy-local disabled, and add the `[BepInDependency]` attribute shown in [Step 3](#3-bind-a-key-and-manage-the-lease), with the minimum version your mod needs (see [the next section](#declaring-the-minimum-volund-version)).
- **Testing locally in a profile:** Build the solution, then copy `Volund.dll` and `Volund.Contracts.dll` (from the provider output) alongside `GliderExample.dll` and `Glider.Rule.dll` (from the example output) into your profile's `BepInEx/plugins` folder. The Glider example also requires Jötunn for server-synced settings. Install compatible versions on the server and all participating clients, then bind a free key in the plugin's `Input` config section.
- **Distributing your mod:** Declare the Volund package as a dependency and ship only your own plugin and rule assemblies. Volund's plugin ID is `knowitallking.volund` (`Volund.Api.PluginGuid`), which the `[BepInDependency]` attribute embeds as a constant. The packaging script validates the compiled provider and writes the plugin archive to `dist/`.
- **A mod that adds items:** Require your mod on every client as well as on the server. When the game loads a bag or a chest, it drops each item whose prefab it does not know, and the next save of that bag or chest no longer holds it, so a player without the mod loses such items. Volund does not check this for you.

### Declaring the minimum Volund version

BepInEx loads your mod beside any installed Volund unless you name a minimum version. Volund's contract assembly keeps one assembly version within a contract major, so the runtime does not refuse an older Volund either. A mod that uses a member added in 0.7.0 and declares only the plugin ID loads on a 0.6.0 install and then fails at the first call with `MissingMethodException` or `TypeLoadException`. Declare the version you built against:

```csharp
[BepInDependency(Volund.Api.PluginGuid, "0.7.0")]
[BepInPlugin("example.my-mod", "My Mod", "1.0.0")]
public class MyMod : BaseUnityPlugin { }
```

BepInEx then refuses to load the mod beside an older Volund and says why in its log. In a Thunderstore manifest, depend on the same version or later.

### Upgrading from 0.6.0

Nothing needs recompiling: every 0.6.0 signature, constant and enum value is unchanged, so a mod built against 0.6.0 runs on 0.7.0 as it is. Install 0.7.0 on the server and on every client. What changed for a 0.6.0 consumer:
- `Api.StatusChanged` delivers probe results and faults on the next Volund `Update`, not inside the step that found them. `Api.GetStatus` changes at once, as before.
- Each fault is written to the BepInEx log once, naming the failed entry when there is one. The `Volund services:` line after installation lists every service.
- A few 0.6.0 services now list game members their code already used: `test-input` the view's validity and ownership, `traversal-input` the blocking, ground and jump members, `bodies` the last ground body, and `diagnostics`, optionally, the server peer for its role probe. After a game update that breaks one of these, the service reports itself disabled or degraded at start-up instead of faulting at first use.
- `health` is unchanged: `Health.Floor` is new, and the two members only floors need are optional for health, so without them health is degraded and floors are refused while interception, healing and hits work.
- A dedicated server or host ignores admin lists sent by peers (`admin-list-guard`). Clients still accept the server's own list.

### Making Volund an optional dependency

If your mod supports running without Volund, declare a BepInEx soft dependency, inspect `Chainloader.PluginInfos` for Volund and a supported version, and load a separate adapter class that references Volund's types. Keep Volund types out of eagerly loaded fields and method signatures so your fallback path can load cleanly on its own.

### Contract versioning

The portable contract major version is `1` (`Volund.Contracts.ContractVersion.Major`). Within a major version, changes are additive only—existing signatures, units, enum names, and numeric values stay stable. Volund ships XML documentation for both assemblies.

## How a motion lease works

Here is the end-to-end lifecycle of a motion lease:

1. **Request a lease on the game thread.** Call `PlayerMotion.Start` for the local, owned player, passing a `Source` built from your plugin GUID and a stable local name. Competing claims are ranked by priority (higher wins), then ordinally smaller GUID, and finally ordinally smaller name. Reusing the same GUID and name identifies the same claimant even at a different priority. *(Note: a dedicated server has no local player.)*
2. **Pass admission checks before paying.** Built-in restrictions, external claim gates, and any current lease holder can reject admission before your payment callback runs. A gate returns `null` to allow or a string reason to veto; any single veto blocks the claim, and the highest-ranked refusing gate supplies the reason. Death and other unsafe player states also block control.
3. **Pay atomically if starting has a cost.** Pass a synchronous `tryPay` callback that checks and debits your balance in one step. Returning `false` rejects the claim and leaves the previous holder running. If payment succeeds, the new holder takes over before the previous holder receives `MotionEnd.Preempted`. Volund calls `tryPay` once, at admission, and has no per-tick charge. For an ongoing cost, charge from your own update while `lease.IsActive` is true, scale the charge by the frame time, and decide in your end callback what happens to the last partial interval.
   - Save `result.Lease` **only** when `result.State == StartState.Started`.
   - `StartState.EndedImmediately` means admission succeeded, but the end notification already fired before `Start` returned.
   - `StartState.Refused` includes a `Reason` and any gate or state `Detail`.
4. **Return a command each physics step.** Every tick provides a short-lived `Volund.Contracts.Frame` in world coordinates. Return:
   - `Command.Walk(...)` to add drift (in m/s) to vanilla walking. *(In the swimming branch, `Walk` lets vanilla swim without adding drift, and Volund applies no wind.)*
   - `Command.Drive(...)` to supply your own velocity (in m/s), replacing the entire movement branch—including animation updates and buoyancy. The movement of an attack, dodge or emote animation during a drive is thrown away, not applied at release. You choose whether the engine or your controller applies gravity and how fall damage is tracked.
   - `Command.Finish()` to release the player voluntarily.
5. **Handle wind contributions.** Wind sources return acceleration in m/s², which Volund sums in rank order. During `Walk`, Volund automatically applies the horizontal walking wind response using each source's ground, air, and crouch settings. During `Drive`, your controller decides whether and how to integrate `frame.Wind` using `frame.Dt`. Per-player wind factors on a source multiply into both the walking response and the frame; dispose a factor handle when its effect expires.
6. **Release cleanly.** Dispose your lease on key-up or plugin unload. A gate, preemption, death, ownership loss, player destruction, or runtime fault can also end a lease early. Your end callback runs exactly once—clear your state there. Note that a paid lease may be short-lived, and Volund does not automatically refund payments.

### Callback discipline

Step callbacks, payment checks, gates, wind samples, end notifications, and status handlers all execute inside Volund callbacks. Keep them fast and side-effect-light:

- Nested claims fail, registration changes may be deferred, and measurements or recursive wind sampling cannot produce a second live frame.
- Schedule any new claim after returning to the normal game loop.
- Never transfer ownership, destroy the player, or unload Volund synchronously from inside a callback.

Volund verifies authority before writing back to the player, though an enclosing game update can still move the player during that tick. Remember that Volund only arbitrates between cooperating controllers.

## Walkthrough: Building the Glider example

### 1. Create the plugin project

Below is the complete [Glider.csproj](../examples/Glider/Glider.csproj). `UnityEngine.InputLegacyModule.dll` provides the held-key check, and standard public game references are all you need.

```xml
<Project>
  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
  <PropertyGroup>
    <TargetFramework>netstandard2.1</TargetFramework>
    <AssemblyName>GliderExample</AssemblyName>
    <RootNamespace>GliderExample</RootNamespace>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <MSBuildWarningsAsMessages>MSB3277;MSB3243</MSBuildWarningsAsMessages>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="$(LibDir)bepinex/BepInEx.dll" Private="false" />
    <Reference Include="$(LibDir)jotunn/Jotunn.dll" Private="false" />
    <Reference Include="$(LibDir)game/UnityEngine.InputLegacyModule.dll" Private="false" />
    <Reference Include="$(LibDir)game/assembly_valheim.dll" Private="false" />
    <Reference Include="$(LibDir)game/UnityEngine.dll" Private="false" />
    <Reference Include="$(LibDir)game/UnityEngine.CoreModule.dll" Private="false" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="../Glider.Rule/Glider.Rule.csproj" />
    <ProjectReference Include="../../src/Volund.Contracts/Volund.Contracts.csproj" Private="false" />
    <ProjectReference Include="../../src/Volund/Volund.csproj" Private="false" />
  </ItemGroup>
  <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
  <PropertyGroup Condition="!Exists('$(LibDir)jotunn/Jotunn.dll')">
    <BuildDependsOn>SkipGliderWithoutJotunn</BuildDependsOn>
  </PropertyGroup>
  <Target Name="SkipGliderWithoutJotunn">
    <Message Importance="high" Text="Skipping the Glider plugin example because $(LibDir)jotunn/Jotunn.dll is missing." />
  </Target>
</Project>
```

### 2. Price each deployment and compute velocity

Below is the complete [Glide.cs](../examples/Glider.Rule/Glide.cs). Each deployment consumes one charge. On each physics tick, the step projects movement input onto the horizontal plane, steers at the player's run speed, applies one gravity step to vertical velocity, and caps the descent rate.

Passing `BodyMode.ControllerGravity` prevents the engine from applying gravity a second time. This glider intentionally ignores wind during `Drive` and leaves fall damage to vanilla (`FallMode.Vanilla`), meaning a slow touchdown after a very long fall can still cause damage.

Because `Glider.Rule` references only `Volund.Contracts`, both the BepInEx plugin and its off-game unit tests can reference the exact same `Glider.Rule.dll`.

```csharp
using System;
using System.Numerics;
using Volund.Contracts;

namespace GliderExample;

public sealed class Glide
{
    public int Charges { get; private set; }
    public float MaxDescent { get; set; }
    public void Refill(int charges) => Charges = charges;

    public bool TryPay()
    {
        if (Charges <= 0) return false;
        Charges--;
        return true;
    }

    public Command Step(in Frame frame)
    {
        if (frame.OnGround || frame.InWater || frame.InSwimDepth || frame.Swimming)
            return Command.Finish();

        var up = Vector3.UnitY;
        var input = frame.Input - up * Vector3.Dot(frame.Input, up);
        float vertical = Vector3.Dot(frame.Velocity + frame.Gravity * frame.Dt, up);
        var velocity = input * frame.RunSpeed + up * Math.Max(-MaxDescent, vertical);
        return Command.Drive(velocity, BodyMode.ControllerGravity, Command.GameFriction,
            FallMode.Vanilla, MotionPose.Airborne);
    }
}
```

### 3. Bind a key and manage the lease

Below is the complete [GliderPlugin.cs](../examples/Glider/GliderPlugin.cs). `Update` tries to open a lease once per key press while airborne—releasing and pressing the key again spends another charge, while continuing to hold the key through a veto or preemption will not immediately reclaim control. Touching the ground refills the player's charges. Volund handles death, claim gates, and higher-ranked controllers automatically; the plugin also checks for shallow water, where the player can still be in the walking branch.

```csharp
using BepInEx;
using BepInEx.Configuration;
using Jotunn.Extensions;
using UnityEngine;
using Volund;

namespace GliderExample;

[BepInPlugin(Guid, "Glider example", "0.1.0")]
// Glider uses only members that 0.6.0 already had, so it names no minimum version. A mod using anything added
// later writes [BepInDependency(Api.PluginGuid, "0.7.0")] instead.
[BepInDependency(Api.PluginGuid)]
[BepInDependency(Jotunn.Main.ModGuid)]
public sealed class GliderPlugin : BaseUnityPlugin
{
    private const string Guid = "example.glider";
    private readonly Source source = new Source(Guid, "canopy");
    private readonly Glide glide = new Glide();
    private ConfigEntry<KeyCode> key;
    private ConfigEntry<float> maxDescent;
    private ConfigEntry<int> capacity;
    private MotionLease lease;
    private Player pilot;
    private bool attempted;

    private void Awake()
    {
        key = Config.Bind("Input", "Glide", KeyCode.None, "Hold to glide. Choose a free key.");
        maxDescent = Config.BindConfig("Glider", "MaxDescent", 3f, "Maximum descent in m/s.", true,
            acceptableValues: new AcceptableValueRange<float>(0.1f, 100f));
        capacity = Config.BindConfig("Glider", "Charges", 2, "Deployments between landings.", true,
            acceptableValues: new AcceptableValueRange<int>(1, 100));
    }

    private void Update()
    {
        Player player = Player.m_localPlayer;
        if (pilot != player)
        {
            lease?.Dispose();
            pilot = player;
            attempted = false;
            glide.Refill(capacity.Value);
        }
        if (!player || player.IsDead()) return;
        bool held = key.Value != KeyCode.None && Input.GetKey(key.Value);
        if (!held)
        {
            attempted = false;
            lease?.Dispose();
        }
        if (player.IsOnGround())
        {
            glide.Refill(capacity.Value);
            lease?.Dispose();
            return;
        }
        if (player.InWater() || player.IsSwimming())
        {
            lease?.Dispose();
            return;
        }
        if (!held || attempted) return;
        attempted = true;
        glide.MaxDescent = maxDescent.Value;
        var result = PlayerMotion.Start(player, source, glide.Step, Ended, glide.TryPay);
        if (result.State == Volund.Contracts.StartState.Started)
            lease = result.Lease;
    }

    private void Ended(MotionEnd reason) => lease = null;
    private void OnDestroy() => lease?.Dispose();
}
```

## Testing your controller without Valheim

Run the Glider unit tests using the .NET 10 SDK:

```sh
dotnet test tests/Glider.Tests
```

Use [Glider.Tests.csproj](../tests/Glider.Tests/Glider.Tests.csproj) as a template for your own test project. Reference `Volund.Testing` and your rule assembly (`Glider.Rule`), then pass `Glide.Step` directly to `MotionKit.Start`—its `Frame` uses `System.Numerics.Vector3` in both the game and the test kit.

To drive a test:
1. Create a `MotionKit` with an airborne `KitBody`, set its velocity and input, and pass `Glide.Step` and `Glide.TryPay` to `kit.Start`.
2. Advance one fixed physics tick with `kit.Step()` before inspecting the updated velocity, or use `kit.RunUntil(...)` with a timeout in simulated seconds.
3. Inject competing holders, claim gates, exhausted charges, water levels, or blocked states (such as death) to verify every edge case.

Below is the complete test fixture from [GlideTests.cs](../tests/Glider.Tests/GlideTests.cs):

```csharp
using System.Numerics;
using GliderExample;
using Volund;
using Volund.Testing;
using C = Volund.Contracts;

namespace GliderTests;

public class GlideTests
{
    private readonly MotionKit kit = new(player: new KitBody { Position = new(0, 10, 0) });
    private readonly Glide glide = new() { MaxDescent = 3 };
    private readonly Source canopy = new("example.glider", "canopy");
    private readonly Source rescue = new("example.rescue", "line", 1);
    private readonly List<MotionEnd> ends = new();

    private C.StartResult<KitLease> Deploy() => kit.Start(canopy, glide.Step, ends.Add, glide.TryPay);

    [Fact]
    public void SteersAndCapsDescentUntilLanding()
    {
        kit.Player.Velocity = new(0, -20, 0);
        kit.Player.Input = Vector3.UnitX;
        glide.Refill(1);
        var result = Deploy();
        Assert.Equal(C.StartState.Started, result.State);
        var lease = result.Lease;
        kit.Step();
        Assert.Equal(new Vector3(kit.Player.RunSpeed, -3, 0), kit.Player.Velocity);
        Assert.True(kit.RunUntil(() => !lease.IsActive, 5));
        Assert.Equal(MotionEnd.Released, Assert.Single(ends));
    }

    [Fact]
    public void EmptyCanopyCannotDisplaceLowerRankedHolder()
    {
        glide.Refill(1);
        var result = Deploy();
        Assert.Equal(C.StartState.Started, result.State);
        var lease = result.Lease;
        lease.Dispose();
        var previous = kit.Start(new("lower", "line", -1), glide.Step, null).Lease;
        Assert.Equal(C.Refusal.PaymentRefused, Deploy().Reason);
        Assert.True(previous.IsActive);
        Assert.Equal(0, glide.Charges);
        Assert.Single(ends);
    }

    [Fact]
    public void HigherRankTakesOverAndRefusesAnotherPaidAttempt()
    {
        glide.Refill(2);
        Assert.Equal(C.StartState.Started, Deploy().State);
        Assert.Equal(C.StartState.Started, kit.Start(rescue, glide.Step, null).State);
        Assert.Equal(C.Refusal.Outranked, Deploy().Reason);
        Assert.Equal(1, glide.Charges);
        Assert.Equal(MotionEnd.Preempted, Assert.Single(ends));
    }

    [Fact]
    public void GateEndsFlightAndVetoesPayment()
    {
        glide.Refill(2);
        var result = Deploy();
        Assert.Equal(C.StartState.Started, result.State);
        var lease = result.Lease;
        using var gate = kit.AddGate(rescue, _ => "tethered", canopy);
        kit.Step();
        Assert.Equal(MotionEnd.Blocked, Assert.Single(ends));
        Assert.Equal("tethered", lease.EndDetail);
        Assert.Equal(C.Refusal.ClaimGate, Deploy().Reason);
        Assert.Equal(1, glide.Charges);
    }

    [Theory]
    [InlineData(true, MotionEnd.Blocked)]
    [InlineData(false, MotionEnd.Released)]
    public void DeathOrWaterEndsFlight(bool dead, MotionEnd expected)
    {
        glide.Refill(1);
        Assert.Equal(C.StartState.Started, Deploy().State);
        if (dead) kit.Block("dead");
        else kit.World.WaterLevel = 15;
        kit.Step();
        Assert.Equal(expected, Assert.Single(ends));
    }

    [Fact]
    public void PaidLeaseCanEndDuringAdmission()
    {
        var result = kit.Start(canopy, glide.Step, ends.Add, () => { kit.Shutdown(); return true; });
        Assert.Equal(C.StartState.EndedImmediately, result.State);
        Assert.False(result.Lease.IsActive);
        Assert.Single(ends);
        Assert.Equal(C.Refusal.Shutdown, Deploy().Reason);
    }

    [Fact]
    public void RefusesNonOwnerBeforePayment()
    {
        kit.Player.Owned = false;
        glide.Refill(1);
        Assert.Equal(C.Refusal.NotOwner, Deploy().Reason);
        Assert.Equal(1, glide.Charges);
    }

    [Fact]
    public void WadingEndsFlightAboveSwimDepth()
    {
        glide.Refill(1);
        Assert.Equal(C.StartState.Started, Deploy().State);
        kit.World.WaterLevel = kit.Player.Position.Y + 0.1f;
        kit.Step();
        Assert.Equal(MotionEnd.Released, Assert.Single(ends));
    }
}
```

### Live game vs. off-game test kit

`Volund.Testing` executes Volund's actual arbitration and callback-guard logic while approximating gravity, walls, water, and a flat floor. Real key input, shallow-water contact, Valheim's death detection, Harmony ordering, multiplayer ownership, landing damage, and steering feel still require in-game testing. See the [Volund.Testing README](../src/Volund.Testing/README.md) for full simulation boundaries.

| Situation | Live game | Off-game test kit |
|---|---|---|
| **Water contact** | Portable leases sample the optional water query. `InWater` reads `false` while standing on a ship. The game distinguishes water from tar and caches depth. | `WaterLevel` defines a flat water plane. Set `WaterContactAvailable` to `false` to simulate an unavailable query. Ships, tar, and depth caching are not modeled. |
| **Unusable motion** | An uninstalled or faulted service returns `ServiceUnusable`. Failed preparation faults the service before payment runs. | The service starts available. `FailMotionPreparation` simulates a required binding failure and leaves the kit faulted. |
| **Body authority** | A missing, kinematic, or replaced `Rigidbody` blocks control. | The scripted body models blocked states, ownership loss, and destruction, but does not simulate `Rigidbody` replacement. |

*(Note on re-entrancy: claiming inside a callback reports `InCallback` while the service is open, `Busy` means another admission is already in progress, and `Shutdown` takes precedence when the provider is closing.)*

## Additional services and advanced motion features

### Holding a body for a physics step

On a Unity motion lease, returning `MotionCommand.Hold()` zeroes velocity and suspends gravity for a single physics solve:

- **Snapshot and fall tracking:** The first `Hold` saves the body's world velocity and position; consecutive `Hold` commands preserve that snapshot. Volund keeps Valheim's native fall peak intact and credits any descent previously tracked by a `Drive` on that first `Hold`.
- **Landing interaction:** If the game records ground contact after a drop of more than `0.8` m, the hold strips the saved velocity component directed into that contact before Valheim's landing callbacks run. For foot-level contact under an overhang, Valheim flips a negative normal Y component before storing it, and `Hold` uses that stored normal. Velocity parallel to or away from the surface survives handback, and brushing a wall without native ground contact leaves the snapshot untouched.
- **Availability:** If the self-check reports `character.update-ground-contact`, `character.has-ground-contact`, or `character.ground-contact-normal` missing, the `Motion` service stays usable, `PlayerMotion.HoldAvailable` becomes `false`, and any step returning `Hold` finishes its lease.
- **Displacement and handback:** On the next tick, `MotionFrame.Velocity` reports the saved velocity. If a physics solve pushes the body faster than `0.10` m/s or more than `1` cm from the first hold (for example, on a moving ship deck or cart), Volund sets `HoldDisplaced` and adds that external velocity once. Repeating `Hold` on a displaced frame ends the lease. During a wall-entry hold, a plain jump does nothing, while the holder can immediately switch to driving normal motion. Handing back an owned player restores the held velocity before the next owner or native movement takes over; losing ownership leaves the new owner's body untouched.
- **Reading velocities:** `PlayerMotion.TryGroundVelocity` reads the latest solved ground collider before the next physics tick and returns its world velocity at the feet (excluding Valheim's `0.2`-second ground grace). Outside a step callback, `MotionLease.TryMeasure` reads the physical velocity (typically zero during a hold), whereas the in-tick frame reports the velocity available for handback. A controller deciding between flight, coasting, and native movement based on that velocity should wait for its next step.

### Player body contacts

On a client, subscribe to body contacts with `PlayerContacts.Watch(source, entered)` and dispose the handle when you are done listening.

- The local player's Unity collision receiver reports new contacts with another character's rigidbody along with `Collision.relativeVelocity.magnitude` in meters per second. Compound colliders can produce multiple entries for the same character.
- The receiver verifies local ownership before delivery and again after every guarded callback. Queue any work that submits a hit so it runs after the callback returns.
- Check the `player-contacts` self-check entry for service availability. At startup, Volund also checks whether Unity delivers contacts between the `character` and `character_net` layers. For layer pairs Unity ignores, an active watcher samples the upright player capsule each physics step and reports overlap entry once per character until separation, using the relative difference between simulated or replicated velocities. The query reuses and automatically grows its buffer as needed.
- In unit tests, `ContactKit` supports both native entries (`ContactKit.Enter`) and overlap samples (`ContactKit.OverlapStep`).

### Player speed factors

Call `PlayerSpeed.Hold(player, source, factor)` to multiply the local player's native jog and sprint speeds while the returned `SpeedHandle` is active:

- Update `Factor` anytime. Non-finite or negative values are refused at hold time and ignored when assigned later.
- Multiple active handles multiply together, with the final product clamped to `[0, 4]`.
- Always dispose your handle when your effect ends. Volund also terminates it (populating `EndReason`) if the local player changes or disappears, if the `player-speed` service faults, or during shutdown—restoring native speed.
- While any motion lease controls the player (`PlayerMotion.Controls`), all speed factors are suspended and the effective factor reads `1`—even if the lease holder returns `MotionCommand.Walk`. Handles stay active and resume automatically once the lease ends.
- Read the active multiplier with `PlayerSpeed.Factor(player)`. `Volund.Testing`'s `PlayerHoldsKit` implements the same composition off-game.

### Player knockback factors

Call `PlayerKnockback.Hold(player, source, factor)` to scale the pushback the local player receives while the returned `KnockbackHandle` is active:

- The factor multiplies the force of every pushback that reaches `Character.ApplyPushback(Vector3, float)` for the local player: a hit, an area effect's push and the player's own weapon recoil. The game then applies its own equipment and mass scaling, and keeps the larger of the current push and the new one. A blocked hit is scaled after the block has lowered its force.
- A factor of 0 cancels the push. Factors are refused, multiplied and clamped as for speed: non-finite or negative values are refused, several handles multiply, and the product is clamped to `[0, 4]`.
- Unlike speed factors, knockback factors are not suspended while a motion lease controls the player.
- Volund ends the handle (populating `EndReason`) if the local player changes or disappears, if the `player-knockback` service faults, or during shutdown. Dispose it when your effect ends.
- Read the active multiplier with `PlayerKnockback.Factor(player)`. Off-game, `PlayerHoldsKit.HoldKnockback`, `KnockbackFactor` and `Pushback` give the same composition.

### Melee reach factors

Call `MeleeReach.Hold(player, weapon, source, factor)` to scale the range of the local player's melee swings with a kind of weapon while the returned `ReachHandle` is active:

- The kind is the item's prefab, `ItemData.m_dropPrefab`: the factor covers every copy of the weapon the player swings, at any quality, variant or world level, also one picked up, crafted or upgraded later. A weapon without a prefab, the bare fists, is told apart by its shared data, `m_shared`. Volund writes neither the item nor the shared data.
- Hold one handle for each kind of weapon. Handles taken on two copies of one weapon fall on the same kind and multiply; dispose the old handle before you take the next one.
- Each swing works on its own copy of the attack. Volund multiplies that copy's `m_attackRange` when the swing starts, for horizontal and vertical attacks only. Area attacks and projectile spawn points keep the native range. On such a swing, everything that reads the copy's range moves with the factor: the hit, a spawned piece's placement, the harvest point and the snow-shovel point.
- A change of `Factor` applies from the next swing. A swing already started keeps its range.
- Factors are refused, multiplied and clamped as for speed, per kind: non-finite or negative values are refused, several handles on one kind multiply, and the product is clamped to `[0, 4]`. They are not suspended while a motion lease controls the player.
- Volund's change runs last among the patches on `Attack.Start`, so it multiplies any change another mod made to the range before it. A mod that sets the range in a later patch replaces the factor.
- Volund ends the handle (populating `EndReason`) if the local player changes or disappears, if the `melee-reach` service faults, or during shutdown. Dispose it when your effect ends.
- Read the active multiplier with `MeleeReach.Factor(player, weapon)`. Off-game, `PlayerHoldsKit.HoldReach`, `ReachFactor` and `SwingRange` give the same composition.

### Low-slide pose, crouch, sneak, and jump holds

`MotionPose.LowSlide` is a `Drive` pose for sliding along the ground in a low crouch:

- It carries Valheim's walking velocity like `MotionPose.Coasting`.
- On the ground, it plays the crouch animation (except during an attack, bow draw, block, dodge, or stagger) without flagging the player as sneaking.
- Wind in the frame uses each source's crouch share—giving a low slide a crouched wind profile without counting as sneaking.
- If the `player-pose` service is unavailable, `LowSlide` falls back to `Coasting` (full wind, no crouch animation), matching the behavior of both the live game and the test kit.

To coordinate a crouch- or slide-based movement effect, Volund provides three holds. Take each only for as long as you need it; all three are refused inside Volund callbacks and end automatically on disposal, player change, service fault, or shutdown (after which no new holds are admitted):

- **`PlayerPose.ClaimCrouch(player, source)`** captures the crouch key, clearing and suppressing Valheim's crouch toggle. Each press is delivered to the highest-ranked claim along with whether the player was grounded (`TryTakePress(out grounded)`). Check `WasLatched` to see if the toggle was previously active, and call `Cancel()` to restore that latch if your activation is refused.
- **`PlayerPose.SuppressSneak(player, source)`** prevents the player from counting as sneaking on both the owner and all network replicas (via a session flag on the player's network object that is published on change and cleared on fault or shutdown while owned). Hold it for the duration of your movement effect, including airtime.
- **`PlayerPose.ClaimJump(player, source)`** forces a jump press to trigger a normal native jump instead of a guard or crouch dodge. Acquire it **before** starting the motion lease; otherwise, the game can roll between admission and your first `Drive` tick.

Inspect current state with `PlayerPose.CrouchLatched(player)` and `PlayerPose.SneakSuppressed(player)`. Always check `IsActive` on your holds and cancel any mechanic that depends on a hold Volund ended. `PlayerHoldsKit` lets you test these holds, toggles, grounded press states, and termination paths off-game.

### Traversal on fixed surfaces

Volund can check footing for walking on steep faces and capture a creature’s contact with a fixed surface inside soft-referenced locations and dungeons—including parts with renderer-fading or asset-loading components. A first capture casts one ray from each enabled, non-trigger collider attached to the subject's own rigidbody; a trigger, or a collider on a separate child rigidbody, casts none. Each ray takes its nearest hit without a rigidbody, so a corpse, dropped item or limb in front of fixed ground within the gap is skipped. The capture refuses if the winning hit is not fixed. A capture can land on a static world object with no rigidbody, such as an unpicked stone; if that object is later removed, the capture is refused at its next check, never moved to something else. A built piece without a rigidbody is refused when it is the winning hit; a piece that carries a rigidbody, such as a modded kinematic one, is skipped like any rigidbody hit and can expose the ground behind it. Across colliders the smallest gap wins:

- **`surface-footprints`:** Tests boot support and capsule clearance for both upright and turned bodies.
  - Obtain a footprint with `FixedSurface.Aim`, and call `Sample` with zero travel at the current pose before querying a proposed displacement.
  - Capsule sweeps use Valheim's native character solid mask. A full query buffer, a missing boot contact, or a turn requiring more than `32` swept segments refuses the step.
  - Near an upper ledge, `IStandingFootprint.FindStandingRoute` computes a three-segment route (lift upright capsule, cross the lip, descend) onto a dry walkable surface just past the edge. Re-verify each displacement with `ClearStep`, and call `Measure` to confirm native ground contact before releasing your motion lease.
  - For smooth transitions onto walkable ground, `IWalkableFootprint` provides the native walking slope threshold and a direct upright route to the last sampled walkable contact. Both standing routes check character clearance all the way to the destination; a failed room check with `LandingOccupied` set means another character is blocking the landing spot (read the flag after each query).
- **`traversal-input`:** Captures movement and jump input and gates chosen native actions. Open a `TraversalFrame` on the local player's motion lease (opening a second frame is refused). The pose driver reads traversal input first, then crouch and jump claims, and passes remaining input to the game. Opening a frame takes its own crouch claim and clears the native sneak latch; dispose it when done, or call `Cancel` to restore the prior latch on a canceled activation. Ending the motion lease automatically ends its frame. `TakeRefusal` reports a blocked attack, block, dodge, tool use or interaction; a blocked Build is not reported through it, in the game or in the testing kit.
- **`oriented-presentation`:** Rotates the displayed character rig and supplies the local camera pivot. Call `Place` with a world-space boot position, outward surface normal, facing tangent, and expiration time in `ZNet` seconds. Call `Clear` to withdraw the oriented pose while keeping the input hold active. A runtime fault ends the affected frame and returns control to the game.

Both `traversal-input` and `oriented-presentation` include dedicated off-game testing kits.

## Owner damage credit and health floors

Valheim normally assigns a creature to a nearby client for simulation. On the victim's owner, `Health.ReadContributions(victim, into)` appends the current entries to your list. Each damage entry measures the HP removed by the game's health write. Overkill contributes only the HP the victim had left. A hit absorbed in full contributes zero entries. The health that was really stored decides, also when another mod changes the value inside that write: a blow it lowers to 0 is a kill with a death record and a report, and a blow it raises above 0 is not. When another hit kills the victim from inside the write, the kill is that hit's. Mods that write health outside a hit bypass this observation.

For native player hits, `PlayerId` comes from the attacker's own network record, looked up by the hit's object ID even if the character has unloaded. Zero means no player identity was available. `Contributor` is the object's session key from the hit, including when the attacker has since unloaded. The skill is the hit's skill enum name, empty for `None`. Rules receive these facts in `DamageCause.Skill` and `DamageCause.CreditPlayerId`. A native hit has an empty source key and marker.

An owner can supply a different credited player to `Health.TryHit(target, hit, credit, out status)` or `Health.TryDamage(target, hit, lethalMarker, credit, out status)`. The existing direct-hit lethal marker and the credit marker have separate meanings. The following call records displacement with zero damage. Pass a contributing object key in the four-argument overload when you have one.

```csharp
var credit = new CreditTag(playerId, new Source(pluginGuid, "push"), "impact");
Health.RecordContribution(victim, credit, objectKey, ContributionKind.Displacement);
```

Credit identifies who the caller names. The library does not infer that a push or a body hold caused a later fall or assign a reward. Body holds and body leases record no contribution. Valheim generates ordinary landing damage for players. A mod can submit a fall hit for a creature. The game's native attacker on every hit stays intact. At death Valheim checks its name-keyed attacker flags, registers a flagged local player's kill directly, and routes registration to a flagged remote player.

The ledger merges entries with the same player ID, object key, kind and source key. It keeps the first observation time, latest time, marker and skill, total HP removed and hit count. Times are world seconds and can reflect a clock correction. The source key is the GUID and local name joined by a slash, with percent signs and slashes inside either component escaped as `%25` and `%2F`. Its encoded limit is 64 UTF-8 bytes. The marker allows 64 bytes and the skill name 32. A tagged hit outside these limits returns `HealthSubmission.CreditTooLarge` before calling the game. An invalid source returns `Refused`.

| Effect path | When a hit takes credit |
|---|---|
| Explicit status hash, including smoke, stats and wet | The manager returns a newly created effect, or the hit resets the active effect's time. A rejected creation or immune target gives the hit no credit. |
| Split fire and spirit | The post-resistance channel is positive and its burning or spirit effect survives application. The game removes an effect when it rejects its first tick as too small. |
| Split poison | The game leaves the incoming dose as the remaining poison. It accepts an equal or stronger dose and resets the timer. A smaller dose leaves the previous applier in place. |

Environmental smoke, lava and wetness can refresh an existing effect without a hit. That refresh keeps its previous applier. The five tick sites use the active effect's name hash to look up its credited player. Fire and spirit use separate hashes. A fresh effect instance starts without the previous instance's applier. A tick with no credited hit, including one from an environmental effect, has kind `StatusTick` and player ID zero. An accepted hit from an anonymous source clears the previous player. The table retains the 16 most recently applied or refreshed credited effects. The oldest loses credit when the table needs room for another active effect.

The owner's memory holds up to 16 contribution rows in a 1,024-byte encoding and 16 effect appliers. Each applier holds 20 bytes of field data for the player ID, effect hash and time. Together the two tables hold at most 1,344 bytes of encoded data, excluding runtime collection and string overhead. Four maximum-size contribution rows always fit. The least recently observed row goes first, even when the world clock moves backwards. A newly observed lethal hit therefore keeps its row. A freeze on the owner preserves the exact rows it witnessed and the inherited summary rows still in its ledger. The owner also reads `VictimLevel`, `VictimMaxHealth` and `VictimTamed` when HP reaches zero. These facts add nine bytes to the frozen value, which a ragdoll or tombstone receives once, up to 1,095 bytes, alongside the original lethal hit and marker. A non-finite maximum freezes as zero. Older frozen values read these fields as zero, zero and false. The three fields are stored only in the kill report.

The living body's replicated summary carries five (player ID, kind) totals and four credited effect hashes. Among contribution rows, a distinct player takes priority over a second row for another player. When a sixth row comes in, the oldest row of a player who has more than one is dropped, or, when no player has, the row whose last hit is oldest. The newest player therefore always gets in. Anonymous hits of the same kind share one total, and hits without a player take a place too, as one more player. Each row gives the last whole world second and damage rounded to the nearest HP, capped at 65,535. An inherited row has `SummaryOnly == true`, unknown count zero, an empty contributor key, source, skill and marker, and both timestamps equal to that last second. Subsequent owner-witnessed hits produce separate exact rows.

A new contributor row or changed applier publishes immediately. Repeated observations of the same rows coalesce to one publication per elapsed second. An observation one second or more after the last publication publishes at once; a change left pending is published by a sweep, which runs on the first frame at least 0.2 seconds after the previous sweep. Each summary row and applier expires after 60 quiet world seconds. A machine that receives a summary counts its second as no later than its own world time on arrival, for every read and when it takes the creature over. So an entry in the received summary ends at most 60 world seconds after the last snapshot that brought it. The owner's ledger drops no row by age: the rows it inherited stay there, as its own do, until the table needs room, and a kill report takes them along. A creature that comes back to life starts with an empty ledger. The owner removes the key when the last entry expires or the victim dies. Untouched creatures have no key. A server running Volund excludes the live summary from world saves. A server without Volund can keep an earlier summary when a later snapshot omits the key, save it with the object, and forward it after reload. Volund readers discard entries older than 60 world seconds.

An orderly handoff after publication gives the successor the received summary. Any handoff before the next publication can lose a pending change, and an abrupt departure can also lose data in flight. The successor has the last whole value it received. A peer outside the object's sync range can still have an earlier value. On Volund peers, the next newer data snapshot that omits the summary removes that copy. A change to ownership alone preserves the bytes. A former owner can retain the last summary it wrote, or the summary it opened in its owner ledger, until a newer data snapshot arrives. Reads use the current world clock. If it moves back inside the 60-second window while those bytes remain, the entry is readable again. A peer that only received its copy removes the bytes at expiry. Effects outside its four applier slots have anonymous ticks. Valheim updates active effects on the owner, so a burn typically stops when ownership moves. The game proceeds without waiting for publication.

The encoder produced **52 bytes** for three sword hitters and one burn on a creature, **10 bytes** for a player struck by 16 different creatures and **122 bytes** with all nine rows naming different players. Ten such creatures and three such players add 550 payload bytes per send round to each interested peer, 5.37% of Valheim's 10,240-byte budget. The key and byte-array length add eight bytes per object, plus a count byte if this is its first byte-array field, bringing that example to 654–667 bytes (6.39–6.51%). A moving object can be sent every 0.05 seconds. These are encoder sizes and framing estimates. Live traffic and frame time are measured at the in-game gate.

`Health.TryReadKill(view, out report)` reads the owner's frozen report at death, or a loaded corpse's report after replication. A creature's own object disappears at death. A tombstone requires items in the player's inventory. A corpse's victim and contributor object keys identify objects only in the session of the kill.

### Receiving kill reports

| Machine | Available facts |
|---|---|
| Victim owner | Immediate contributions and the frozen report through `Health.ReadContributions` and `Health.TryReadKill`. |
| Server | `Kills.Reported` on receipt. The `ObjectKey` overloads read the live summary or the frozen corpse record while that object exists, including outside loaded zones. |
| Any peer with a living victim loaded | `Health.ReadContributions` appends the latest received summary rows. |
| Contributing player | `Kills.Credited` on receipt of the server's notice. A notice held while the contributor was between characters is sent once they are identified again, up to 60 s after the server forwarded the kill; the report's delay to the server comes before that, and transport and up to 5 s of retries on a full socket after it. A notice can be lost, for example when the contributor is between characters for longer, so grant nothing from it. |
| Any peer with the corpse loaded | `Health.TryReadKill(corpseView, out report)` reads the replicated record. Other peers receive no broadcast. |

The server event identifies the ready reporting connection in `report.ReportingConnection`. The report is that owner's claim. The victim may already have disappeared when the server hears it. Among trusted players a mod can act on the report, for example to award experience. A server that must resist modified clients can check its own connection history, contributors' reported positions near the victim, its own reward rate per reporter and its own record of kill IDs. A different kill ID is a different claim. The server cannot prove the kill from a report alone. The rows a report inherited (`SummaryOnly`) come from what other machines published about the creature. Any client can be their source, and the connection that reports the kill need not be.

The server looks up each distinct, nonzero credited player ID among currently ready connections. It includes the local player on a host. Remote player IDs are client-reported. If nobody, or multiple connections, claim the same player ID, it sends no notice for that ID then; it holds the notice and looks again once a second for up to 60 s, as described under the player ID window below. A player already reconnected at lookup can receive the notice on their new connection. Queued sends stay bound to the selected connection generation. The notice goes to whichever ready connection currently reports that player ID. An overlapping crash and reconnect can therefore hold the notice until the old connection disappears, and lose it if that takes longer than 60 s.

A delivered report occupies at most 1,425 bytes, including the nine bytes for the owner's observations of the victim's level, maximum health and tamed state. It also carries the original kill ID, victim identity, time, position, lethal hit and contributions. A legacy lethal marker occupying at most 256 UTF-8 bytes travels in full. A longer marker travels as an empty string with `LethalMarkerComplete == false`. The victim and corpse keep the original marker. A marker that is not well-formed UTF-16, such as one with an unpaired surrogate, is replaced by an empty marker when you submit the hit, because the game cannot save it. The victim and the corpse then carry the empty marker, damage rules see it too, and the hit is applied as usual. Volund logs one warning the first time this happens in a session.

The server suppresses each kill ID for 30 minutes of elapsed server time. A duplicate received after expiry can raise `Reported` again. The server accepts at most 20 incoming report submissions per connection per sliding second and 64 distinct reports per sliding second overall. Thus its history holds at most **115,200 kill IDs** (1,800 × 64). At capacity the ID index and expiry queue hold 4,608,000 bytes of IDs and timestamps, plus collection capacity and indexing overhead. Expired entries are removed even during idle updates, the collections shrink, and changing the world session clears them. Each client suppresses its last 2,048 credited IDs in the session.

An owner can queue 64 reports before its next update, then send up to 20 per sliding second. Additional kills while all 64 slots are occupied lose their delivery. Each endpoint stages up to 256 incoming messages. The server allows up to 32 waiting reports per connection. When several connections have reports waiting, the next grant goes to the one with the fewest grants in the trailing second. Ties go to the oldest waiting report. Once the global budget is full, reports wait for capacity for up to five seconds. When all staging slots are occupied, a less represented reporter can take the newest slot from the largest report backlog if that reduces the gap. A report can still be lost at its connection limit, at an unshareable full queue, or on expiry. Forwarding needs at most 16 destinations per kill. A full transport queue can defer a notice for five seconds, with up to 1,024 pending notices on the server. Reports and notices have one transport submission per destination once accepted. Departure, packet loss or exhausted budgets can prevent delivery. The owner never stalls native damage or death to wait for the network.

### Awarding experience on a trusted server

Subscribe to `Kills.Reported` on the server after `damage-credit` and `peer-channel` are available. For example, this policy awards ten experience points to each named player whose retained rows show positive damage. A victim owner can also read its report synchronously during `Character.m_onDeath`, before Valheim destroys a creature.

```csharp
void OnReported(KillReport report)
{
    var players = new HashSet<long>();
    foreach (var row in report.Contributions)
        if (row.PlayerId != 0 && row.Damage > 0)
            players.Add(row.PlayerId);

    foreach (long player in players)
        experience.GrantOnce(report.KillId, player, 10);
}
```

`experience.GrantOnce` belongs to the mod. Use the kill ID as the grant ID in each player's [character record](#saving-character-progress-in-a-world), or commit the kill ID, player ID and experience increment together in your own store. An inherited `SummaryOnly` row has rounded damage and no source, marker or hit count. A policy that requires an exact amount or a particular tag should use owner-witnessed rows only. On a server that must resist modified clients, neither pay lasting rewards on `SummaryOnly` rows alone nor hold them against the reporter: another client can have published them. To count a push, explicitly include `Displacement` in the policy.

Attach the handler with `Kills.Reported += OnReported` and detach it on unload. On each client, `Kills.Credited` can show participation for the signed-in player. Use the mod's own confirmed balance for an award notification. Use `Credited` for display only. Any connected client can submit a claim that causes this notice, and its `ReportingConnection` is empty. Grant experience and other rewards from the server's `Reported` handler, where the mod can check the reporting connection. For a remotely owned victim, register `Health.AcceptCredit` on its prospective owners and inspect the final answer from `Health.RequestHit` as described below.

### Asking the victim's owner to apply a hit

`Health.RequestHit(target, hit, credit, answered)` uses the owner-request router with a five-second deadline. The caller receives the router's single final answer after submission returns. On admission, `answer.Connection` identifies the owner that checked the hit, as seen by the requester. A requester can have eight requests pending and start 20 per sliding second. Ten simultaneous remote hits from one requester can therefore receive two `RateLimited` answers. `Admitted` means the owner submitted the hit to the ordinary damage path. Vanilla admission, shields, resistances and registered health rules determine the HP change.

On each prospective owner, register `Health.AcceptCredit(source, request => ...)` and keep the returned handle. Gates are scoped by plugin: a requested hit is judged only by the gates registered under the same plugin GUID as its `CreditTag.Source` (compared exactly), and a gate never sees another plugin's requests. Each plugin that sends requested hits therefore registers its own gate on the owners. With no gate of that GUID the owner refuses with `No credit gate`. Every gate of that GUID must return null to admit. A refusal string or exception stops the request. `request.Request.From` contains the router's requester identity, stamped by the server from the requester's own connection as described under [Requests to a body owner](#requests-to-a-body-owner), and `request.Request.Connection` is that connection when the owner is the server or host. A client submitting locally uses its latest server-stamped identity. A host uses its own session identity. `request.Credit` is the claimed attribution. Each gate gets a separate native `HitData` copy in `request.Hit`. Gate edits cannot change subsequent gates or the submitted hit. The requester sets the attacker, credit, damage, status-effect hash, eitr gain and push. Check those fields against the mechanic's rules. An admitted attacker enters Valheim's own attacker flags.

The request carries the game's serialized hit fields. A Unity collider is local to its scene and does not travel, so Volund carries the weak spot instead: the requester resolves `hit.m_hitCollider` against its own instance of the target exactly as `Character.Damage` does and sends that index, and the owner gives the decoded hit its own instance's collider for the index before it submits through `Character.Damage`. A requested hit therefore lands on the same weak spot as the same hit submitted on the owner. The index is stable because `m_weakSpots` is a prefab field the game never assigns; an index the owner's instance does not have submits with no weak spot. The caller's `HitData` is left as it was. Volund checks framing, finite numeric inputs, tag sizes and the existing user table before decoding an attacker key. Oversized credit returns `Refused` with reason `CreditTooLarge` before sending. Volund rechecks the loaded body and ownership after each gate and before submission. The router can retry an ownership change. An admitted hit can outlive a lost reply or an expired ticket.

### Keeping an owned creature alive

Register `Health.Floor(source, applies, minimum)` on every peer that can own the creature. Dispose the returned handle to remove it. Give it a positive finite HP minimum. An incoming hit can leave a creature already below the requested floor at its current HP. The floor never heals. After ordinary fall or final rules have run, the owner limits the remaining damage to preserve the highest matching minimum. Contributions measure the resulting HP loss. Direct health writes by mods, changes to maximum health and the game spending HP through `Character.UseHealth` bypass the floor and the ledger.

Use a stable property of the creature for the predicate. Each peer asks `applies` once for each creature object, when the floor is registered (for creatures already loaded) or when the creature loads, and keeps the answer for that object's loaded life, including after its ownership moves. A later change on the creature is not seen until a floor on that peer is registered or disposed, or the creature loads again as a new object. After changing what the predicate reads, dispose the floor and register it again. Volund selects already loaded creatures before activating a floor and selects new creatures as they load, including replicas that may later gain ownership. Registration changes refresh successful selections and those still eligible for retry. Inside a callback, damage uses the remembered selection. A creature created and hit inside that callback uses the highest active floor until the callback returns. A predicate exception protects the creature, logs the error once and allows up to three attempts per creature and registration. Volund retries on the next ordinary contact or plugin update. After three consecutive failures, that floor protects the creature for the rest of its loaded life, even if another floor is added or removed. Disposing that registration ends its protection. During its own first evaluation, damage from the predicate itself also uses a protective answer. `Health.Floor` requires the `health` service, and floors have their own boundary inside it. If the two game members floors use (`health.loaded-characters`, `health.loaded-character`) did not check out, health reports itself degraded and `Floor` throws `InvalidOperationException` naming them; interception, healing and hits work as before. A fault while installing the character-load hook or selecting floors switches floors off for the session, removes every floor, degrades health with the failure `health.floor` and logs one line; the rest of health carries on. Watch `Api.StatusChanged` for that change after registration. Floors do not fail closed. If the `health` service itself faults while it handles a hit, that hit goes ahead exactly as the game would apply it, with no floor, because a faulted service leaves the game's own operation intact; every later hit does too. `Api.StatusChanged` reports the fault on the next Volund update, so a hit that lands between the fault and that update can kill a floored creature. Keep any protection that must never lapse in your own mod as well.

**Status ticks and the tombstone.** The marks on the game's five status ticks and the hook on the tombstone are parts of `health` that can be off by themselves. If the member is missing or the game's code there does not match, health reports itself degraded and `Failures` names the part: `health.tick.stats`, `health.tick.wet`, `health.tick.poison`, `health.tick.burning`, `health.tick.smoke`, `health.tomb` or `health.setuptomb`. Rules and floors still act on an unmarked tick, but its `DamageCause.IsStatusTick` is false, so an attackerless one reads as `IsEnvironmental`, and its damage gives no credit to whoever applied the effect. Without the tombstone's hook a grave carries no lethal hit. A lost hook or a code change in the game's own damage and heal methods still turns all of health off, because a rule or a payment could otherwise be skipped without anyone knowing.

The [in-game gate](health-credit-gate.md) gives the assertions for native damage parity, floor selection, ownership changes and delivery.

### Fire, spirit and poison on a routed hit

On a routed hit the game applies resistance and armour, then takes the fire, spirit and poison off the hit and hands them to the burning, spirit and poison effects. Their damage arrives later as status ticks: separate hits with no attacker. A rule at `Final` therefore never sees those parts on the hit itself, and a tick cannot tell which hit fed its effect, because one burning effect pools fire from every source. A rule at `DamageStage.BeforeStatusDamage` sees them on the hit:

```csharp
Health.Intercept(source, DamageStage.BeforeStatusDamage, (cause, amount) =>
    cause.HasAttacker ? DamageChange.Paid(amount * 0.5f, () => TryDrainCharge(cause.Victim)) : DamageChange.Keep);
```

- **What the rule reads.** `amount` is `cause.Split.Total`. `Split.Fire`, `Split.Spirit` and `Split.Poison` are the parts after resistance and armour, multiplied by the damage-taken rate the victim's next `ApplyDamage` would apply at the moment of the hit: a player's damage-taken world modifier, or for a creature its difficulty scale for nearby players times the player-damage world modifier. A point here is on the scale of a point at `Final`. `Split.PoisonRemaining` is what the running poison still has to deal, on the same scale, or 0. The rest of the cause is the hit's own: its `HitId`, kind, attacker and credit equal what `Final` sees for the same hit.
- **The ticks may not match the parts.** The game applies the rate again at each tick, so the ticks sum to the parts only while nothing changes during the effect. Players arriving or leaving change a creature's rate, a world modifier can change, being wet makes a burn's timer run five times faster, the number of ticks follows frame timing, and a tick under 0.1 after scaling is dropped.
- **Order.** The stage runs on the victim's owner, as `Final` does, once per routed hit with a positive part, before the hit's other damage reaches `Final`. A rule here pays before the hit's `Final` rule does, also when the physical part of the hit then kills the victim. It never runs on a status tick or on a `TryDamage` hit, whose fire is ordinary damage at `Final`. A rule registered on a dedicated server that owns no character is never called.
- **What a result does.** `Paid` and `PaidByEquipment` work as at `Final`: ignored unless the remaining amount is below the current one, applied only when the debit is accepted, and later rules at this stage can only lower it further. `Replace` may also raise the amount, and a result equal to the amount the rule received changes nothing. The library lowers or raises every part by the same fraction; a part at 0 stays 0, and no part is raised past `float.MaxValue`. A part lowered to 0 starts and feeds no effect. The game still drops a first fire or spirit dose below 0.2 per tick, and a poison dose below `PoisonRemaining`, which payment never changes; lowering the dose to exactly that value can round below it, so aim above it to keep a dose.
- **Its own payment record.** A debit accepted here does not make a later `Replace` at `Final` lower-only for the same hit. Its receipt reports true when the lowered parts reached the game's effect calls or every part was paid to 0, and false when the victim's owner changed or the game threw before the hit ended. A throw after the effect calls also reports false, so the payer may refund a dose the game took. If `health` turns off in mid-hit and the game goes on to the effect calls, the receipt reports true. If another mod applies the same `HitData` again before the routed hit has ended, the receipt still comes once, for the hit that paid.
- **Credit.** The hit takes credit for the dose the game accepts, as the effect table above describes. A part paid to 0 leaves the current applier in place. A partly paid fire or spirit dose that the game accepts takes credit for the whole running burn, including fire that another player's hit added to it, because the game keeps one pooled burn. A partly paid poison dose takes credit only when it is at least the remainder; otherwise the earlier poisoner keeps it.
- **Hits with a status effect of their own.** A hit that carries a status-effect hash, such as an attack that applies burning or poison directly, starts or refreshes that effect, and moves its credit, earlier in the hit, unless the hash is burning, frost, lightning or poison and the victim's own damage modifiers make it immune to that damage type. This stage cannot stop it; only the parts the game splits off reach the stage.
- **When it is off.** The stage belongs to `health`. Its rules are kept and not called while health is not usable, and while `Api.GetStatus(ServiceNames.Health).Failures` lists a failure whose `EntryId` is `health.split`. That failure appears when a game member the stage needs did not pass the start-up self-check, when the stage's hooks fail to install, when the game code at the split does not match, when `Character.RPC_Damage` is rebuilt without health's own rewrite of it (see test outages), or when the stage faults; health is then degraded, the rest of health carries on, and the stage stays off for the session. The hit then goes ahead as the game applies it. Watch `Api.StatusChanged` for the change.

## Sending messages between peers

Open the same channel on the server and on every participating client. The source's plugin GUID and local name identify the channel. Their encoded key, including its length prefix, must fit in 512 UTF-8 bytes. Keep the returned handle until your plugin unloads, then dispose it. The server also needs the registration when it only relays messages.

```csharp
private Channel updates;

private void OpenChannel()
{
    updates = Channels.Open(new Source("example.my-mod", "updates"), 256, message =>
    {
        ApplyUpdate(message.Sender, message.Payload);
    });
}
```

Open channels, record scopes, request handlers and holds when their service is usable, not unconditionally in `Awake`: `Channels.Open`, `ServerRecords.Register`, `OwnerRequests.Handle` and `BodyHolds.Register` throw `ServiceUnavailableException` while it is not. Volund finishes its start-up check before the `Awake` of a mod that declares the dependency and does not announce the result again, so first ask `Api.IsUsable(ServiceNames.PeerChannel)`, or the name of the service you need. If it answers false, subscribe to `Api.StatusChanged` and open them when it reports that service usable.

Call these APIs on the game thread. Use `updates.ToServer(bytes)` to reach the world server and `updates.ToPeer(peer, bytes)` for one destination. On a client, even a send addressed to its own peer ID goes through the server. A host sending to itself receives the message on the next Volund update. `ToAll` attempts every matching remote connection, including those after a failure. It returns `Partial` for mixed success. With a valid payload and no ready peers it returns `Sent` and an empty result map. Use `ToAll(bytes, out var destinations)` for the result of each attempt. A handler runs inside Volund's callback guard, and Volund logs a handler exception and continues with later messages.

The server identifies the sender from the receiving connection. For client-to-client delivery the server stamps that original peer ID. On the receiving client, `Sender` is the origin and `FromServer` says whether the server originated the message. Treat application bytes as input from that sender.

`Api.GetStatus(ServiceNames.PeerChannel)` reports the local service's health. `Peers.Ready` lists matching direct connections. Each side announces its protocol version after the game admits a connection. An unmodified peer ignores the discovery RPC. Until versions match, sends to that connection return `NoPeerSupport`, and it receives no application traffic. On a client, `Peers.Ready` holds only the server, once its announcement has arrived: hold a client's own requests until then rather than sending and retrying. A client can send to another client only after the server has told it that client joined, which takes a round trip after both are ready on the server. Until then such a send returns `NoPeerSupport`. Keep the `PeerConnection` from `Peers.Joined` and send to it; `Peers.Left` ends it. `Peers.TryConnection(peer, out connection)` answers the same question on demand: true, with the current connection, once this machine may send to that peer. The connection stays open. `NotConnected` means there is no direct route, or that the destination's socket has closed: the game lists such a connection for about a frame, or one more for each other connection closing at the same time, and `Peers.Left` follows when it removes it. A kept send to it returns `NotConnected` too and is not kept, unless an earlier frame of that channel is still waiting for the connection: then it returns `Queued` and drops with that frame as `Disconnected`. In `ToAll` that destination counts as failed. `Sent` means the local transport accepted the message. The destination can still disconnect or drop it. A host loopback returns `Queued`, and a kept server-to-client send on a channel opened with `ChannelOptions.KeepSeconds` also returns `Queued` while waiting for socket queue room. `ToAll` returns `Queued` when every ready destination accepted the frame and at least one was kept, and `Partial` when some accepted (`Sent` or `Queued`) and others failed.

Choose a payload limit between 0 and 8192 bytes. Both endpoints enforce their own limit, and the server checks its limit before relaying. From the server to a client, and from client to client, the whole frame must also fit in 8,128 bytes, so the largest payload there is 8,117 bytes less the channel key's UTF-8 bytes, and 8 less again on a relay. A larger one answers `TooLarge`. A client's send to the server and the server's sends to itself can use the full 8,192. In any trailing second the server accepts up to 200 frames and 65,536 frame bytes per sender, including the channel key and protocol header. A change of the sender's number adds nothing to these limits. The server drops excess frames and records the cumulative count in `peerRateDrops` in its self-check report. Local loopback can return `RateLimited`. Remote drops have no acknowledgement.

**What `Sent` means on a relay.** A client's `ToPeer` to another client returns `Sent` when its own connection to the server accepted the frame. It does not mean the destination received it: the server can still drop the relay, and nobody tells the sender. Acknowledge in your own messages when delivery matters. A relay frame counts the payload, the channel key, an 11-byte header and an 8-byte sender stamp. The client refuses a relay whose frame would exceed 8,128 bytes with `TooLarge`, because the server could never forward it (see the socket limit below).

The server relays to each destination at most 100 frames and 16,384 frame bytes per trailing second across all senders. Each ready client, including the destination for self-relays, has an equal share of both limits: with N ready clients, 100/N frames and 16,384/N bytes. A sender's first relay to a destination in any trailing second passes whatever the shares and totals, so every sender can always get one frame of any size the socket limit allows through each second. A destination can therefore receive one frame per ready sender beyond the totals in a second. Unused shares stay available to their senders and are not passed to others. Spending before a join still counts toward the destination's total until the second expires. Above its share, or while the destination's socket queue has no room for the frame, the server drops the relay and counts it in `peerRelayDrops` in its self-check report (`RelayDrops` on a kit server).

A Steam link shares a fixed 153,600 B/s with the game (`ZSteamSocket` sets that send rate). The server yields to world sync when the socket queue plus the next direct or relayed application frame would exceed 8,128 bytes, which also leaves 64 bytes for the RPC envelope. World sync does not watch the queue continuously. It waits until a 0.05 s timer passes, then checks one peer per frame, so with N peers at 50 fps each peer is checked every max(3, N + 1) frames. A check sends only when that peer's queue is at or below 8,192 bytes, and its package fills the queue to 10,240 bytes plus up to one object. On Steam the queue counts sent bytes until the client acknowledges them. Between checks the acknowledgements drain the queue below 8,128 bytes, and server-to-client frames get through in those gaps. Volund retries kept frames on every update. On the server it also offers them immediately before world sync checks each peer (a hook on the game's per-peer object sync, `ZDOMan.SendZDOs`), so in that frame they take queue room ahead of the sync. The hook sends only frames that fit under the 8,128-byte cap, so the check that follows still finds the queue at or below 8,192 bytes and sends: the library never makes world sync skip a check. While library frames hold the queue near the threshold, world sync to that client gets at most 2,112 bytes per round. Before a check, consumer channels' frames may take at most 2,048 bytes a second of that peer's room (with a 4,096-byte burst and one frame over); the library's own replies are exempt and held to their reserve below. Volund's update flushes the rest under the cap as before. In the kit's model this limit holds a flooding consumer's cost to the sync at 3 to 7%, against 19 to 28% without it (figures below; tests `SyncFlushTests.ConsumerFramesBeforeTheSyncStayWithinTheirRate` and `TheFlushLengthensTheSyncByLittleAtEachJoinSize`).

**How long a reply waits while a client joins.** These figures come from the off-game kit's model of the game (`NetKit`'s default refill mode), not from a measurement in the game. At 153,600 B/s, a 0.1 s round trip with up to 20 ms of acknowledgement jitter, and 50 fps, a join syncs about 60 KB of objects a second: 100 KB in 1.7 s, 1 MB in 17 s, 3 MB in 50 s. During the sync about 70% of library updates find no room for a 200-byte frame, but the longest run without room is 8 updates (0.16 s). A kept reply to a request sent during the join arrived within 0.26 s of the request at every size (median 0.12 s), and so did a latch answer. At a 0.3 s round trip the sync takes twice as long, and replies waited up to 1.7 s. A join into a large base is guessed at 1 to 3 MB of object sync, plus 0.1 to 1 MB of routed messages that ignore the queue (game RPCs and mods' join-time data). Both sizes are estimates until someone measures them in the game. Routed bytes delay the sync, not the replies: with 1 MB of them, a 3 MB join took 57 s and replies still arrived within 0.26 s.

**Why kept frames go before the sync's check.** The game sets no order between its network update and Volund's update within a frame. Suppose world sync's check ran first and acknowledgements arrived at a perfectly regular pace. The queue would then fall below the cap only in the frames the sync checks, and the check would refill it before Volund's update looked. Without the hook, the kit's model shows this at round trips of 0.15 to 0.2 s with no acknowledgement jitter (1 MB join): replies waited up to 17.2 s and 22.4 s, and 24 of 34 and 34 of 44 latch answers timed out. With Volund's update first in the frame, every case answered within 0.38 s. With the hook, both orders answer: at 0.15 s every reply and latch answer arrived within 0.24 s, at 0.2 s within 0.38 s. Its cost to the sync, in the same model (0.1 s round trip): with kept replies only, a 100 KB to 3 MB sync finished between 0.18 s sooner and 0.06 s later than without the hook. A consumer flooding one kept channel with four 2,000-byte frames a frame lengthened the sync by 3 to 7% more than the same flood without the hook (100 KB 1.94 s against 1.88 s, 500 KB 9.86 against 9.26, 1 MB 19.46 against 18.44, 3 MB 58.16 against 55.76); without the 2,048-byte limit it was 19 to 28%. These are the model's figures, not a measurement in the game.

**Replying to a joining client.** Open the channel that replies to a client with the keep option (`ChannelOptions.KeepSeconds`, below). A reply refused in a frame without room is then retried on every update until a gap lets it through, instead of being lost.

**Reading the counters on a server.** `peerQueueRefusals`, `peerKeptDrops` and `peerKeptSent` in the self-check summary line and in `BepInEx/volund-selfcheck.json` show what the queue does in the game. `peerKeptSent` counts kept frames later sent; a frame sent at once is not counted. Each kept counter is split between the library's own replies and consumer channels: `peerKeptDrops 3 (library 1, channels 2)` in the line, `peerKeptDropsLibrary` and `peerKeptDropsChannels` (likewise `peerKeptSentLibrary` and `peerKeptSentChannels`) in the JSON. A frame replaced by its replace key is not counted as a drop. A change of any service's status rewrites the report at the next Volund update. A change in the counters alone rewrites it at most once a minute, and at shutdown. To read them at once, use `Peers.Counters`: a `PeerChannelCounters` snapshot of the same values (`RateDrops`, `RelayDrops`, `WarningsSuppressed`, `QueueRefusals`, `LibraryKeptSent`, `LibraryKeptDrops`, `ChannelKeptSent`, `ChannelKeptDrops`, and the totals `KeptSent` and `KeptDrops`), read live in this process with no allocation. On a client it holds that client's own counts. A kit machine has the same snapshot as `Counters`.
- Normal: `peerQueueRefusals` rises while a client joins or enters a dense area, then stops. It is one aggregate of every send refused under queue pressure, across all channels and peers, and nothing is logged per refusal; a nonzero value around joins, relogs and respawns is expected and is not by itself a fault. In the model, a mod that retries one unkept send every frame raises it by about 35 a second (70% of 50 updates) for the sync's length: about 17 s per MB at a 0.1 s round trip. Volund's own services add their retries. `peerKeptSent` rises during a join when replies had to wait. `peerKeptDrops` stays at zero.
- Trouble: `peerKeptDrops` above zero, meaning a kept frame waited past its keep time or its connection left first (the `OnDropped` reason says which). Or `peerQueueRefusals` still rising a minute or more after the last join while nobody enters a new area: a client's link is slower than world sync needs, or something fills the queue.

**Queue refusals and opt-in kept sends.** On an ordinary channel (opened without `ChannelOptions`), a `ToPeer` or `ToAll` frame refused for queue room is **not** kept: the call returns `RateLimited` at once and increments `peerQueueRefusals` in the self-check summary line and JSON report (`QueueRefusals` on a kit server). The counter counts each refused send attempt, including every refused retry and sends held back solely to preserve channel order. The caller must keep and resend the frame itself unless the channel was opened with the keep option. Split downstream messages that exceed 8,128 bytes (or their relay byte share). A frame larger than 8,128 bytes can never pass, even on an empty queue: `ToPeer`, with or without a keep time, answers `TooLarge` once the connection and its version have been checked, and `ToAll` answers `TooLarge` with no destinations, also when nobody is connected. It is not counted in `peerQueueRefusals`. `RateLimited` means that the same frame can pass later. A relay is never kept for room: the server drops it and counts it in `peerRelayDrops`. A client sending to the server shares its own socket queue with the game without this check.

To let Volund hold direct server-to-client frames that are refused only for queue room, open the channel with `Channels.Open(source, maxBytes, received, new ChannelOptions { KeepSeconds = ..., OnDropped = ... })`:
- **The cap, exactly:** a direct server-to-client frame goes at once only while the destination's socket queue plus the frame is at most 8,128 bytes. The frame is the 11-byte header, the channel key's UTF-8 bytes and the payload; 8,128 is the game's 8,192-byte threshold less 64 bytes kept for the game's RPC envelope. With a 41-byte frame (an 18-byte key and a 12-byte payload), 8,087 bytes queued sends it and 8,088 keeps it; 8,128 bytes queued keeps any frame. When several kept frames go in one update, each one already sent counts with its 64-byte envelope.
- **When a frame is kept:** only a direct server-to-client send refused solely for socket queue room returns `Queued` and is kept (with a copy of the payload). Every other refusal (rate limit, relay share or queue, payload over `maxBytes`, frame over 8,128 bytes, version mismatch, not connected) is unchanged. Keeping never bypasses relay budgets or the 8,128-byte queue cap: every kept frame is re-checked against the 8,128-byte cap when it is finally transmitted on a later Volund update.
- **Order:** within one channel to one connection, kept frames go out in strict submission order, and a later frame on that channel to that connection is kept behind an earlier kept one rather than overtaking it. Across channels to one connection, kept frames are attempted in submission order, and a channel whose head frame does not yet fit in the available socket room is skipped so other channels whose head frame fits can still flush without head-of-line blocking. This is by design: a small urgent reply waits behind a large kept frame on the same channel. Send replies on a separate channel opened with the keep option.
- **Per-connection bounds and the channel share:** consumer channels share a limit of **64 frames** (`ChannelOptions.MaxKeptFramesPerConnection`) and **65,536 frame bytes** (`ChannelOptions.MaxKeptBytesPerConnection`) per destination connection. One channel may hold at most half of it: **32 frames** (`ChannelOptions.MaxKeptFramesPerChannel`) and **32,768 frame bytes** (`ChannelOptions.MaxKeptBytesPerChannel`) per connection, so one busy mod cannot take the whole budget. Volund reserves another **16 frames** and **8,192 frame bytes** per connection for its own single-shot replies, outside both. A send that would exceed its channel's share or the connection's limit is refused and counted in `peerQueueRefusals`: `ToPeer(long, ...)`, `ToPeer(PeerConnection, payload)` and `ToAll` return `RateLimited`, as in 0.6.0; the per-send form returns `KeptFull`.
- **The per-send form:** `channel.ToPeer(connection, payload, keepSeconds, replaceKey, tag)` sends one frame from the server on a channel opened with `KeepSeconds`. Order, bounds, the share, the cap and the library's reserve are as above.
  - `keepSeconds` is this frame's keep time: fractional monotonic seconds counted from the call, above zero and at most the channel's `KeepSeconds`. A larger value is refused with `ArgumentOutOfRangeException`, never clamped. To keep a reply only until its request's own deadline, pass the time that request has left with each send.
  - `replaceKey` (default null: nothing is ever replaced): a kept frame on the same channel to the same connection with the same key, not yet sent, is dropped with `KeptDropReason.Replaced` once the newer frame is sent or kept. The newer frame goes to the back of the channel's order with its own deadline, so re-sending with the same key extends the deadline. A frame already sent is never affected, and a refused newer frame replaces nothing.
  - `tag` is any object of yours, returned in `KeptSendDrop.Tag` and `KeptSendSent.Tag`.
  - It returns `Sent`, `Queued`, `KeptFull`, `Unavailable` on a client, or what the plain `ToPeer` would. A channel opened without a keep time throws `InvalidOperationException`.
- **Deadline and drop notification:** the caller sets `ChannelOptions.KeepSeconds` in monotonic seconds counted from each send call, up to `ChannelOptions.MaxKeepSeconds` (**30 seconds**; zero disables keeping). A kept frame is dropped and counted in `peerKeptDrops` (in the self-check line, JSON report, and `KeptDrops` on a kit server) when its deadline expires (`KeptDropReason.Expired`), when the destination connection leaves or is replaced (`KeptDropReason.Disconnected` — never sent to a later connection, even one with the same peer ID or player), when the channel is disposed (`KeptDropReason.ChannelClosed`), when the server session ends: a world change, a server restart or Volund unloading (`KeptDropReason.SessionEnded`), or when the peer-channel service stops being usable through a fault or a test outage (`KeptDropReason.Unavailable`). A frame dropped for any of these is never sent later, even after you dispose and reopen the channel for the same source. `KeptDropReason.Replaced` is reported but not counted. Supply `ChannelOptions.OnDropped` (`Action<KeptSendDrop>`) to be notified inside Volund's callback guard on a later Volund update with the destination `PeerConnection`, a copy of `Payload`, the `KeptDropReason` and your `Tag`. When Volund unloads, it delivers the remaining notifications inside the guard before writing the final self-check report.
- **Sent notification and counts:** supply `ChannelOptions.OnSent` (`Action<KeptSendSent>`) to hear, inside the guard on a later Volund update, once per kept frame when it is finally handed to the transport, with its `Connection`, `Tag` and `KeptSeconds` (time from the send call). A frame sent at once raises nothing. Each `Channel` also counts its own: `Kept` (now, across connections), `KeptSent`, `KeptDrops` and `KeptReplaced` since it was opened.

The library's own services handle queue congestion themselves: hold renewals and grants (a paid hold ends if its owner hears nothing for `ConfirmSeconds`), kill notices (5 s), owner requests (their own deadline), and record pushes and removals retry on `RateLimited`; single-shot record read `Missing` answers, latch answers, and hold `Aborted`, `Committed` and `Ended` replies use the kept path. A latch `Claimed` answer waits for socket room no longer than its claim has left, and is then dropped; the asker hears `NoAnswer` when its own five-second wait ends. An answer already sent can still arrive after the claim has ended. A hold's answers to a payer's repeated queries (`Missing`, and `Committed` for a hold already running) are not kept, so a payer that has just joined can wait for them until the world sync to it finishes; the payer's own cutoff still applies.

#### The library's share of world sync

Two services also add bytes to objects the game replicates, and the game resends a moving object's whole data in each round it sends that object (up to 20 a second). Per interested client and round: a held body carries an 81-byte note; a struck creature carries a credit summary of about 60 bytes typically and at most 131; a player about 19. The library's share is roughly 81 × held bodies + 60 to 131 × struck creatures + 19 × players, against the game's 10,240 bytes per round. Ten fighting creatures, three players and three holds come to about 900 bytes (9%). An owner keeps at most 25 started holds, also after handoffs, so the notes from one owner stay at or below 2,025 bytes (20%). Twenty fighting creatures with typical summaries, three players and 25 holds come to about 3,280 bytes (32%); with every summary at its worst size, about 4,700 bytes (46%). Above the window the game spreads that client's world sync over more rounds.

The real transport orders frames per connection. Volund delivers each admitted copy and does no deduplication. It discards queued messages when their connection closes. Each channel logs its first handler failure per second. The report counts further warnings in `peerWarningsSuppressed`.

### Identity and admin checks

On the server, `Peers.TryIdentify(peer, out var who)` reads a live remote connection. Once the connection's socket has closed it returns false, and `Peers.IsAdmin` answers false, even before `Peers.Left`. On Steam, `PlatformUser` is the ID supplied by the socket. It is empty on PlayFab and other backends where Volund has no socket-bound platform ID. `Backend` identifies Steam, PlayFab, or another socket. On both game builds, a refused Steam ticket-check request sends error 8 and returns before the peer becomes ready. The game does not wait for final Steam ticket confirmation. PlayFab can become ready while its asynchronous authentication check is pending. On failure the server sends error 5 and leaves the connection open. A client that ignores the error can remain ready.

Clients choose their peer IDs. The game checks a joining client's ID for collisions: it refuses one that equals the server's own or a live connection's (`ZNet.RPC_PeerInfo`, both builds).

A client makes no such check on the number its server announces. If that number is the client's own, Volund's peer channel on the client refuses it: the client does not count itself the server (`Peers.IsServer` is false), and it never links that connection or sends it a Hello, so no frame from it reaches a channel and `Peers.Ready` does not list it. It logs at most one warning per number per world.

A peer's number is a session number, not an account. A number can change on a live connection without a reconnect. Other machines then see the old number leave and the new one join on that connection: `Peers.Left` for the old number, whose kept sends drop as `Disconnected`, then `Peers.Joined` for the new one a second later. In that second the connection has no channel: `Peers.Ready` lists neither number, and channel messages from it are dropped.

The game forwards a routed call's sender unchecked. Never pass it to a Volund identity or admin check. For a numeric peer ID in `Peers.IsAdmin(long)` or `BodyPeers.Identify`, use a number from Volund such as `ChannelMessage.Sender` or `PeerConnection.Peer`. Another connection can reuse a departed connection's ID. Use the connection overload of `Peers.IsAdmin`, `Peers.TryIdentify` or `ToPeer` to reject a replacement connection. Subscribe to `Peers.Joined` and `Peers.Left` for update-time notifications and retain the `PeerConnection` for work that outlives a handler. A received message carries its original sender's handle in `Connection`, including on relays. Handles support equality and dictionary lookup on the receiving endpoint. The numeric overloads refer to whoever currently holds the ID. On a private server whose players know each other, a nonempty socket-bound ID can bind a record to the account that first used it. It provides no proof against a determined impostor.

`ReportedCharacter` is the character the client last reported with the game's `CharacterID` call, a key for an object in this world session. `ReportedPlayerId` is the player ID the client wrote on that character with `Player.SetPlayerID`. The server reads it from the character once the character reaches it in world sync, and only while the server records that connection as the character's owner and, since 0.7.1, as its creator, else it is 0. The client can write any value there. Ownership is replicated from clients too, and the game accepts an ownership change a client sends; a character taken over that way gives its new owner 0, because that connection did not create it. So both are the client's report, not authority. No 1.0.32 client sends the game's `PlayerID` call, and Volund ignores it. Volund includes both in `request.From` for owner-request handlers. A client's own copy of its identity, used for its local requests, follows the server's. The server republishes it at most once a second, so the copy trails by up to about a second, longer when the link is congested. Treat them as the requester's report when deciding whether to admit a request.

`ReportedPlayerId` is 0 while the server has no character for the connection that the connection created and owns. With a stock 1.0.32 client that covers some seconds after a join, and it also happens on every death. A dead player keeps its old ID until the server loses the dead character or the client reports no character; a stock client does both about 10 s after the death (`Player.OnDeath` asks for the respawn 10 s later). Then it reports no character until the respawned one reaches the server, so both `ReportedPlayerId` and `ReportedCharacter` can read 0 meanwhile. So each death takes the same connection's ID from real to 0 and back. `TryIdentify` still identifies the connection in that window. The player ID reads 0, and `ReportedCharacter` can read empty too. During a spawn the new `ReportedCharacter` key can reach the server before the character's object does, and the ID reads 0 until the object arrives. In that window:
- `TryApply(connection, ...)` returns `Refused`, and a first grant by subject finds no connected account for that player. Volund does not retry a refused grant: the caller grants again once the ID is back.
- `RequestOwn` answers null, because the server answers `Missing`. A client latch request answers `Refused` with holder 0, and no latch is recorded; the client asks again later. A commit or release of a live claim is refused too, and the client retries it while the claim lasts. Nothing in Volund caches the null.
- The server matches a changed record to connections when it flushes its changed rows, once per update. A change made while the ID is 0 reaches the client only if the ID is back by that flush, otherwise not then or later. A removal picks its recipients when it is made, so one made while the ID is 0 is not pushed either. A delivery already queued checks the recipient's ID again before it goes, and is dropped if the ID no longer matches. The arrival of the character pushes nothing. A client that caches its record fetches it again after spawning.
- A kill report the server forwards in that window sends no notice to that connection then. The server holds the notice for up to 60 s and sends it if the ID comes back in time, as described below.
- A hold request counts against the connection, as below. A hold's `HoldSnapshot.PayerPlayerId` and its replicated note keep the ID the server read at admission, 0 included, for the hold's whole life.

`Peers.Joined` tracks channel membership on its own, so the ID may or may not be known when it fires. On the server, `Peers.IdentityChanged` (0.7.1) reports a ready connection's identity when it changes. Volund reads each ready connection once a second during its update and raises the event when the identity differs from the last one raised for that connection, so a change shorter than a second can be missed and only the latest identity arrives. A connection raises nothing until a reading has a non-zero `ReportedPlayerId`; from then on every change is raised, including to 0 and back. So the first emission per connection carries a non-zero sampled ID. A 0 means no character that the connection created and owns is currently reporting a non-zero ID: stop work you were doing for them. Usually the player is between characters, but it also happens without a respawn when the character's ownership moves to another connection. While the ID is 0 the event can fire more than once, because the character's key can arrive before its ID; treat every event with ID 0 the same way. The character key (`ReportedCharacter`) can reach the server before the player ID; a change before the connection's first real ID raises nothing. Nothing is raised on a client, at `Left`, or after a connection leaves. A handler added after a connection became ready sees nothing for it until its next change, so when you subscribe, read `TryIdentify` once for each ready connection and take those with a non-zero ID. That read can overlap an emission, so you can see the same identity twice, and a handler that subscribes after a connection's first emission can get a 0 as its first event for it. Make the handler safe to call twice with the same identity:

```csharp
var bound = new Dictionary<PeerConnection, PeerIdentity>();
Peers.IdentityChanged += OnIdentity;
foreach (long peer in Peers.Ready)
    if (Peers.TryConnection(peer, out var connection) && Peers.TryIdentify(connection, out var who)
        && who.ReportedPlayerId != 0)
        OnIdentity(connection, who);

void OnIdentity(PeerConnection connection, PeerIdentity who)
{
    if (bound.TryGetValue(connection, out var last) && last.Equals(who)) return;
    bound[connection] = who;
    if (who.ReportedPlayerId == 0) Pause(connection);
    else Rebind(connection, who);
}
```

Remove a connection's entry at `Peers.Left`.

A mod that uses `IdentityChanged` declares `[BepInDependency(Volund.Api.PluginGuid, "0.7.1")]`. A client cannot see when the server has its character. After spawning or respawning, ask again a bounded number of times, for example every 2 s for 30 s. Treat a null answer as ambiguous: it can mean no record, a refusal, a character the server does not have yet, or a timeout.

A kill notice is routed when the server forwards the report, to the one connection that then reports the contributor's ID. A contributor who is dead at that moment still receives it while the dead character exists, about 10 s after the death. When no single connection reports the ID then, for example after a join or in the respawn window that follows a death, the server holds the notice. Once a second it looks again with the same rule, sends the notice to the one connection it finds, and drops the notice unsent 60 s after the server forwarded the kill. The 60 s bound the hold, measured from the server's forwarding, not the arrival at the client: the report's delay in reaching the server comes before it, and the notice's transport delay and, while the connection's socket is full, up to 5 s of retries come after it. So `Credited` can fire somewhat more than 60 s after the kill, and a contributor whose character is missing for longer than the hold does not receive that notice. A held notice whose connection's socket is full moves to retry before its 60 s end. Each retry has 5 s of its own, so the last one can run past the hold window, and a retry that runs out of its 5 s is dropped. Before each retry the server checks again that the connection is still the one reporting the ID; if not, it sends nothing and holds the notice again while its 60 s last. A connection whose socket has closed counts as reporting no ID, so its notice is held as well and goes to the contributor's next connection within the same 60 s. A connection receives at most one notice per kill, even if it reports a second contributor ID of that kill. The server holds at most 256 notices, one per contributor of a kill, and drops the oldest first. A notice already queued for a connection can still arrive during a later window. If another ready connection reports that same ID (a modified client writing someone else's ID on its own character), that connection receives the notice instead, at once or when it is held. If two ready connections report it, neither does while both do, and a held notice waits until only one does or its 60 s end. `Kills.Reported` on the server is unaffected. Grant anything for a kill from the server's `Reported`, never from a client's `Credited`, which can be lost this way.

- On hold admission, `BodyHoldScope` saves a quota key for the payer, its `ReportedPlayerId`, or the connection's peer ID while that is 0, and puts the ID in the accepted hold frame. `HoldSnapshot.PayerPlayerId` is 0 for a hold admitted without a character. A new request counts every live hold and unsettled receipt whose saved key matches its own key or whose payer connection is its connection, and is refused at four. So holds a connection took under either key count against it under both. The server reads the payer's ID once, at admission. A payer that dies keeps its live holds, and later payer messages match its connection and receipt, not its ID. Slots follow the player across a relog once the new connection's character arrives: then the earlier connection's live holds and its unsettled payment receipts count against it. A receipt keeps its key until the payer settles it or for up to 60 s after its hold ends, so it can outlast the hold's deadline. A hold released early leaves a receipt that can settle before that deadline. Before the character arrives, the new connection pays under its own peer ID, and the earlier holds and receipts do not count against it. A ticket that queries from the new connection moves its live hold onto that connection, where it counts again; a receipt does not move. A hold admitted with player ID 0 keeps its peer key for its whole life, at most 60 s. So one relog to a fresh connection lets a player briefly hold up to four more; each further relog can add four again while the earlier peer-keyed holds and receipts last. Earlier candidates allowed the same on every relog to a dedicated server, where every remote ID read 0. A client reporting another player's ID can fill that player's slots. Further hold requests from that player then get `Aborted` with `Invalid request, occupied body or capacity reached` in their mod. Volund logs nothing for that refusal.
- A client latch records the connection's reported player ID as the holder. In a scope with no binding for that player, the latch can record another player's ID. `LatchAnswer.Holder` for a client latch is the client's claim.
- The first successful grant for a character binds the eligible account used for that write, by subject or by connection. It reflects the client's claim, so a modified client can claim an ID that has no binding yet, as described under [Who can read a character](#who-can-read-a-character). Later grants through a `PeerConnection` require a current connection and check its account against the stored binding.
- Grants by subject to a bound record are refused while another account reports that player's ID, even if the bound account is offline.
- Kill delivery matches contributor IDs to connections using each remote connection's `ReportedPlayerId`. If two ready connections report the same contributing player ID, the server holds that player's notice as it holds one with no matching connection: each second it applies the same rule, neither connection receives the notice while both report the ID, and the one left reporting it receives the notice if that happens before the hold's 60 s end. Volund logs nothing for this.

`ReportedPlatformUser` is Valheim's list ID. Steam supplies the socket ID here. PlayFab takes it from the client. `TryIdentify` and `IsAdmin` return false on clients. The local host has admin rights. Asked by its own numeric peer ID, it answers true only once its player has spawned, so on a dedicated server, which has no local player, that ID answers false. The server answers a client's `AskAdmin` for that client's connection only, and `IsAdmin(connection)` answers for the given connection.

Use `Peers.AskAdmin(answer => ...)` to ask about your own connection. On every role the callback runs from a subsequent Volund update. Calling before negotiation starts a five-second timeout without transmitting a request, even for an admin. A missing or late reply yields null. If Volund unloads while Unity is still running, it delivers pending cancellations as null from a final update. Process exit can end the frame loop before any callback. Enforce privileged operations on the server with `IsAdmin(PeerConnection)`, which checks the game's list ID for the current connection. On PlayFab its answer is only as strong as the game's admin system.

The independent `admin-list-guard` service makes dedicated servers and hosts ignore incoming admin lists. Valheim registers the receiver on both roles, where an incoming snapshot could replace the live list. Clients still accept their server's snapshots. Check `Api.GetStatus(ServiceNames.AdminListGuard)` for this protection independently of channel availability. While the guard is not usable, a server without it may hold a list a client sent it, so every remote peer's admin answer is false: `Peers.IsAdmin(peer)` returns false and the server answers a client's `AskAdmin` with false. The host's own answer stays true. In `NetKit`, set `Server.AdminListGuarded = false` to test that state.

For off-game tests, construct a `Volund.Testing.NetKit`, register handlers with `Server.Open` and `Clients[i].Open` (passing `ChannelOptions` when testing kept sends), and call `Step` to advance time and delivery. By default the server registers first and the client silently misses its first announcement. Configure directional faults with `Link(from, to)`. Before a client sends to another client, wait for `kit.RunUntilKnown(from, to)` (or `from.Knows(to.Peer)`): a client may send to another client only once the server has told it that client joined, a round trip after both are ready on the server. A relay also needs the channel open on the server. A held body's frame in a `NetKit` reports the object's position as its owner sees it, which the kit moves by the velocity each step writes, so a test can check that a body reaches a point. `BodyKit.AddContact(point, normal)` reports a contact in a creature's next frame, as a collision does in a game; an item's frame never reports contacts, here or in a game. A `BodyKit` made on its own starts at the origin; set `Integrate` to move it by the written velocity. By default `Link(Server, client).QueuedBytes` stays fixed at whatever the test sets. To model world sync on a joining client, set `NetKitOptions.JoinSyncBytes`, or call `Link(Server, client).StartSyncRefill(backlogBytes, bytesPerSecond)` mid-test. `NetKitOptions.SyncRefill` picks the rule:
- `SyncRefillMode.Game`, the default, follows the game as the queue section above describes. World sync checks each peer once per send cycle, sends only at or below 8,192 bytes, and bytes leave the queue when acknowledged. Server-to-client frames arrive no earlier than they would leave the socket plus half a round trip.
- `SyncRefillMode.Instant` refills the queue to 10,240 bytes the instant it reaches 8,192 and drains it with no acknowledgement delay. No server-to-client frame finds room until the whole sync has drained. This is harsher than the game.

**Moving kit tests to the game mode.** Before 0.7.0 the kit refilled world sync the way `SyncRefillMode.Instant` still does, and the default is now `Game`. A test written against the earlier timing can fail in three ways, and each matches the game:
- A client-to-client send right after the clients join returns `NoPeerSupport`. A client learns that another client joined from the server, a round trip after both are ready there. Wait for that client in the sending machine's `Joined` event, in tests as in product code, not for `Ready` on the server.
- A sync backlog from `StartSyncRefill` or `JoinSyncBytes` no longer holds replies back. The queue drains between the sync's checks, and a reply retried each update gets through, as it does in a game. To hold a link closed, set its `DrainBytesPerSecond` to 0 and its `QueuedBytes` to 10,240, then set `QueuedBytes` back to release it.
- A send just after `StartSyncRefill` or a join is accepted. The sync sends its first package at its next check of that peer, so until then the queue holds only what it held before. Wait for the queue, backlog or object data you need (`QueuedBytes`, `SyncBacklogBytes`, `RunUntilServerHas`, or the joining client's own view), not for a number of steps.

A test about timing should wait as above. A test that is not about timing can set `SyncRefill = SyncRefillMode.Instant` and keep its old behaviour; run the timing-sensitive tests in both modes.

Run your tests in both modes. The game mode gives the timing a player can expect. The instant mode finds code that assumes a send goes through. The figures are `QueueDrainBytesPerSecond` (the send rate, 153,600), `RoundTripSeconds` (0.1), `RoundTripJitterSeconds` (0.02), `SyncFrameSeconds` (0.02; step the kit by it), `SyncPeers` (default: the connected clients), `SyncObjectBytes` (300), `JoinRoutedBytes` (0) and `LibraryUpdatesFirst` (false: the sync's check runs first in a frame). The defaults are a small test world. For a join into a large base, try 1 to 3 MB of `JoinSyncBytes` and 0.1 to 1 MB of `JoinRoutedBytes`; both are estimates. `SyncChecks` and `SyncPackages` on a link count the sync's checks and packages. Inspect `Server.QueueRefusals`, `Server.KeptDrops` and `Server.KeptSent` (with `LibraryKeptDrops` and `LibraryKeptSent`, the library's part) alongside `RateDrops` and `RelayDrops`. In the game mode the kit runs the server's flush before each sync check, as the game does, wherever the link has a send rate; with a fixed queue it leaves kept frames to the library's update. Each `KitTrace` records time, kind, endpoints and data. The same seed and script reproduce the trace. Identity and admin-list fixtures supply the inputs to the production protocol.

A `NetKit` client's player ID reaches the server with its character, `CharacterDelay` seconds after it joins or respawns. The delay is 0.1 s by default and may be infinite, and the character waits while the client's link to the server is held or disconnected. Until it arrives the server identifies the client with player ID 0. Wait with `RunUntilServerHasCharacter(client)` or `RunUntilServerHasCharacters()` before work that needs the ID. `Respawn(client)`, or setting `ReportedPlayerId` on a connected client, starts a new character. The old one's removal also travels on the client's link to the server, so while that link is held the server keeps the old ID. `ServerCharacterPlayerId` is the ID the server has. `SendPlayerIdCall(id)` sends the game's `PlayerID` call, which no 1.0.32 client sends. The server ignores it, as Volund does in the game. Use `Relog(client, peerId)` to exercise ID reuse. `RestartServer()` assigns the server a new peer ID, drops kept frames with `SessionEnded` as a restarting server does, discards its registrations and reconnects online clients. When `ServerStarted` runs, persistent records have their load-time keys, old instances are gone and the server clock has cleared its previous readings. Register fresh channels, request handlers, clock subscriptions and sleep limits there before clients rejoin. On the next clock update, the old clock subscribers receive the loss of readiness and the new subscribers receive readiness once the schedule inputs are available. The new session starts from the fixture’s world time and configured day length.

### Requests to a body owner

Use `OwnerRequests.Handle(source, handler)` on each machine that can own the body. Pass the same source to `OwnerRequests.Send(source, target, payload, timeoutSeconds, answered, ended)`. The plugin GUID and local name identify a handler regardless of priority. Each part allows up to 512 UTF-8 bytes. Keep the registration until plugin unload. Get the target with `Peers.KeyOf` and discard its key on leaving the world.

Registration takes effect immediately, including inside callbacks. A duplicate source throws. The handler receives the loaded `Character` or `ItemDrop` and its own copy of the payload. It returns `OwnerVerdict.Admit(reply)` or `OwnerVerdict.Refuse(reason)`. Payloads, replies and UTF-8 reasons each allow up to 512 bytes.

The server stamps remote requests with its current connection identity. For local dispatch, the client uses the latest identity snapshot it received from the server. The server refreshes changed fields and retries unacknowledged snapshots once per second. A changed character can take time to reach the client. Both paths use the field sources described under Identity and admin checks. For a host, player ID comes from the owned character record and the character key comes from the local network session. The dedicated server has neither. A server-originated request has empty platform fields and backend `Other`.

**Who is asking.** A handler identifies the requester by `request.From`. The server stamps it from the connection the request arrived on, so a requester cannot put another connection's identity there: the peer ID and, on Steam, the socket-bound `PlatformUser` are the server's own view of that connection, and `ReportedPlayerId` and `ReportedCharacter` are what that client last reported to the server, relayed unchanged. `request.Connection` is the requester's live connection where the owner can know it: on the server or host, the connection the request arrived on, or the host's own for its local requests. A client owner has no connection of its own to another client, so there `Connection` is the default and `From` is all it has.

A locally owned target takes the local path on an update after submission, once the connection identity is available. The request sends no frames on that path. Other requests go through the server, which chooses a destination using its copy of the ZDO. The destination checks its own copy and loaded instance. A dedicated server can own a record. Only a host or client can handle a loaded body.

**An ownership view can stay stale indefinitely on any machine.** Even after admission, the server may already see another owner. Use a body claim for each effect. Queue claim acquisition from the handler, then check the incarnation and ownership again when the queued work runs. A claim ends when its machine observes ownership loss or unload. The successor needs its own claim. Call `OwnerRequests.NotifyEnded(request, reason)` after admission, from the claim’s end callback or on failed acquisition. Calling it inside the admitting handler has no effect.

Supply a non-null `answered` callback. Each ticket receives one final answer while the frame loop is running. Submission never invokes a handler or an answer callback, including another ticket’s callback.

| Answer | Meaning |
| --- | --- |
| `Admitted` | The owner accepted. `OwnerSeen` names the answering peer. The reply is the handler’s application data. |
| `Refused` | The answering owner declined. Its reason can be the consumer’s reason, `NoHandler`, `Handler failed` (including an invalid reply), or `Duplicate or full request window`. After `Handler failed` the handler may already have done part of the work. |
| `OwnerChanged` | The answering machine saw no eligible loaded body. `OwnerSeen` is the owner it saw, possibly the requester or zero for an unowned or missing record. If the operation is still wanted, choose a delay and submit a fresh request. |
| `NoAnswer` | The original deadline expired, including during congestion, packet loss or a wait for identity. An effect can have started and its reply been lost. |
| `Unavailable` | The request was invalid or cancelled, the service or requester disconnected, a required peer lacked compatible Volund, or the server could not supply the requester’s identity. If the request had already been sent, the owner may have done the work. |
| `OwnerLeft` | The resolved owner had left, its socket had closed or its connection was replaced before completion. The owner may have done the work and its answer been lost with the connection. `OwnerSeen` names that owner. |
| `RateLimited` | The requester or the server’s per-requester admission limit refused a start. |
| `Ended` | A separate best-effort notification for an admitted request. `OwnerSeen` names the admitted owner. The reason comes from the effect. |
| `ListenerEnded` | The router stopped listening. The reason identifies owner departure, a local disconnect, expiry or eviction as described below. |

After `NoAnswer`, `Unavailable` or `OwnerLeft`, a requester that gives a cost back or asks again can pay or act twice, and a new `Send` has a new ID, so the owner's duplicate window does not catch the repeat. Put an ID of your own into the payload so that your handler can refuse a repeat, or have the server look for the event in its own record before anything is given back, for example with `TryRead(connection, grantId, out view, out alreadyApplied)` when the event ends in a grant.

`answer.Connection` identifies the connection that checked the body or sent the effect’s end notice. Every final that an owner's machine answered (`Admitted`, `Refused`, and `OwnerChanged` from its body check) carries it, on a host and on a dedicated server, including a final the host answers for its own body and one a machine answers for itself. Compare handles from the same requester to distinguish two logins with the same peer ID. On `OwnerChanged`, that connection can differ from `OwnerSeen`. The handle is empty for a router-generated result (`NoAnswer`, `RateLimited`, `OwnerLeft`, an `Unavailable` the router decided, or the server's `OwnerChanged` for an unowned record) or when the requester can no longer match a delayed reply to the original login.

Anyone who can name a key may learn its owner from an answer. A positive timeout of up to ten seconds starts at submission on the requester’s monotonic clock. Round trips constrain each machine’s remaining budget independently of clock origin. After `OwnerChanged` the server waits for its view to change, or for half a second (at most one third of the remaining budget), before retrying. It makes at most two re-forwards, each with a fresh token. The owner’s challenge ties execution to a specific offer.

The requester and server each admit at most eight outstanding requests and twenty starts per requesting connection per trailing second. The server also limits each destination to eight active routes and twenty forwards per trailing second. Waiting callers with the fewest recent grants get the next slots, oldest waiting request first on ties. A full socket queue waits for room until the original deadline. Each destination has room for 256 retained frames, including up to eight queued overload notices. The server keeps duplicate IDs separately per requester. The owner remembers handled IDs and execution tokens for ten seconds, with room for 4,096 in each window.

An optional `ended` listener lasts sixty seconds after admission. The router reports `OwnerLeft` when the owner’s connection disappears, `Disconnected` on local session or service loss, and `ListenerExpired` at expiry. At 64 listeners the next admission ends the oldest with `Untracked`. These reasons end the listener. Only the effect’s own notification reports what happened to its claim. `ticket.Cancel()` releases the listener silently. Canceling before the final answer delivers `Unavailable`. Work already dispatched may still run.

In `NetKit`, `Spawn` seeds the creator’s record and loads the creator’s body if that machine simulates it. As in the game, a record a client spawns reaches the server through object sync, after any frame that client already sent on its link; call `RunUntilServerHas(record)` before work that needs the server to know it. A record the server spawns is there at once. Other machines receive the record through their directional link when they are inside its sync area. Before a client claims a record, place its reference position in range and advance the kit until `record.PositionSeenBy(client)` has a value. `Load` and `Unload` control the local instance independently of record delivery. Use `record.OwnerSeenBy(machine)` for machine-local decisions. `record.Owner` records the fixture’s last explicit or sweep assignment.

`Handoff(record, to)` models a claim by the new owner. The overload with `changedOn` models a relinquish or a server assignment. Each hop waits `OwnerSyncDelay` (0.1 seconds by default), then uses the directional link. Set the delay to positive infinity before the change to freeze delivery. An out-of-range client keeps its last copy until it returns, even if that copy names itself as owner. Each kit step selects ordinary updates by each client’s reference sector and near simulation distance. Game-specific force sends and packet packing are outside this model. Distant prefabs also qualify in the far ring when fewer than ten near records await sync. Use `SyncNearDistance` and `SyncClassicDistance` for a peer with different settings.

The fixture’s `record.Position` and `record.Data` expose the server’s world state. For a change that other machines must learn through sync, use `SetPosition(record, writer, position)` or `SetData(record, writer, key, bytes)` on the writer’s locally owned copy. Read it with `PositionSeenBy` or `DataSeenBy`. A moving `KitInstance.Motion` claim also publishes position changes. With unchanged or older data, only a newer owner revision changes the receiver’s owner. Newer data supplies the position and owner, even when its owner revision is older. Each `SetData` publishes a fresh byte array for its key and leaves the server's arrays for the other keys in place, as the game does, so only the data revision shows that the object changed. `RemoveData` erases a field locally and marks an owned record dirty. Both game builds keep previously received byte fields that a later packet omits. An observer can use `RemoveData` for local cleanup. A moving former owner can therefore put itself back in the server’s record after a sweep. Recheck the current connection and loaded body before resuming an effect. The dual-drive monitor checks actual claim writes on each machine.

Enable `SweepOwnership` to run the game’s ordered sweep. Fixtures with clients default to a dedicated server. Set `DedicatedServer = false` for a host. Restart numbers persistent records from (1, 1) and clears owners and instances. An old key can name a different record after a restart. `SaveWorld` snapshots every persistent record as the server holds it, and `RestartServer` saves before it restarts. `CrashServer` reopens the last completed save. `RestoreBackup` reopens the selected snapshot, including ordinary records, server records and global keys. Each save also holds the world clock, as the game's does, so a crash or a restore steps world time back to that save's time and anything measured in world time (credit expiry, hold deadlines, schedules) sees the backward step; `RestartServer` saves first and continues.

## Scheduling by world time

Read `WorldClock` on the game thread. Every numeric property is nullable. Check `WorldClock.Ready` before computing a schedule and use `ReadyChanged` to start or suspend work as readiness changes. Clear cached world identity and schedule state when readiness is lost. A seed or UID of zero can be a real value.

| Property | Source and first valid reading |
| --- | --- |
| `Seed`, `WorldUid` | On a client, the server's peer-info message supplies the world seed and UID. Volund reads these fields once the game reports a connected, ready server peer. Disconnecting clears them. This works with a vanilla server and independently of the peer channel. On a host or dedicated server, Volund reads the world after the saved clock finishes loading successfully. |
| `RawNow` | Game world time in seconds. Client peer info supplies the initial time. The game advances it locally and accepts later server corrections. A non-finite reading clears both time properties and readiness until the next finite sample. |
| `Now` | Starts at the first valid raw reading of each session. A backward correction holds the published time until raw time catches up. If the lead reaches five seconds, even over several corrections, the clock accepts the rollback and reports it. A forward step greater than five seconds also raises a jump. |
| `DayLength` | Seconds per day from the local environment instance, read live. This value can arrive before or after peer info and remains readable while that instance exists. The peer-info message carries no day length. Read it on every schedule calculation. A scene or mod can change it while readiness stays true, and peers can have different local values. |
| `Ready` | Time, seed and UID are available and the live day length is positive. Consumers can inspect each value's `HasValue` separately. |

`Jumped` delivers a tuple with the previous published `Old` time and corrected `New` time. The forward threshold compares successive raw readings. Volund queues changes in observation order and delivers events from its update. Reading a property never dispatches handlers. A hold can make `Old` differ from the previous raw reading. Valheim sends net time about every two seconds and sets no bound on the correction size. Five seconds is Volund's threshold. The first sample of a new session establishes a starting point without raising a jump.

```csharp
if (!WorldClock.Ready) return;
long day = (long)Math.Floor(WorldClock.Now.Value / WorldClock.DayLength.Value);
ulong slot = Volund.Contracts.Schedule.Slot(WorldClock.Seed.Value, "example.weather", day);
```

The same seed, key and index produce the same slot everywhere. Volund hashes the four-byte seed, the exact UTF-16 code units of the key, and the eight-byte index with 64-bit FNV-1a, then applies MurmurHash3's `fmix64` finalizer. Each integer uses its least significant byte first. Signed inputs use two's complement. The empty key is valid. Null throws `ArgumentNullException`. Case, whitespace and individual surrogate code units count.

Use any bits and any positive modulus. For example, `slot % n` selects one of `n` choices. Mapping 2⁶⁴ values this way gives some residues one extra input when `n` does not divide 2⁶⁴. For a fraction in [0, 1), use `(slot >> 11) * (1.0 / 9007199254740992.0)`.

Decide world-wide consequences on the server. Between ordinary corrections a client estimates time locally, and `Now` can lead its own `RawNow` by less than five seconds. Network latency, stalls and loading can make clients cross an index boundary at different moments. Valheim sets no absolute bound on their difference.

During sleep the server walks toward morning in small steps. With ordinary day lengths those steps usually produce zero server jumps. A client continues ticking at normal speed between server samples, then can jump tens or hundreds of seconds at once. It can trail by minutes of world time during the two-second send interval plus delivery time. A loading client can also jump when its next sample arrives. On each update compare the current index with the last one handled. Process every intervening index in order where catch-up matters. Track completed indices per world if an effect must happen once across a rollback. Client `Jumped` events alone cannot enumerate the slots.

`SleepSkip.Active` reads the server's actual skip flag. On a client it reads the local player's sleeping flag, which the game updates on receipt of the bed sleep start and stop messages. A transition from true to false marks the locally observed end. The property is null when its source is absent or its binding failed the self-check. A missing skip-flag binding degrades `world-clock`. Time, identity and sleep limits stay usable. The console `sleep` command sends no bed messages, and a late join can miss the start. Use clock samples for catch-up even when the client flag is false.

`SleepSkip.Limit(source, now => latest)` registers a callback until its handle is disposed. Only the server or host runs it. A server without Volund applies no limits, even when a Volund client is ready and has registered its own limit. `Peers.Ready` tells a client whether the server announced a matching channel protocol. A server with a different version can still apply limits registered by its own mods. Every callback sees the same raw skip-start time and returns an absolute target in world seconds. Return null to abstain. Volund visits sources in rank order and takes the earliest finite bound or the target its postfix sees, whichever is earlier. If a library callback starts the skip, limits run when the callback returns, before the next skip step. Volund logs an application failure or a throwing limit. It removes a throwing limit. A duplicate source logs a warning and leaves the first registration in place.

A bound at or before the start ends a forward skip at the start time on the next skip step. After bed sleep, the ordinary wake message takes players out of bed and grants rested even at night. The next bed skip requires everyone in bed again and at least ten game seconds since the last sleep. The game keeps its original skip speed, so shorter skips finish sooner.

The last-priority postfix covers beds and the server's `sleep` command. Harmony also runs it when a prefix skips the original method, using the stored target. Outside a library callback, a later postfix can still raise the target. When a callback starts the skip, all postfixes finish before Volund applies the deferred limits. If a limit shortens the target Volund observed, the deferred write caps a later postfix’s increase and preserves any lower target it wrote. The `skiptime` command and direct clock writes bypass sleep limits.

In `NetKit`, give each machine a day length with `Clock.SetEnvironment(secondsPerDay)`. Step once for native peer info. The kit advances server time on each step even with zero clients. An empty dedicated game server pauses its clock. `Clock.RawNow` on each client advances between server time samples, sent every two seconds with the configured link delay and jitter. Set `ClockOffset` to test a boundary or correction. Use `StartSleepSkip(target)` and step frames to test server progress and client catch-up. Pass `fromBed: false` to model a console skip. `Server.Clock.SkipTarget(target)` evaluates limits alone. If called inside a callback, its immediate return is the pending target. Read `LastSkipTarget` after the callback returns for the result. `Clock.Update()` delivers queued events without advancing the fixture.

## Saving character progress in a world

Register the same scope on the host or dedicated server and on each participating client. Keep the plugin GUID and scope name stable, because they select the records. Records and latches whose scope is not registered in a session are kept and saved unchanged. Priority has no effect on storage. Registering a source that is already open on that machine throws `ArgumentException`. Dispose the old registration first. A plugin GUID or scope name that is not well-formed text, such as one with an unpaired surrogate, also throws `ArgumentException`.

```csharp
var progress = ServerRecords.Register(new Source("example.progress", "completions"));
var reports = Channels.Open(new Source("example.progress", "reports"), 16, OnReport);

byte[] Increment(RecordView before)
{
    int count = before.Bytes.Length == 0 ? 0 : BitConverter.ToInt32(before.Bytes, 0);
    return BitConverter.GetBytes(checked(count + 1));
}

// Server side. A client, or the host's own player through its loopback, reports an achievement with its event ID.
void OnReport(ChannelMessage message)
{
    if (!Peers.IsServer || message.Payload.Length != 16 || !ServerAdmits(message)) return;
    progress.TryApply(message.Connection, new Guid(message.Payload), Increment);
}

// Server code that already knows the character, including single player or the host's own character.
RecordWrite Award(long playerId, Guid eventId) =>
    progress.TryApply(RecordSubject.Character(playerId), eventId, Increment);
```

`message.Connection` names the connection the server received the report on. On a host, the host player's own report arrives through the loopback with a local connection handle, and the connection overload accepts it for the host's character. A default or stale handle gets `Refused` and the callback does not run. `ServerAdmits` stands for your own check that the event really happened. A record is only as trustworthy as that check.

Give each achievement event an ID when you create it, and retry the same event with that ID. `AlreadyApplied` means the server committed that grant earlier and did not run the callback again. Each record remembers its last 1024 successful grant IDs across saves. A retry after 1024 newer grants runs again, so keep a sequence number or checkpoint in your payload if older retries are possible. Return the whole new payload from the callback. A thrown callback, an oversized payload or a refused binding leaves the revision and grant history unchanged. External effects inside the callback have their own lifetime.

`TryRead` sees a grant at once on the server. Each scope holds up to 4096 subjects, its world record included. A full scope refuses every first write. The first time, the server logs one warning with the scope's name and its plugin GUID, and not again until the scope is disposed and registered anew. `Remove` makes room. A mod that gives a first record on nothing but a client's word lets one modified client use up all places by reporting one player ID after another, so give first records only for something the server has seen, or count them for each connection in your own code. Each record allows up to 16,384 bytes of mod data. Set `RecordOptions.MaxBytes` for a smaller limit. Use `RecordSubject.World` for shared progress.

Call `Remove(subject)` on the server to delete a record. It returns true when it removes one. Removal clears the binding and grant history, frees a subject slot immediately and leaves latches in place. The next first write starts at revision 1 and binds the character anew. Grant IDs used before removal can apply again. To reset the bytes while keeping the binding and replay protection, apply an ordinary grant that returns the starting bytes.

A world save includes every grant and removal made before Volund's save-start handler ran. The save removes the deleted record's world object. A change from a later `WorldSaveStarted` subscriber waits for the next save. Failed or overlapping saves have the same limits as other world objects. An orderly shutdown saves the world. A crash before the removal is saved brings back the last saved record. Restoring an earlier backup brings it back with its progress, grant history and binding. Committed latches roll back with the world too. Copying the world to another server carries them along.

### Who can read a character

The first successful grant binds that scope's character record to the connected platform account reporting its player ID. The subject overload refuses a first write with no account reporting that character. An account whose socket has closed no longer counts as connected, so either overload refuses a first write through it. An existing binding allows a subject grant while the character is offline, and a connected account reporting that character which differs from the binding blocks the grant. The connection overload pins the grant to that connection generation. Clients report their own player IDs, and every player can see the others'. Rebind with an administrator command if the wrong account got there first.

Player IDs are reported, not authority. The server reads one from the character the connection created and owns, and both the ID and the ownership come from clients. Since 0.7.1 a character one client took over from another through replicated ownership gives 0: the game creates every object a client spawns under that client's own session ID, so a connection's own character is the one it created. So a modified client can report a player ID whose record has no binding yet, and if the first successful grant for that character goes through its connection, or by subject while it is the only connected account reporting that ID, its account gets the binding. Reporting first reserves nothing on its own, and a subject grant is refused while different accounts report the ID. Bindings already made are protected: another account reporting that ID is refused, with the Steam and crossplay limits below. Records by player suit small cooperative servers where players trust each other's clients.

What the binding is worth depends on the backend:
- On Steam, the account ID comes from the socket. After the first grant, another Steam account cannot read, receive grants for or latch as that character by reporting its player ID. Valheim starts its ticket check before admission but can admit the connection before Steam confirms the ticket.
- On crossplay (PlayFab), Volund has no socket-bound ID and uses the account ID the client sends, the same one Valheim uses for its own admin list. That ID and the player ID are visible to other players. A modified client that sends both can read the record and receive grants as that character. The binding there only keeps honest clients apart.
- On other sockets Volund uses the socket's host name, which for an address-based socket is the client's address. The binding then changes whenever the address changes.
- On a host, the host's character is bound to the local platform account. A Steam account is spelled the way a Steam socket reports it, without the `Steam_` prefix.

A refused binding gets `Refused` or a null read. Each scope logs at most one binding warning per ten seconds, however often a client tries. An administrator who has verified ownership can call `scope.Rebind(playerId, newPlatformUser)` on the server. It changes who may receive future snapshots and grants. With the next Volund update, or later while the connection's queue is full, every connected client that reports the character with the new account gets the record through `OwnChanged`, with its revision unchanged. Of several rebinds before that update only the last counts. The old account gets nothing, and nothing is kept for later: a client that joins afterwards calls `RequestOwn`. Bytes already delivered stay with their recipient. A backend change can change the spelling of an account ID. A platform ID that is not well-formed text makes `Rebind` return false and change nothing. Gate any command that calls `Rebind`.

`TryRead(subject)` finds a record by player ID alone and does not check the account. If you decide from one scope and write into another, a second scope that is still unbound binds whoever writes first. Decide with `TryRead(connection, out view)` on the scope you read from. To ask whether a connection passes a record's account check, read with the connection; do not make a write whose change returns nothing. `TryRead(connection, out view)` returns true only when the connection reports a character whose record in that scope is bound to the connection's account, the account check the connection grant makes, and it is as strong as that check on each backend above. A true read does not promise the grant's outcome: the grant can still be refused, for example on a record already at the highest revision. No record reads false. The read writes nothing and logs no warning of its own, not even the binding warning a refused grant logs. A fault in the game's identity lookup is handled as it is for the connection grant: for a remote connection, as for any peer-channel call. A `Rebind`, a `Remove` or a first write can change the answer, so read in the same update as the write it guards, or inside that write's callback. To ask whether a grant was already applied without writing, read with `TryRead(connection, grantId, out view, out alreadyApplied)`: it answers under the same conditions, and `alreadyApplied` is true exactly when the connection grant with that ID and a non-null change would return `AlreadyApplied` in the same update, which covers only the record's last 1024 grants and does not hold inside a change callback of the same scope, where every grant is refused.

Clients call `RequestOwn` for their current character. `OwnChanged` delivers the latest revision after a change, coalescing writes within one server update. When the server removes a character record, it queues one `OwnChanged` with `Exists == false`, revision 0 and empty bytes for each current connection that reports that character with the account the record was bound to. The notice is lost if that connection, its character or its account changes before it is sent, if the send fails other than for the rate limit, or if the client has already received a newer update. A later record is delivered as new, starting at revision 1. Existing records have `Exists == true`, including those whose payload is empty.

`RequestWorld` reads the world record when the server registered the scope with `WorldRecordPublic = true`. After world-record removal, `TryRead` returns false and public `RequestWorld` calls return null. `OwnChanged` is for character records. Each snapshot carries its own copy of the bytes, the subject, revision, world UID and server session. Discard cached views on leaving the world. A read returns null for a missing record, a refusal, a disconnect or a five-second timeout. Ask again after a lost update. When a request fails at once (no server, 128 requests already pending, or an invalid latch key), its callback runs before the request method returns.

### World latches and protected keys

Call `TryLatch(key, holderPlayerId)` on the server when the server decides who qualifies. Act only on `Latched`. Later callers get `AlreadyLatched` and the first holder. Latches are permanent for the world. There is no removal operation. A latch is written to the world at the next save, so a crash or a restart without a save loses the latches made since the last save, and restoring an earlier backup rolls back those made after it. Keys are well-formed text of 1 to 64 UTF-8 bytes and compare case-sensitively. A key with an unpaired surrogate gets `Refused`. Each scope holds at most 4096 latches, server and client latches together. At the bound every new latch and claim gets `Refused`, and the server logs one such warning for the scope's latches. Latches cannot be removed, so nothing makes room.

Clients can latch only what the server's registration allows. List exact keys in `RecordOptions.ClientLatchKeys` or key prefixes in `RecordOptions.ClientLatchPrefixes`, each well-formed text of 1 to 64 UTF-8 bytes and case-sensitive. Any other entry makes registration throw `ArgumentException`. Both lists are empty by default, so clients can latch nothing. The scope copies both lists at registration. A client's latch is that client's own decision. Volund records the connection's reported player ID as the holder and checks only its binding. A prefix lets clients spend the scope's whole latch budget, so put client prefixes in a scope of their own if the server also needs latches.

A client calls `RequestLatch(key, 0, answered)` to latch at once. A finite positive duration asks for a temporary claim instead. The server caps it at 60 seconds. A `Claimed` or `Busy` answer carries `RemainingSeconds`: the time the claim had left when the server answered, at most 60. It is a duration on no particular clock, and world time jumps (a sleep skip, a server time change) do not move it. Count it from the moment the answer arrived: the claim ends no later than that, and earlier by the delivery delay. Finish preparation and call `CommitLatch` well before it runs out, or `ReleaseLatch` to let someone else go. `ReleaseLatch` on a key that another connection has claimed answers `Busy` with the claimant's player ID and the time left, whether or not the scope is full. Do not add it to world time or compare it with another machine's clock. Expiry, disconnect and a server restart end a claim. One connection holds at most 16 claims across all scopes. A claim on a key gives other callers `Busy`, the server's `TryLatch` included. Once the server's `TryLatch` has met `Busy` on a key, the key is reserved for the server until the blocking claim ends plus 60 seconds. While the blocking claim lasts it can still commit if the scope holds fewer than its 4,096 latches (a commit to a full scope answers `Refused` and the claim stays live), and other requests for the key get `Busy` with the claimant's player ID. Once the claim has ended without committing (expired, released or its client gone), other client claims and latches on the key get `Busy` with holder 0, never `Claimed`, and the server's next `TryLatch` takes the key. A release or disconnect shortens the reservation to at most 60 seconds from that moment. If the claim commits, later requests get `AlreadyLatched`. So a client is never told `Claimed` for a key the server then takes, and a client re-claiming at each expiry cannot hold the server off. If the server makes no `TryLatch` within the reservation, it lapses and nothing remains: client claims are then admitted under the usual checks. A world change or server restart drops reservations together with claims. An unanswered commit can still have succeeded. Latching and an external effect such as spawning an object are separate operations.

Use `WorldKeys.Protect(source, "example.")` on the server to drop incoming set and remove requests for keys with that prefix. Matching ignores case, including for keys that carry a value after a space. A key that the game reads as one of its own modifiers, such as `35`, ` teleportall` or `noportals,eventrate` for `teleportall`, is judged by that modifier's name too. The game's modifiers are the names in its `GlobalKeys` list, boss defeats included. Any other key is judged by its text alone, and so is every key in the testing kit. Server changes still work, and on a host so do the host player's own changes. Protected keys are still sent to every client. On a dedicated server, the client that owns a boss usually sets its defeat key, so protecting a vanilla boss prefix blocks normal progress. Dispose the registration to release its prefix.

### How records are stored

Volund registers an empty network prefab and keeps one object per record or latch in zone (255,255), at (16320, 0, 16320). That zone is inside the saved grid and far beyond the playable world, so no player's active area reaches it in an unmodified world. A load assigns fresh object IDs and clears ownership. The server finds its objects by prefab, position, scope and subject or latch key, and takes ownership again. During play it serves records from memory.

At the start of every world save, the server checks every live object. It removes every object with the record prefab that it did not write, wherever it is, and every other object positioned in zone (255,255). It takes the objects out of the sector list that actually holds them and marks those chunks for saving. A forged record therefore never reaches the next load, even when a client has listed it under another sector. If a mod enlarges the world past about 16 km, anything built in that zone disappears at the next save. The check costs about 27 ns per live object on .NET 10 on a development machine, which is about 27 ms per million objects. Valheim's runtime is slower.

The server then rewrites only the objects that need it. It encodes a record again only after a grant or a rebind changed it, or after another mod edited its stored bytes in place. An unchanged object is rewritten only if something touched it: a peer's data, an ownership change, a move, a cleared persistent flag, a changed sector list or an in-place edit of its stored bytes. Untouched objects stay in the previous snapshot of their chunk. At the bounds of one scope (4096 records of 16 KB with full grant histories), an unchanged save compares 128 MB and writes nothing. That took 22 ms on .NET 10 on a development machine. A save after every record changed encodes and writes 128 MB, which took 82 ms there. The server keeps each payload and grant history in memory, and the world object holds the encoded copy, so that scope takes about 256 MB.

The game saves the world by chunk and writes no chunk left without objects, even one that changed; the next load reads that chunk's last file again. Zone (255,255) holds nothing but record objects, so removing the last record there would come back after a restart. Volund therefore keeps one more object in that zone, a keeper with no record in it, created at the first save and never removed. It is not a record: it never appears in `Subjects`, counts against no limit, and is never reported as set aside. A second keeper found at load is removed at the next save. Changing a record never had this problem; only removing the last one did. Worlds saved by pre-release builds before the keeper existed load as before, and gain the keeper at their first save. If such a build lost the removal of a world's last record, that record is back as it was last saved; remove it again. Without Volund, the keeper is an object of an unregistered prefab outside the playable world, like the record objects: the game keeps it in the save and never builds it.

On opening a world, Volund reads the record vehicles in the storage sector's list and sets aside any it cannot use: undecodable bytes, an inconsistent grant history, a binding that does not match its subject, a vehicle off the storage point or not persistent, or a record beyond the scope's limit. It neither reads nor reports record vehicles outside that list. The next save removes them, and any other object in the storage zone that the store does not own. Two readable copies of one subject can only come from a save made while Volund's protection was off or after a fault (see the end of this section). In such a save a modified client could already change the record, by editing the original or by deleting it and planting a replacement, so a copy proves nothing either way. Volund keeps the copy with the highest revision. When several copies share that revision, it keeps one if they are identical and uses none if they differ, so that subject then has no record. Copies of a latch keep their holder when they agree, and none is used when they don't. The order in which the world lists the copies never changes the result.

Volund logs one line for each subject that had copies, naming the subject, the number of copies and what it kept. It then logs each set-aside object once, within the load's limits, with the reason, scope, player ID, latch key and its bytes in base64, so that a server owner can copy a record back by hand. Extra or unusable keeper objects get no line; the next save removes them. There is no restore command. One object's line carries at most 65,536 bytes of the object. One world load writes at most 1,000 lines and 1,048,576 characters of message text, counting every line with its fixed text but not the logger's own prefix, and every line is printable ASCII. A line that a limit shortened says which limit, and a last line counts the lines the load limit left out. Every sound record in every scope stays available, and the next save removes the set-aside objects. Records in an older or unprotected save carry no proof of origin. Restore a known-good backup if their contents are in doubt.

### Replication

Distance cannot keep records private because clients report their own reference positions. The server leaves record objects out of every object send to a peer: initial, periodic, distant and forced sends, sector invalidations, its own destroy notices and routed calls, and links to a record object inside an ordinary object's data. A routed call that a peer sends is forwarded unchanged, also when it comes back to the same peer, so it never shows which IDs are records. Volund refuses a peer's data and sector invalidation for a known record object, but a client that guesses the ID can still destroy it with a routed call. The server reads from memory and, while its save repair works (see the end of this section), re-creates the object at the next save. A client that overwrites an object and then watches for later updates of it can tell that it was a record object, because a record object never comes back. It gains nothing from that. IDs of replaced record objects stay hidden until the world session ends, so a client that keeps destroying them grows that list by one entry each.

Check `Api.GetStatus(ServiceNames.ServerRecords)` after a game update. If the filters cannot install, Volund logs a warning, creates no record objects and does not register the prefab. Objects already in the save become ordinary game objects. Any client that reports a position near zone (255,255) receives them, with every character's player ID, bound account ID, grant IDs and payload, and any client can change or destroy them. A dedicated server destroys one that is moved into its own active area, because the prefab is unknown. Removing Volund from the server has the same effect. Volund does not clear these objects, because the next save would then overwrite the only copy. Keep a backup before upgrading, and keep remote players off that world until protection is available again.

If one of Volund's filters throws after installation, the server drops the affected packet, link, notice or routed call and never falls back to sending it. That peer's world data for that frame is skipped. The records API becomes unavailable. A fault at world load or during a save has the same effect. On a host, a fault in an earlier world carries over to every world loaded later in the same process. Until the server restarts:
- What still holds: the filters keep every record object the server knows off the wire, and keep peers' data off those objects. No client reads or edits a genuine record.
- What does not hold: the open world keeps its save-time repair, which removes foreign record objects and re-creates deleted ones, only until a save fails, and a world loaded after the fault gets none. Without that repair, a modified client can destroy a genuine record object by ID, and the next save drops that record. It can plant a forged record object in zone (255,255), and the next save keeps it. After a restart Volund reads such a forgery as genuine, and a forged copy with a higher revision wins over the genuine one.

A restart ends this state. From then on Volund indexes, sweeps and repairs again. It does not undo what a client did while the service was faulted. If you cannot rule that out, restore a backup taken before the fault. Volund has no recovery mechanism of its own for this state.

## Holding a body owned by another machine

Register a `BodyHoldRules` subclass with `BodyHolds.Register(source, rules)` on the server and every client that uses the power. Keep the returned `BodyHoldScope`. Get the target's session-local key with `Peers.KeyOf`. A hold can drive an eligible locally simulated creature or loose item. A dedicated server can coordinate a hold and can act as its requester.

1. The requester calls `scope.Request(target, payload, seconds, tryPay, refund, outcome)`. Keep the returned ticket if the player can release early. The request carries up to 1,024 bytes. Put your effect parameters there.
2. On the server, `ServerAdmit(request)` checks your eligibility, range and resource rules. Return null to admit or a reason to refuse. `request.From` comes from the connection that submitted the request. Its player ID and character key are client reports. A server-local requester uses the local host's reported character when available. On a dedicated server the reported player ID is zero.
3. The owner acquires a dormant ranked body claim and calls `OwnerPrepare(request, body)` on that incarnation. Inspect the contact or body state your power needs. Return `HoldPrepare.Ready(ownerData)` with up to 1,024 bytes, or `HoldPrepare.Refuse(reason)`. On this hop the request identifies the requester by peer ID and reported player ID. The owner's reservation allows native movement until activation. If the owner cannot claim the offered body, for example a creature in the middle of an attack, it declines with `Body claim refused`. If the server accepts that decline in time (from the current owner, before the setup deadline), the hold aborts before payment; a decline lost or too late ends with "Deadline reached" instead.
4. Once the owner replies ready, the requester gets a separate payment confirmation. Implement `tryPay` as one atomic operation on the captured payer. Return true after a successful debit. Return false if the debit failed and the balance stayed intact. Duplicate confirmations reuse the answer. Changing a balance and then throwing leaves the library without a payment result.
5. After payment, the server fixes the start and deadline using its world clock. On the owner, `Step(frame, dt, holds)` returns a world-space velocity. The body claim counts successful writes after applying velocity. The server must accept the owner's first-write receipt before its start timeout to report `Committed`. A failed start reports `Aborted` and invokes the matching refund once if the debit succeeded. Once the requester has its committed receipt, early release, lost ownership and refusal to restore can produce `Ended` without another payment decision.

For example, a requester whose account supports atomic spending can capture the account and price when the player activates the power.

```csharp
var ticket = scope.Request(targetKey, encodedContact, 4,
    () => account.TrySpend(price),
    receipt => account.Credit(price),
    receipt => ShowResult(receipt.HoldId, receipt.Kind, receipt.Reason));
// When the player lets go:
scope.Release(ticket.Id);
```

The requester can release its own operation. The server can release any operation in that scope. The owner stops on receipt of release, at its own world deadline or when its last confirmation expires, whichever comes first. Valheim corrects a client's world clock from the server. During a sleep skip a client's clock can trail the server by much more than one physics tick. A local jump past the deadline ends driving on that machine. Confirmation uses monotonic elapsed time. A dropped release can therefore leave at most `ConfirmSeconds` of driving. A delayed snapshot carries the owner's earlier clock sample and cannot grant another full confirmation period on arrival.

A hold's seconds are world seconds, so whatever stops the world's clock holds its end back: a paused single-player game, and a dedicated server with no player on it. On such a server the hold goes on when the next player joins, although a payer that left may already have had its `Ended` with `Server connection ended`. A mod that does not want that releases the hold on `Peers.Left`.

**Rebuilds and handoffs.** After the first command receipt the server confirms the hold by ID and revision. An owner with the matching incarnation extends its local lease. A rebuilt incarnation asks for the full terms again. On a rebuilt body or a new owner the service acquires a fresh claim and calls `OwnerRestore(snapshot, body)`. Reconstruct and validate the original contact using `Payload` and `OwnerData`. Return false to end the effect and publish the empty record. A successful restore keeps the original operation ID, start, deadline and debit. A handoff becomes eligible when the server observes the new owner. Each machine's view of ownership can be stale for an unbounded time.

No two connected machines hold command authority for the same body. The server asks the previous connection to revoke its grant, even when the former owner still sees itself as owner. The next machine can drive after the previous owner acknowledges revocation, its connection leaves, or its last server-sent confirmation ages out. This normally takes one round trip. A connected former owner that stays silent costs up to two seconds at the defaults. The same fence covers a release followed by another hold in any scope. Rebuild and handoff dispatch times are measured from the opening of this fence.

A machine the server disconnected can keep moving its local copy until confirmation expires. Other peers do not receive those local writes. Volund controls its own commands. Valheim can still apply a connected peer's in-flight object data, including an earlier position, if its data revision is newer. Native physics and another mod's writes are outside this guarantee.

`scope.Read(target, into)` appends the locally replicated, unexpired entry for this world and session if the body is loaded. The current owner publishes it. Observers can trail the server until record replication catches up, and an abrupt handoff can lose an unpublished change. A record alone never activates a claim. If your mod observes a load, it can call `scope.Refresh(target)` on the owner to request an early authoritative snapshot. Periodic offers recover the body when your mod has no load notification.

The observer gets a `HoldObservation`. Its 72-byte note stores the operation ID, a scope fingerprint, world and session IDs, reported payer, start, deadline and revision. The target is the containing object. Consumer payload and restoration data travel over the channel to the owner. Neither goes into the ZDO. On both 1.0.32 builds, the game's managed byte-field writer measured 80 extra bytes per object send, or 81 for the first byte field or when adding the 128th. At 20 sends per second that adds 1,600 to 1,620 bytes per second for each receiving peer, before transport overhead. Removing the key restored the original serialized size on both builds.

On termination the server deletes the matching note from its own copy, even if the writer has gone. The owner publishes in three cases. A live grant writes the initial note, a restore or renewal repairs a displaced note, and a server-issued clear publishes absence once. A byte-for-byte match on a rebuilt body costs no data revision. A necessary write already in flight at reassignment can still carry the previous owner in the game’s object data. The clear uses the same connection fence and echoed-clock expiry as a command. Local deadline, revocation, scope disposal, service shutdown, serialization cleanup and the load sweep only erase local data. Follow the same rule in your own code. Publishing a cleanup from a stale former owner can pull ownership back, because Valheim accepts newer object data with the owner ID attached to it.

A complete incoming update replaces the observer's earlier note even when the update omits the byte-array section. The server also strips a late note for a finished operation, and outgoing records drop expired or previous-session notes. A disconnected or unloaded replica can retain the 72 bytes until cleanup. An observer waiting for the next update can still see the old note until its local deadline. A save already in progress can contain the note.

After either world loader finishes, the server makes one call to Valheim's byte-array store to remove the note key. Objects without byte-array fields incur no per-object hook or lookup. In an offline run of each build's own managed store with 300,000 object IDs, a sweep over 3,000 byte-array records and 300 notes took a median 0.076 ms on the client assembly and 0.055 ms on the dedicated assembly. With byte fields on all 300,000 records the medians were 3.85 and 2.51 ms. These measure the sweep on the test machine, before Unity and Harmony overhead.

**Disposing and registering again.** `scope.Dispose()` releases the scope's local claims at once, but the scope drains before it closes: its operations' clears and its open tickets still need their answers. While it drains, `BodyHolds.IsClosing(source)` is true, and `BodyHolds.Register` with the same plugin GUID and name throws `ArgumentException` saying so. A refused call leaves nothing behind; register again once `IsClosing` is false. With S the requested seconds and P, C as registered:

- On the server or host, the scope closes once the body's owner acknowledges the clear of each operation the dispose ended, about a round trip, and at the latest max(`MaxSeconds`, C) after the dispose: 60 seconds at the defaults. The round trip needs the owner to still have its scope registered for the same source and to still own the body's object. An owner whose scope is disposed (a scope with no tickets closes at once) or whose object is gone never acknowledges, and the server's scope then takes the full max(`MaxSeconds`, C).
- On a payer, it closes once each ticket has its outcome. An unpaid ticket takes at most 3P + C after its request (5 seconds at the defaults), and ends at once if the server connection ends. A paid ticket not yet committed takes at most S + 3P + C + 60 seconds after payment (bound 3 below). A committed ticket ends when the server answers its release, about a round trip.
- A committed ticket with no server connection, for instance after leaving for the main menu, ends by itself as `Ended` with the reason `Server connection ended`. The payer keeps its charge. That happens at the latest the world seconds it had left at commit plus C after the commit, measured on the local monotonic clock: S + C at most, 62 seconds at the defaults. On joining a different server it happens at once; on rejoining the same server before then, the server's answer decides. This `Ended` can arrive with no world and no local player loaded.
- A committed ticket still connected to the same server, when that server no longer answers for the hold (its scope has closed and the payer missed its ending), ends by itself as `Ended` with the reason `No ending heard from the server`, charge kept, one C after the bound above: S + 2C at most, 64 seconds at the defaults, or about four seconds after the server's last answer if that is later. The ticket asks the server once a second, and it ends itself only after three questions in a row stayed without an answer. While the world's clock stands, as in a paused single-player game, the server still answers, so the ticket waits for the server's own ending and the pause comes on top of that bound.

A host has both roles. In `NetKit`, `machine.Holds.IsClosing(source)` answers the same question.

Both refusals of `Register`, a scope still closing and a live scope under the same name, are `ArgumentException`. Tell them apart by `BodyHolds.IsClosing(source)` at the time of the call, true for the first and false for the second, and not by the message, which is written for people and can change.

**Time and capacity.** Configure the rules before registration. The defaults are 0.5 seconds between offers, 2 seconds for confirmation, 1 second for each setup phase, 60 seconds maximum duration, four concurrent operations per payer and 512 on the server. A second hold on an occupied body is refused before payment. Reservations consume capacity. A scope can lower the duration, per-payer and total operation limits. The payer limit follows the reported player ID across scopes, falling back to the peer ID when the player ID is unavailable. One hold reserves a target across all scopes. Accordingly, `Step` receives one snapshot. These limits belong to Volund.

Use the same timing settings on all participating machines. For a resend interval `R` between 0.2 and 2 seconds, registration requires `ConfirmSeconds >= max(R + max(1, R) + 0.5, 2 × R + 1)`. The first term allows for the rolling one-second frame budget under load. The second allows two resend intervals after a single lost renewal, plus one second for the age of the echoed probe, transit in both directions and the next update. Each owner measures elapsed time against its own probe. A fixed offset between clocks cancels.

| Resend interval | Minimum confirmation | Tested one-way delay with one lost renewal, one moving hold | Tested one-way delay with 25 moving holds on one owner |
|---|---|---|---|
| 0.2 s | 1.7 s | 0.30 s | 0.10 s |
| 0.5 s (default) | 2.0 s | 0.30 s | 0.10 s |
| 1.5 s | 4.0 s | 0.30 s | 0.10 s |
| 2.0 s | 5.0 s | 0.30 s | 0.10 s |

The tests add up to 0.05 seconds of jitter in each direction and check every physics step. These delays are measured operating points. At the defaults an eight-phase probe at 0.35 seconds one way with the same jitter observed a lapse.

The server reserves at most `floor(50 × min(ResendSeconds, 0.5))` new or existing slots on the target's current owner. At the defaults the first 25 fit. The 26th request returns `Aborted` with `Owner admission capacity reached` before paying. Each requester running in the host process shares the host player's four slots. Requests on a dedicated server share that server peer's four slots.

A full snapshot carries the payload and owner data once per owner and instance, with a repeat if the receipt is missing or the owner asks for a refresh. Once started, holds across scopes share a clock probe and compact renewals. The renewal payload has a 42-byte header and 52 bytes per hold, up to four holds or 250 bytes per frame. The peer channel adds 32 bytes for this channel key. Four holds together therefore cost 282 bytes per send, about 141 bytes per second per hold at the default cadence. One hold on its own uses about 252 bytes per second. A steady owner sends no reply to these renewals. Each machine with a registered scope shares one clock probe every 0.25 seconds across its scopes, even with no holds, about 281 bytes per second at the defaults.

All scopes share 50 snapshot, renewal and clear frames per owner in a rolling second. Renewals near lease expiry take priority, then full starts and restorations, setup retries, ordinary renewals and clears. Within a priority the oldest due target goes first, with insertion order breaking ties. After the fence opens, 25 full starts or rebuilds fit in one default half-second when that budget is available. For N simultaneous rebuilds, allow one resend interval plus `ceil(N / 50)` seconds for a full round with an otherwise free, draining connection. When a renewal reached the owner while the body was unloaded, the owner remembers it until that renewal's validity ends. If the rebuilt body loads within that time, owned locally and carrying this scope's unexpired note, the owner asks for the full terms once, without waiting for the next renewal. A round trip is typical for a single rebuild; the bound above still applies. Add local updates, request and response transit, retries, and transform readiness. A still-connected former owner withholding its acknowledgement can add two seconds before this interval begins.

Ownership changes can bring more paid holds to one machine than it could admit directly. The server keeps at most 25 started holds authorised on one owner, the same number it admits there at the defaults, so one client never receives more than 25 hold notes from one owner (2,025 bytes per round, about a fifth of the game's per-peer sync window). The server gives those 25 places to the earliest deadlines, breaking ties by revision. During the grace period an already authorised body keeps its renewal slot. A new arrival waits for a free slot before its first command. The server ends it once with `Owner renewal capacity reached` only after 2.5 uninterrupted seconds outside the first 25 on that connection. Regaining a place or changing owners resets the timer. This gives the game's ownership sweep, which runs after its timer exceeds two seconds, time to correct a transient assignment. Its owner stops on revocation or lease expiry. This is an early end after commitment and carries no refund. The numbers assume a responsive connection, a ready body and clocks advancing normally. A blocked socket, repeated packet loss or a suspended machine can outlast the lease.

**Settings applied by the owner.** Both default to off, and a scope that leaves them off behaves exactly as without them; neither changes a frame or the 72-byte note.
- `PauseLocomotion`: once `OwnerPrepare` succeeds, before the payer is asked to pay, the owner pauses the creature's locomotion and AI on its reserved claim and keeps them paused for the hold's life. A new claim after a handoff or a rebuild takes the pause again. When the pause cannot be taken (a third-party claim gate refuses it), the hold ends `Aborted` with `HoldOutcome.PauseRefused`, a reason no consumer refusal can carry: before payment and at no cost when it happens at prepare, and with one refund when a claim lost between prepare and payment cannot take it again. Every ending of a hold (release, deadline, refused restore, overflow, service stop, the owner leaving, a handoff, a rebuild) ends the claim and with it the pause. No effect on a loose body.
- `SuppressSpinWhileDriven`: on a loose body, zero its spin on every command the owner applies, so a struck item does not spin its body-local contact point off the surface. No effect on a creature.

In `NetKit`, `instance.Motion.SuppressesAi` shows whether a body is paused or driven, and `LocomotionStops` and `SpinStops` count the pauses and spin stops.

**When a payer is charged.** The payer's debit runs when the server asks it to pay, after the owner reserved the body and before any command. The owner sends its start receipt (`Started`) from its update after its claim applied a first physics command to the body, and repeats it on each renewal until the server accepts it. The server accepts it only within one setup phase of the payment and before the world deadline; that acceptance is the receipt boundary. An operation that ends before it, for any reason, answers `Aborted` and the requester's refund runs once. One that ends after it answers `Committed`, then `Ended`, and is not refunded, even if it ends on its first tick (a release, the deadline, a rule that decides the contact is already too far and releases it). A step that throws or returns an invalid velocity applies no command, so its hold is refunded. Volund refunds only a hold that never started; a mod that wants to refund an early end does so itself from the `Ended` outcome.

**When the payer leaves.** Once the payer's payment is confirmed, the operation ends only at its deadline, on the owner's rejection, on a release, or when the scope or service stops. The payer disconnecting is none of these, so the body's owner keeps driving until the deadline. Before payment is confirmed, the payer leaving does end the reservation, with "Reservation no longer available". A payer that reconnects to the same server before the deadline asks about its ticket again, and the server answers it on the new connection. A mod that wants a hold to end when its user leaves must release it on `Peers.Left` itself.

**Holds during a join.** Hold messages to a client still in its world sync wait for room in that client's queue, as any library frame does. In a large join the owner's offer or grant can wait past the setup phases, and a payer's answers can wait out the sync. In a game, as in the kit's game mode, a hold whose owner or payer is still syncing can therefore end `Aborted` before it starts. Start holds on peers whose join sync has finished, or expect that refusal and retry.

**What a driven body gets from the engine.** While a lease writes each step, Volund cancels that step's engine gravity on creatures and items, so the body moves at exactly the velocity `Step` returns; add `frame.Gravity` yourself if the body should fall. On an item, gravity is the only force it cancels. In water the game's `Floating` still pushes the item up and slows it, and the game still steers a live fish, each on the owner, so neither keeps that velocity exactly. A driven creature's walking animation rests, on every machine, and a creature you lift keeps its legs at rest. Only a creature with the player's animator (`FallenWarrior` and `ShadowPerson` in the game) has a pose for the air, and it shows that pose while it is off the ground. A creature released on a ship's deck stays where it was released. `OwnerPrepare` and `OwnerRestore` receive the body's current scene component: the `Character` for a creature, the `ItemDrop` for an item. `BodyFrame.Center` is the creature's centre, or the centre of an item's bounds. `ContactCount` and the contact fields are reported for creatures only. An item's frame always reports none. When a claim ends with no successor, Volund leaves the body's rigidbody velocity as it is. While the body adapter is still usable, on a living creature this machine owns and the claim drove or paused, it zeroes the walking velocity and move direction and clears the AI path, so the creature's own movement starts again from rest.

**Claim gates on a body.** `lease.Subject.Gate(owner, claimants, refusal)` refuses claims on that loaded creature or item, and it stays when the last lease ends: dispose it once it should no longer refuse. It goes when the body is unloaded, and a body that is loaded again has no gate.

**Server-side endings.** Subscribe to `scope.OperationEnded` for the server's own record of an ending. Use it for server-side decisions in place of a payer's report of its outcome. On the server or host, Volund delivers one `HoldEnding` per operation during an update, including refusals from `ServerAdmit`. Early request checks that prevent an operation from being created raise no event. The event includes the hold ID, target key and reason used for the reply to the payer. After the owner declines or refuses, that reason is the owner's own text, so decide on the flags, which are the server's own knowledge, not on the reason. Endings still pending when the game quits are not delivered. `PaymentConfirmed` says the server accepted the payer's payment confirmation; it does not say the payer was charged. An operation that ends after payment but before the owner's start receipt reaches the server refunds the payer and reports the same flags and reason as one that ran to its deadline. `PayerCharged` tells them apart: it is true when the server's reply to the payer is `Ended`, so the payer keeps its payment, and false when the reply is `Aborted`, so a payer that had paid is refunded. When the server's hold service closes while an operation is live, after an outage, a fault or unload, the server attempts one reply to each operation's current payer connection while the peer channel is usable: `Ended` when `PayerCharged` is true, otherwise `Aborted`, with the reason "Body hold service stopped". The attempt can happen after a short outage has already cleared. The reply is not kept: if it cannot be sent at once, it is lost, and on quit it may never leave the machine. The host's own tickets settle directly from their own state, not from that reply. A payer's ticket takes a received reply like any other, so an `Aborted` refunds a payer that paid. A session reset sends no ending reply. Without a reply the payer settles by its own cutoff at the latest; a fresh server scope's `Missing` answer to a retry, or a connection change, can settle it earlier. `DriveGrantSent` says the server sent or queued a drive grant to at least one owner, even if the grant never arrived or the owner never applied a command. A handler that throws is logged and the ending still stands.

**Guarantees.** With P = `PrepareSeconds`, C = `ConfirmSeconds` and R = `ResendSeconds` as registered and S the requested seconds, each of these is an upper bound that a later release may only lower:
1. Latest start: from the server's admission of a request, the server accepts the start receipt or ends the operation by its first update at or after admission + 3P + W (`TheServerStartsOrEndsAnOperationWithinThreeSetupPhases`).
2. Owner cap: an owner stops driving no later than min(C, the server's C) after the probe time of the newest confirmation it accepted, so no later than that long after it arrived (`AnOwnerStopsWithinTheShorterConfirmationOfItsNewestAcceptedGrant`).
3. Requester outcome: a ticket leaves `Pending` at most 3P + C after the request when no payment was taken, and at most S + 3P + C + 60 seconds after payment (`ATicketDecidesWithinItsLocalCutoff`).
4. No grant after an ending: once the server ends an operation (release, deadline, refusal, overflow, service stop), it sends no further grant or renewal for it (`TheServerSendsNoGrantOrRenewalAfterAnOperationEnds`).
5. No drive grant before payment: no drive grant is ever sent for an operation before its payment has succeeded, including when a pause cannot be taken (`NoGrantIsSentBeforePayment`). An operation that ends before payment can delay the next hold on that body, from any scope, until the owner acknowledges the server's clear: about one round trip, and at most C from the next hold's admission if the acknowledgement is lost; this is the W of bound 1 (`AnEndBeforePaymentDelaysTheNextHoldAtMostC`, `TheNextRequestWaitsAtMostCForAnUnacknowledgedClear`). Until a next hold arrives, a clear the connected owner never acknowledges keeps the fence for up to max(`MaxSeconds`, C) + C, 62 seconds at the defaults; it never reaches a later admission beyond C. Nothing else is left behind: no claim drives the body (`NoGrantIsSentBeforePayment`), and a pause ends when the clear arrives (`AnEndBeforePaymentDelaysTheNextHoldAtMostC`), or at the latest 3P after the offer if the clear never reaches the owner.
6. Nothing after a stop: once the server's hold service has faulted or a scope was disposed, the server sends no further grant or renewal for that scope's operations, so every owner stops within bound 2, and a mod may treat the body as free C after the last confirmation could have been sent (`TheServerSendsNoGrantOrRenewalAfterAnOperationEnds`). A fault is reported through `Api.StatusChanged` (body holds disabled, the fault in its `Failures`) and one log line naming it. Disposal is the mod's own act.

W is the fence wait: the time left at admission on the previous grant for the same body. The fence is shared by every scope and keyed by body, which is what keeps two machines from driving one body across scopes, so W can be up to the longest `ConfirmSeconds` of any scope that has held that body, whichever plugin registered it. `BodyHolds.LongestConfirmSeconds` gives that bound on the server at run time: the longest `ConfirmSeconds` of any scope registered since body holds started, disposed scopes and scopes from before an outage included (`ThePreviousGrantsFenceAddsAtMostItsRemainingTimeAndAtMostTheLongestConfirmation`).

**A body spawned in the same frame.** A body a client spawns reaches the server only in a later object send, after any message that client already sent on its connection. A hold requested in the frame the body was spawned, or before the server can have received it, therefore ends `Aborted` with `No connected body owner`, before payment and at no cost; request it on a later frame. In `NetKit`, `RunUntilServerHas(record)` waits for that send.

**Payment, loss and restart.** The server gives each setup phase one second at the defaults. The start window begins when the server accepts payment. Waiting for a fence during that window can cost the start and refund the debit. A paid hold can move a body before its requester sees a decision.

- If the owner's first-command receipt misses the start cutoff, the server aborts. A slow-link test observed 84 driven physics steps (1.68 seconds) before refund. At the defaults the server can send start confirmations for one second after payment. An undelivered stop can leave the last confirmation usable for up to two more seconds.
- If the requester or server releases during that same one-second start phase, the server aborts and refunds once. With delivery, the stop ordinarily takes one network trip from server to owner. A lost stop leaves up to two seconds on the last lease.
- If the server restarts after accepting the first command and before the pending requester gets a receipt, a surviving requester gets `Aborted` and refunds once. A requester that already received `Committed` gets `Ended`. A restart ends every hold and strips the notes from loaded world records.
- A surviving requester whose own service stops aborts an undecided payment and invokes its refund. A server-side service stop reports the decision it knows. If that notice or the channel disappears, the pending paid ticket has a local cutoff of the requested duration plus three preparation periods, one confirmation period and 60 seconds after debit. That is **duration + 65 seconds** at the defaults. A lost decision can refund an effect that already ran. A vanished payer process (single player, host, server-side requester or client crash) has lost the ticket and the callbacks. It reports no outcome and runs no refund. A consumer that needs recovery across its own crash must journal its payment.

A reconnect to the same server can recover an undelivered decision using the ticket's private receipt key. The server keeps an ended hold's unsettled receipt for 60 real seconds and charges it against that payer's slots. A scope holds at most 1,024 such receipts, evicting the oldest expiry first. Another payer can still start a hold while those receipts await collection. A pending ticket that asks after its receipt has gone aborts and refunds its debit.

`NetKit` exposes `machine.Holds.Register` for these same rules. A loaded `KitInstance` supplies the simulated body. Inspect `instance.Motion.Writes` across a rebuild or handoff to distinguish an applied command from an unchanged position.

## Testing your mod's fallback while a service is out

For test runs only. Never call `TestOutages` from a shipped mod: with the argument set, any mod can take any service down for every mod in the process, name any source as the owner, and raise every pending status notification with `TestOutages.Deliver()`. Start the game with the command-line argument `--volund-test-outages`; Volund reads it once at plugin start, and an ordinary install never has it. Then, on the game thread and outside any Volund callback, `TestOutages.Inject(source, service, reason)` puts one service from `ServiceNames` into an outage exactly as a genuine fault does: it stops being usable with a failure that names the injection, the services that build on it follow, and `Api.StatusChanged` subscribers hear it at the next Volund update, in the same order as for a real fault. `TestOutages.Deliver()` raises those notifications at once, so a test can check its fallback before its next step. Dispose the returned handle to end the outage. The status then reflects the latest check results and any genuine faults. Body holds and owner requests start afresh when such an outage ends, also one on the peer channel they build on: scopes and handlers registered before it are gone, their open tickets ended as for a fault, and none of them resumes, so register again. That works once the handle is disposed, or after the next Volund update if none ran during the outage; until then `BodyHolds.Register` and `OwnerRequests.Handle` throw `ServiceUnavailableException`. A second injection for the same service throws while its first handle is active. Each injection and each end is logged once, naming your plugin GUID, the service and the reason. The self-check report, `volund-selfcheck.json`, never records an injected outage, during it or after: it holds only check results and genuine faults, and those log lines are the record of test use. Without the argument, in a process running in batch mode, inside a callback or off the game thread, `Inject`, `Deliver` and the `Dispose` of a handle whose outage is still active throw and change nothing; a dedicated server is refused only when it runs in batch mode. Once a handle has ended its outage, a later `Dispose` of it returns at once and checks nothing, whatever the thread. `TestOutages.Enabled` says whether the hook is on. One limit today: if another mod patches a game method that health rewrites while a test outage holds health, health's rewrites of that method stay out after the outage ends, until that method is patched again, although health then reads usable; if that method is `Character.RPC_Damage`, the `BeforeStatusDamage` stage goes off with it, and `health.split` lists it until the game restarts. Off-game, the kit's own service switches remain the way to test this: for body holds, owner requests and server records, `KitMachine.StopHolds` and `StartHolds`, `StopRequests` and `StartRequests`, `StopRecords` and `StartRecords` do what an outage on that machine alone does (for records, an outage during which a Volund update runs, the case that disposes record scopes).

**When a service comes back.** The signal is `Api.StatusChanged` reporting the service usable after it reported it unusable. Each change is queued and delivered in order at the next Volund update, or at `TestOutages.Deliver()`, so even an outage that starts and ends between two updates gives every subscriber both notices. On that notice:
- **Body holds and owner requests** start afresh. Scopes and handlers from before the outage are gone. Each open hold ticket got its outcome, `OperationEnded` heard each server operation end, and each owner request ticket got its answer or its end. A handler hears nothing. Register them again. Gates from `Health.AcceptCredit` are not handlers and carry over to the fresh start.
- **Server records** dispose every record scope when a Volund update runs while the service is unusable. Dispose yours and register again. `WorldKeys.Protect` registrations are not scopes. They stay, and Volund enforces them throughout.
- **The peer channel** keeps its channels open. While it is out, sends return `SendResult.Unavailable` and frames that arrive are lost without notice. Frames it kept for sending were dropped with `KeptDropReason.Unavailable` and are never sent later. Connections that joined or left during the outage reach `Peers.Joined` and `Peers.Left` at the first update after it.
- **Player speed, knockback, reach and pose holds, motion leases and body leases** end and stay ended. Take them again.
- **The world clock** keeps its subscriptions and sleep limits. A sleep skip during the outage runs without limits. If a Volund update ran during the outage, `ReadyChanged` subscribers hear `false` and then `true`. No `Jumped` covers a time change made in the gap.
- **Other services** keep their registrations and resume. Nothing tells the holder they paused: `WindSource.IsActive` and `TraversalFrame.IsActive` stay true throughout.

The table below gives each handle. An outage of the peer channel also stops server records, body holds and owner requests, which build on it, and a health outage also stops damage credit. "Take again" means the old handle stays dead and you need a new one.

| Handle | Service | While unusable | When usable again | What the holder hears |
|---|---|---|---|---|
| `Channels.Open` → `Channel` | peer-channel | Kept open. Sends are refused, incoming frames are lost and kept frames are dropped. | Works again. | `OnDropped` with `KeptDropReason.Unavailable` for each kept frame and `Unavailable` from each send. Nothing for lost incoming frames. |
| `Peers.Joined`, `Peers.Left` | peer-channel | Kept. Connections that come or go go unnoticed. | Work again. | The missed joins and departures, at the first update after the outage. |
| `Peers.AskAdmin` answer in flight | peer-channel | Not answered. | Nothing to resume. | `null` once its five seconds pass. |
| `ServerRecords.Register` → `RecordScope`, and its `OwnChanged` | server-records | Not ready. Disposed at the first Volund update during the outage. | Take again. | Pending `RequestOwn` and `RequestWorld` get `null`, pending latch requests `NoAnswer`. `OwnChanged` never fires again. Nothing marks the disposal. |
| `WorldKeys.Protect` | server-records | Kept and still enforced. | Keeps working. | Nothing. |
| `BodyHolds.Register` → `BodyHoldScope`, and its `OperationEnded` | body-holds | Closed at the first update during the outage, or the first after it if none ran. | Take again. | Each open local `HoldTicket` gets `Ended` or `Aborted`, reason "Body hold service stopped"; a ticket interrupted during its payment callback aborts on return with "Scope closed during payment". `OperationEnded` once per server operation. A later `Request` returns an aborted ticket. |
| `OwnerRequests.Handle` | owner-requests | Removed, at the same point as body-hold scopes. | Take again. | Nothing. |
| `OwnerRequests.Send` → `OwnerRequestTicket` | owner-requests | Pending tickets end and admitted tickets stop listening. A new `Send` is refused. | Send again. | `answered` with `Unavailable`, or `ended` with `ListenerEnded`, reason "Disconnected". A refused `Send` gets `Unavailable` on the next frame. A request already dispatched may have run its effect on the owner. A new `Send` has a new ID, so the owner's duplicate window does not catch the repeat. |
| An `OwnerRequest` your handler admitted | owner-requests | Its router is closed. | Stays closed. | `NotifyEnded` does nothing. The requester's `ended` gets `ListenerExpired` or `OwnerLeft` instead. |
| `Health.AcceptCredit` | damage-credit | Kept. Requested hits are not admitted. | Works again. The fresh owner-requests start takes the same gates. | Nothing. |
| `Health.Floor`, `Health.Intercept` | health | Kept and not applied. Damage takes the game's own path. | Work again. | Nothing. |
| `Kills.Reported`, `Kills.Credited` | damage-credit | Kept and not raised. The server drops reports older than five seconds. A client holds up to 256 credit notices. | Work again. | Held notices arrive late, after the outage. |
| `PlayerContacts.Watch` | player-contacts | Kept, no callbacks. | Works again. | Nothing. |
| `PlayerSpeed.Hold` → `SpeedHandle`, `PlayerPose.ClaimCrouch` → `CrouchClaim`, `PlayerPose.SuppressSneak` and `ClaimJump` → `PoseHold` | player-speed, player-pose | Ended when the status notice is delivered. | Take again. | `IsActive` false, `EndReason` `HoldEnd.ServiceFault`. No callback. |
| `PlayerKnockback.Hold` → `KnockbackHandle` | player-knockback | Ended when the status notice is delivered. Pushback takes the game's own force. | Take again. | `IsActive` false, `EndReason` `HoldEnd.ServiceFault`. No callback. |
| `MeleeReach.Hold` → `ReachHandle` | melee-reach | Ended when the status notice is delivered. Swings take the game's own range. | Take again. | `IsActive` false, `EndReason` `HoldEnd.ServiceFault`. No callback. |
| `PlayerMotion.Start`, `TryStart` → `MotionLease` | motion | Ended when the status notice is delivered. | Take again. | `ended` with `MotionEnd.Faulted`. |
| `PlayerMotion.AddGate` → `MotionGate` | motion | Kept. | Works again. | Nothing. |
| `CreatureBodies.Claim`, `LooseBodies.Claim` → `BodyLease` | bodies, loose-bodies | Ended at the next check, at most one physics step or update later. | Take again. | `ended` with `MotionEnd.Faulted`, as is a lease whose provider faults. `OwnershipLost` means another machine owns the body or it is gone, never an outage or a fault. |
| `BodySubject.Gate` | bodies, loose-bodies | Kept while the body stays loaded. No claim is admitted. | Works again. | Nothing. |
| `TraversalFrame.Open` | traversal-input, oriented-presentation | Kept with `IsActive` true. Input and presentation are not applied. | Works again. | Nothing. |
| `Wind.Register` → `WindSource`, `Wind.ScaleFor` → `WindScale` | wind | Kept with `IsActive` true. No push. | Work again. | Nothing. A source registered during the outage stays inactive for good. |
| `SleepSkip.Limit` | world-clock | Kept. A sleep skip runs without limits. | Works again. | Nothing. |
| `WorldClock.ReadyChanged`, `WorldClock.Jumped` | world-clock | Kept. Readiness drops if a Volund update ran during the outage. | Work again. | `ReadyChanged(false)`, then `ReadyChanged(true)`. No `Jumped` across the gap. |
| `Items.TakeEquipCompletion` | equip-completion | Returns false. The timed equip still happens; only its completion is not reported, as when the service is disabled at start-up. | Works again from the next timed equip. | Nothing. |
| `Api.StatusChanged` | every service | Kept. | Keeps working. | Both notices, in order. |

A genuine fault differs only in that the service does not come back this session, so nothing restarts and the "when usable again" column never applies. One fault ends handles while their service stays usable: a fault while selecting health floors switches floors off for the session and drops every floor, and `Health.Floor` then throws.

**What turns a service off, and what does not.** A service turns off for the session only when Volund cannot do its own work: a game member it needs is missing, a hook it cannot do without is not in place, or its own code throws. An exception from a game action that Volund started, usually another mod's patch inside it, or bad data in the world costs that one call. A hook the service can do without costs that one part: the service is degraded and `Failures` names the part. For `health` and `items` this means:
- **Hits.** `Health.TryHit` and `Health.TryDamage` answer false with `HealthSubmission.Submitted`. The exception can come before or after the game wrote the new health, so the answer does not say whether the damage landed. Do not send the hit again because of it: a repeat is a second hit. Each payment taken for the hit is settled once: as applied when the game had written the new health before the exception, otherwise as not applied; an exception straight out of that write, for example from a patch on `Character.SetHealth`, still counts as not applied. A payment taken at `BeforeStatusDamage` is settled as not applied whenever the game's routed damage call did not finish. When `health` itself turns off in mid-hit, that payment counts as applied if the game goes on to the effects. When one of Volund's own steps throws at a stage, the game goes on with the amount from before that stage, which an earlier stage may already have changed. Payments whose reduction is lost that way are settled as not applied, and equipment that a rule spent stays spent. The next hit is ruled as usual.
- **The same `HitData` again.** Once its application has ended, landed or not, the same object can be applied again. It is then a new hit: a new `HitId`, its own marker, credit and payments, and the rules run again. It carries whatever the game and the rules changed in it the first time, such as damage already scaled. While the first application still runs, applying the same object again does nothing. From inside a Volund callback, the receipts of its payments included, `Health.TryDamage` answers false with `Refused`, as for any other hit. From another mod's patch it answers true. Use a new `HitData` for a hit you make from inside another one.
- **Heals.** `Health.TryHeal` answers the health really gained, with `Submitted`. A `tryPay` that accepted before the exception has paid, so a gain of 0 with `Submitted` is the sign to give the payment back. An admitted heal is also written when the game still remembers an older health, as just after a change of owner. The game's own heals are left as they are.
- **Item edits.** An edit is finished before the game's inventory notice runs, so `ItemSession.Commit`, `EquipmentEdit.Commit` and an upgrade stand when that notice throws, and the commits answer `Ok`. Volund then calls each listener of `Inventory.m_onChanged` by itself, and one that throws does not keep the others from running. That is how a chest still saves the edit. A listener that had already run before the exception is told twice.
- **Pickups.** When the game's comparison of two items or its search for a stack or a free cell throws while Volund plans a pickup, that pickup is refused, as with a full bag.
- **Stands.** Two hooks ask the split rule when an item stand or an armor stand takes a unit. When one of them, or the member it reads, is missing, that kind of stand takes items as in the game, and `Failures` names the part, for example `items.stand-attach`.
- **Chests.** Two hooks remember the stored contents that a chest's live list came from. When one of them, or a member they read, is missing, a commit no longer notices newer stored contents and writes the live list over them, and `Failures` names the part, for example `items.container-load`.
- **Reads.** `Items.Read` answers `ItemResult.Invalid` for a stand or a drop when the game's load of its bytes throws.

Disposing a handle that the outage already ended or closed does nothing, so "dispose, then take again" is always safe.

**Telling "absent" from "not available" in records.** On the server, `TryRead(subject, out view)` returning false means the row is absent only while `Ready` is true at that moment. The connection overloads also return false when the connection, its character or its account does not pass, so their false is never proof of absence. A scope that is not ready reports `Ready` false, `TryRead` false, `TryApply` `Refused` and an empty `Subjects`, and none of that is an answer about the data. Records not yet indexed after a world load give this, and so does a scope the library has disposed. A disposed scope never becomes ready again: register a new one. On a client, a null answer from `RequestOwn` or `RequestWorld` means unavailable, refused or missing, and is never proof that a record is absent. A disposed scope answers null at once. Act on absence only from a ready server scope.

**When the library disposes a record scope.** Only in two cases:
- a Volund update runs while server records are unusable. That happens after a test outage of records or of the peer channel, and after a genuine fault in either, which lasts for the session;
- Volund unloads.

A world load, unload or change does not dispose it, and neither does a client's session ending by leaving the server or by the server going away. The scope resets, reads `Ready` false, and becomes ready again once the next world's records are indexed. If the outage started and ended before any Volund update ran, and `TestOutages.Deliver()` raised both notices, body holds and owner requests start afresh at the next update. Until then `Register` and `Handle` throw `ServiceUnavailableException`. Register again after that update, or treat that exception as "try again on the next update". Genuine faults never come back during a session.

## Diagnosing service issues after a game update

### For mod authors and users

1. Search `BepInEx/LogOutput.log` for `"Volund self-check"` and check the state of each service you rely on:
   - `Available` — ready to use.
   - `Degraded` — usable, but some optional features (such as a pose) are unavailable.
   - `Disabled` — a required dependency failed, the service faulted, or a service it builds on is not usable.
   - `Pending` — self-check has not completed yet.
   - `Unknown` — this Volund build does not recognize that service name.
   The line `Volund services: …` after installation lists every service's state once its hooks are in place, and each later fault adds one warning naming the service, what it was doing and the failed entry when there is one. A service that builds on another (owner requests, records and holds on the peer channel; kill credit on health) follows it: when the other one faults, one line names each service that went down with it. An exception that costs only one call adds a warning too. It names the game call, the exception's type and its message, and says that the service stays on. Repeats at the same place are counted, and their number is written at most once a minute.
2. Inspect `Api.GetStatus` and its `Failures` collection before disabling features in your mod. A failure with `Outcome` `dependency` names, in `EntryId`, the service this one builds on, and its `Detail` quotes that service's summary. A failure with `Outcome` `faulted` names the entry whose use failed, or `fault` when no entry was involved; `health.floor` there means floors were switched off and the rest of health carries on, `health.split` that the `BeforeStatusDamage` stage is off, and `health.tick.…` or `health.tomb` that a status tick is not marked or a grave carries no lethal hit. Subscribe to `Api.StatusChanged` as well, since a deferred probe or runtime fault can change availability later—just schedule gameplay work after the handler returns.
3. Locate the runtime JSON report via `Api.ReportPath` (normally `BepInEx/volund-selfcheck.json`). Its `verdict` is `degraded` when an entry failed or a service is disabled or degraded at the time of writing, and `ok` otherwise. When reporting a breakage to the maintainer, include that file, the warning line (entry ID plus expected/found members), and both the Valheim and Volund version numbers.

Keep a few expected statuses in mind:
- Deferred animator checks wait until a local player spawns.
- A location type whose assembly is absent at startup stays deferred until a world probe or location inspection. A missing type then degrades the services that use it, and subscribers hear about the change on the next Volund `Update`.
- `awaiting-scenario` entries track behavioral assumptions rather than broken bindings. Each scenario ID names a manual in-game check; read the assumption in the report to see what to verify. This repository has no scenario runner.
- If a claim is refused while the service reports `Available`, check the attempt's `Reason` and `Detail` instead.

### For Volund maintainers

Run `scripts/volund-check.sh` against your updated reference assemblies (or pass the updated `Managed` directory directly) and review `out/volund-check/report.json`. Match each assembly by name and compare its module version ID (`mvid`) with the runtime report after world load. The [update runbook](volund-update-runbook.md#6-the-in-game-self-check) explains the limits of that comparison.

- **Exit `1` (broken dependency):** Follow `declaredAt`, `candidates`, and `handle` to update the declaration and all call sites.
- **Exit `2` (tool/usage error):** Fix the command invocation or input file.
- **Exit `3` (changed method body):** Signatures still match, but game code changed. Review `referencesAdded` and `referencesRemoved`, then re-run the listed `rechecks[]` in game before updating the baseline.
- **Exit `0` (offline checks clean):** Run the full build, tests, and `scripts/volund-check.sh coverage`.

See the [update runbook](volund-update-runbook.md) for the complete assumption-to-scenario table and instructions on using `--update-baseline`.

## Common mistakes to avoid

- **Always debit inside `tryPay`.** Checking a balance ahead of time and debiting unconditionally can burn a charge on a claim that gets vetoed by a gate or outranked by another mod.
- **Store leases only on `Started`, and clear them in your end callback.** Legacy `TryStart` callers must still check `IsActive` after receiving `true`. Retrying inside the end callback will fail even if the previous controller just exited.
- **Read gate vetoes from `lease.EndDetail`.** `LastRefusal` only reflects an admission attempt and may be `null`.
- **Check `WaterContactKnown` on portable leases before trusting `InWater`.** Missing water data still allows motion. Remember that `InSwimDepth` measures the deeper liquid threshold, and `Swimming` includes the swim-exit grace period.
- **Leave `VolundPlugin` alone.** It is Volund's BepInEx component, not part of the API: use `Api`. Never disable or destroy it. Disabling it stops status delivery, item observation, in-game probes and peer ticks for every mod, and destroying it shuts down every Volund service.
- **Share one compiled controller assembly across your plugin and tests.** Referencing the same rule project from both guarantees your unit tests exercise the exact code you ship.

See the [Glider integration notes](volund-guide-friction.md) for additional lessons learned while building the example.

## Public API reference

| Type | Usage |
|---|---|
| `Api`, `ServiceNames` | `PluginGuid` and `Version` identify Volund; `Services` lists all known service names. Pass any service name from `ServiceNames` to `GetState`, `GetStatus`, `IsUsable`, or `Require`. Subscribe to `StatusChanged` on the game thread and unsubscribe on unload. `ReportPath` points to the latest self-check JSON file. |
| `ServiceStatus`, `ServiceState` | Status snapshot containing `Service`, `State`, `IsUsable`, `Summary`, and `Failures`. Both `Available` and `Degraded` are usable. Re-read status after a `StatusChanged` event. |
| `DependencyFailure`, `ServiceUnavailableException` | Failures expose `EntryId`, `Required`, `Outcome`, `Expected`, `Found`, `Detail`, and `DeclaredAt`. `Require` throws `ServiceUnavailableException` (with `Service` and `Status`) when unusable. Individual operations document their own fallback behavior (for example, `Wind.Register` may return an inactive handle). |
| `Source` | `PluginGuid` and `Name` form the claimant key; `Priority` defaults to `0`. `SameKey` ignores priority, `Equals` includes it, `CompareRank` returns a negative number when the first argument wins, and `IsValid` rejects the default struct value. |
| `PlayerMotion`, `MotionGate` | `Start` accepts the player, `Source`, compiled step, end callback, and optional `tryPay` callback (`TryStart` remains available for Unity-frame controllers). `Controls` and `Holder` inspect active ownership. `AddGate` takes an owner, player, predicate, and optional source filter (empty matches all claims); dispose the gate to remove it. A gate that throws refuses once and is automatically removed. `LastRefusal` may be `null` even after a refusal. |
| `Contracts.StartResult` | `State` distinguishes `Started`, `EndedImmediately`, and `Refused`. On refusal, inspect `Reason` (`PaymentRefused`, `Outranked`, `Duplicate`, `ClaimGate`, `Blocked`, `NotOwner`, `ServiceUnusable`, `Shutdown`, `InCallback`, `Busy`, or `InvalidClaim`) and `Detail` (gate text or blocked state, when present). |
| `Contracts.Frame`, `Contracts.Command` | Your step receives `Frame` by `in` reference; `WindSources` and `Contacts` are spans valid only for the duration of the call. Return `Walk`, `Drive`, or `Finish`. All vectors use `System.Numerics.Vector3` in world space. |
| `MotionLease`, `MotionEnd` | Exposes `Source`, `IsActive`, `EndReason`, and `EndDetail`. Disposing releases control and preserves momentum. `TryMeasure` returns an outside-callback measurement while active and readable. `Released` covers `Finish` and disposal; `Preempted`, `Blocked`, `OwnershipLost`, `WorldLeft`, and `Faulted` explain involuntary endings, with gate text in `EndDetail`. |
| `MotionStep`, `MotionFrame`, `MotionBranch` | Delegate taking a `readonly` Unity frame with position, center, velocity, gravity, steering input, speed, facing, stance, ground age, support velocity, swim state, branch, time, and fixed `Dt`. `Walking` includes airborne ticks; `Swimming` includes swim-exit grace. Copy any values you need after the call. Treat `Player` as an identity only—read measurements from the frame. |
| `MotionContact`, `WindContribution` | Iterate `ContactCount`/`ContactAt` for normals, surface velocity, mass ratio, and ground classification after a fresh `Drive`. Check `HasPreviousCommand`, `PreviousCommandFresh`, and `PreviousStepPending` before reading contact history (a pending solve has no result yet). `WindCount`/`WindAt` lists per-source accelerations, and `Wind` gives their sum. |
| `MotionCommand`, `BodyMode`, `FallMode`, `MotionPose` | Build commands with `Walk`, `Drive`, `Hold`, or `Finish` (check with `IsWalk`, `IsDrive`, and `IsFinish`). `Drive` sets velocity, engine or controller gravity, friction (`GameFriction` keeps vanilla), fall tracking (`TrackControllerImpact` puts impact damage on the consumer and credits downward velocity on midair handback; `Vanilla` uses height tracking), and pose (`Airborne`, `Swimming`, `Sliding`, `Coasting`, or `LowSlide`—where `Coasting` and `LowSlide` also carry body velocity in Valheim's walking velocity). |
| `Wind`, `WindSample`, `WindResponse` | Register a callback taking `(player, worldPosition)` with a `WindResponse` for vanilla walking (`GroundSeconds` maps push to target drift, `EaseSeconds` controls ground smoothing, `AirSeconds` caps airborne speed along the push, and `CrouchFactor` scales crouching). `SampleAt` returns summed acceleration outside callbacks (and zero inside a callback). |
| `WindSource`, `WindScale` | Dispose a `WindSource` to stop it, and check `IsActive` after registration. `CurrentDrift`, `GroundTicks`, and `AirTicks` expose walking diagnostics. Registering a duplicate source key throws. `ScaleFor` registers a per-player multiplier for a specific wind source; dispose the returned `WindScale` to remove only that factor. |
| `TestInput` | For in-game test scenarios: `SetMoveDirection` sets a ranked world-space direction with magnitude `0` to `1` (pass `null` to clear), and `GetMoveDirection` reads a source's current request. Normal gameplay code should read `Input` from the frame instead. |
| `Channels`, `Channel`, `ChannelOptions`, `ChannelMessage`, `SendResult`, `KeptSendDrop`, `KeptDropReason` | `Channels.Open(source, maxBytes, received[, options])` opens a byte channel on this machine; open the same source on the server and every client. `ChannelOptions` enables opt-in kept sends (`KeepSeconds` up to 30 s, `OnDropped` callback receiving `KeptSendDrop` and `KeptDropReason`). `ToServer`, `ToPeer` and `ToAll` return a `SendResult`; a received `ChannelMessage` carries `Payload`, `Sender`, `Connection` and `FromServer`. Dispose the channel on unload. |
| `Peers`, `PeerConnection`, `PeerIdentity`, `PeerBackend` | `Peers.Ready` lists matching connections, `Joined` and `Left` report them, `TryIdentify` gives the server's view of a connection (platform ID bound to the socket, and the client's reported player and character), `IsAdmin` and `AskAdmin` answer admin checks, and `KeyOf` gives a body's session key. `PeerConnection` and `PeerIdentity` compare by value. |
| `Contracts.ObjectKey` | Session-local key of a network object (`User`, `Id`, `IsValid`). Compares by value with a well-spread hash, so use it freely as a dictionary or set key. |
| `OwnerRequests`, `OwnerRequest`, `OwnerVerdict`, `OwnerAnswer`, `OwnerAnswerKind`, `OwnerRequestTicket` | `Handle(key, handler)` registers the code a body's owner runs; `Send(key, target, payload, timeoutSeconds, answered, ended)` asks whichever machine owns the target and answers exactly once; `payload` is at most 512 bytes and `timeoutSeconds` above 0 and at most 10. `NotifyEnded` reports an admitted effect's end. |
| `WorldClock`, `SleepSkip`, `Contracts.Schedule` | `WorldClock.Now` and `RawNow` are world seconds (null until the time is known; `Ready` also needs seed, world UID and day length), with `Seed`, `WorldUid`, `DayLength`, `ReadyChanged` and `Jumped`. `SleepSkip.Limit` caps a sleep skip on the server. `Schedule.Slot(seed, key, index)` gives every machine the same 64-bit value. |
| `Health` (credit and floors), `CreditTag`, `CreditRequest`, `Contribution`, `ContributionKind`, `KillReport`, `Kills` | `TryHit` and `TryDamage` with a `CreditTag` credit a player on an owned hit; `RecordContribution`, `ReadContributions` and `TryReadKill` read and add to the owner's ledger; `RequestHit` asks the victim's owner, which admits through `AcceptCredit`. `Floor` keeps selected owned creatures above a minimum. `Kills.Reported` (server) and `Kills.Credited` (contributors) deliver kill reports with `VictimLevel`, `VictimMaxHealth` and `VictimTamed`. `CreditTag` compares by value. |
| `ServerRecords`, `RecordScope`, `RecordOptions`, `RecordSubject`, `RecordView`, `RecordWrite`, `LatchAnswer`, `LatchState`, `WorldKeys` | `ServerRecords.Register(scope, options)` on every machine. The server reads with `TryRead`, writes with `TryApply` and deletes with `Remove`. Clients ask with `RequestOwn` and `RequestWorld`. `RecordView.Exists` tells an `OwnChanged` listener whether a record exists. The server uses `TryLatch`. Clients use `RequestLatch`, `CommitLatch` and `ReleaseLatch`. `LatchAnswer.RemainingSeconds` is a duration measured when the server answered. `WorldKeys.Protect` reserves world-key prefixes for the server. `RecordSubject` compares by value. |
| `Health` (damage rules), `DamageStage`, `DamageCause`, `DamageSplit`, `DamageChange` | `Intercept(source, stage, rule)` registers an owner-side rule at `BeforeResistance`, `BeforeStatusDamage`, `Final` or `FallBeforeShields`; dispose the handle to remove it. A rule returns `Keep`, `Replace`, `Paid` or `PaidByEquipment`. At `BeforeStatusDamage`, `DamageCause.Split` holds the hit's fire, spirit and poison and the running poison's remainder. |
| `HealthKit` (testing) | Set `VictimLevel`, `Maximum` and `VictimTamed` on the owner before a lethal hit to supply the three simulated victim facts. `SplitHit(kind, offered, …)` runs `BeforeStatusDamage` once and returns the parts after the rules, on the scale offered. |
| `BodyHolds`, `BodyHoldRules`, `BodyHoldScope`, `HoldRequest`, `HoldPrepare`, `HoldSnapshot`, `HoldObservation`, `HoldTicket`, `HoldOutcome`, `HoldOutcomeKind` | `BodyHolds.Register(scope, rules)` on the server and every client; `Request` pays once and holds a body its owner simulates, `Release` ends it early, `Read` lists the observable notes on a body. Subclass `BodyHoldRules` for admission, preparation, restoration and the per-step velocity. All hold times are world seconds. `HoldObservation` compares by value. See [Holding a body owned by another machine](#holding-a-body-owned-by-another-machine). |
| `Items.Session`, `ItemSession`, `ItemRecord` (merge and split rules) | `Register` takes a `merge` and a `split` rule for stacks that carry your record. The merge rule also decides for drops on the ground: the game merges two of them only when their custom data is equal and the rule accepts. The split rule is also asked, for one unit, before an item stand or an armor stand takes that unit of a larger stack; when it refuses, the stand stays empty. Merge and split are not asked about a record of another version: equal ones merge, and units leave the stack. A rule only decides: it must not change an item, a bag, a drop or a stand. |
| `Items.Capture`, `ItemRef`, `ItemSession.Commit` | Capture an item, then commit the edit on that snapshot. A commit on a chest item answers `Stale` while the chest's stored contents are newer than its live list, as just after the chest came from another machine. The game reads them within about a second; while the chest is open on this machine it reads them only once it is closed. After that, capture again and commit again. A new capture made before then is refused in the same way. |
| `Items.TakeEquipCompletion` | Call it from your own `EquipItem` prefix. It returns true once, when the call is the game finishing a timed equip of that item from the owner's queue with that action. It returns false for any other call, including a direct `EquipItem`, and whenever equip-completion is unusable. |
