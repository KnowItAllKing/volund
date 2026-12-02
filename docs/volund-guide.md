# Writing a Movement Mod with Volund

Use Volund whenever your Valheim mod needs to change how the local player moves or contribute wind while another mod is driving movement. Volund owns the Harmony hooks, checks player ownership, and arbitrates competing requests. You write the movement logic and decide when players can use it.

Your mod remains responsible for its own controls, resource costs, networking, damage policy, and compatibility with any mods that patch Valheim's movement methods directly.

## Depending on Volund

This repository targets **Valheim 1.0.32**, **Unity 6**, **BepInEx 5**, and **.NET Standard 2.1**. To try the examples locally, configure your external reference assemblies by following [the build instructions](../README.md#build-from-source), then build the Glider example with:

```sh
dotnet build examples/Glider
```

Build-time game references stay local to your machine. The example project below inherits the reference path and C# language version from the repository's `Directory.Build.props`.

### Referencing and installing

- **In-repo projects:** Reference the Volund project with copy-local disabled (`Private="false"`).
- **External mod repositories:** Reference the matching `Volund.dll` and `Volund.Contracts.dll` with copy-local disabled, and add the `[BepInDependency]` attribute shown in [Step 3](#3-bind-a-key-and-manage-the-lease).
- **Testing locally in a profile:** Build the solution, then copy `Volund.dll` and `Volund.Contracts.dll` (from the provider output) alongside `GliderExample.dll` and `Glider.Rule.dll` (from the example output) into your profile's `BepInEx/plugins` folder. The Glider example also requires Jötunn for server-synced settings. Install compatible versions on the server and all participating clients, then bind a free key in the plugin's `Input` config section.
- **Distributing your mod:** Declare the Volund package as a dependency and ship only your own plugin and rule assemblies. Volund's plugin ID is `knowitallking.volund` (`Volund.Api.PluginGuid`), which the `[BepInDependency]` attribute embeds as a constant. The packaging script validates the compiled provider and writes the plugin archive to `dist/`.

### Making Volund an optional dependency

If your mod supports running without Volund, declare a BepInEx soft dependency, inspect `Chainloader.PluginInfos` for Volund and a supported version, and load a separate adapter class that references Volund's types. Keep Volund types out of eagerly loaded fields and method signatures so your fallback path can load cleanly on its own.

### Contract versioning

The portable contract major version is `1` (`Volund.Contracts.ContractVersion.Major`). Within a major version, changes are additive only—existing signatures, units, enum names, and numeric values stay stable. Volund ships XML documentation for both assemblies.

## How a motion lease works

Here is the end-to-end lifecycle of a motion lease:

1. **Request a lease on the game thread.** Call `PlayerMotion.Start` for the local, owned player, passing a `Source` built from your plugin GUID and a stable local name. Competing claims are ranked by priority (higher wins), then ordinally smaller GUID, and finally ordinally smaller name. Reusing the same GUID and name identifies the same claimant even at a different priority. *(Note: a dedicated server has no local player.)*
2. **Pass admission checks before paying.** Built-in restrictions, external claim gates, and any current lease holder can reject admission before your payment callback runs. A gate returns `null` to allow or a string reason to veto; any single veto blocks the claim, and the highest-ranked refusing gate supplies the reason. Death and other unsafe player states also block control.
3. **Pay atomically if starting has a cost.** Pass a synchronous `tryPay` callback that checks and debits your balance in one step. Returning `false` rejects the claim and leaves the previous holder running. If payment succeeds, the new holder takes over before the previous holder receives `MotionEnd.Preempted`.
   - Save `result.Lease` **only** when `result.State == StartState.Started`.
   - `StartState.EndedImmediately` means admission succeeded, but the end notification already fired before `Start` returned.
   - `StartState.Refused` includes a `Reason` and any gate or state `Detail`.
4. **Return a command each physics step.** Every tick provides a short-lived `Volund.Contracts.Frame` in world coordinates. Return:
   - `Command.Walk(...)` to add drift (in m/s) to vanilla walking. *(In the swimming branch, `Walk` lets vanilla swim without adding drift.)*
   - `Command.Drive(...)` to supply your own velocity (in m/s), replacing the entire movement branch—including animation updates and buoyancy. You choose whether the engine or your controller applies gravity and how fall damage is tracked.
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

Volund can check footing for walking on steep faces and capture a creature’s contact with a fixed surface inside soft-referenced locations and dungeons—including parts with renderer-fading or asset-loading components:

- **`surface-footprints`:** Tests boot support and capsule clearance for both upright and turned bodies.
  - Obtain a footprint with `FixedSurface.Aim`, and call `Sample` with zero travel at the current pose before querying a proposed displacement.
  - Capsule sweeps use Valheim's native character solid mask. A full query buffer, a missing boot contact, or a turn requiring more than `32` swept segments refuses the step.
  - Near an upper ledge, `IStandingFootprint.FindStandingRoute` computes a three-segment route (lift upright capsule, cross the lip, descend) onto a dry walkable surface just past the edge. Re-verify each displacement with `ClearStep`, and call `Measure` to confirm native ground contact before releasing your motion lease.
  - For smooth transitions onto walkable ground, `IWalkableFootprint` provides the native walking slope threshold and a direct upright route to the last sampled walkable contact. Both standing routes check character clearance all the way to the destination; a failed room check with `LandingOccupied` set means another character is blocking the landing spot (read the flag after each query).
- **`traversal-input`:** Captures movement and jump input and gates chosen native actions. Open a `TraversalFrame` on the local player's motion lease (opening a second frame is refused). The pose driver reads traversal input first, then crouch and jump claims, and passes remaining input to the game. Opening a frame takes its own crouch claim and clears the native sneak latch; dispose it when done, or call `Cancel` to restore the prior latch on a canceled activation. Ending the motion lease automatically ends its frame.
- **`oriented-presentation`:** Rotates the displayed character rig and supplies the local camera pivot. Call `Place` with a world-space boot position, outward surface normal, facing tangent, and expiration time in `ZNet` seconds. Call `Clear` to withdraw the oriented pose while keeping the input hold active. A runtime fault ends the affected frame and returns control to the game.

Both `traversal-input` and `oriented-presentation` include dedicated off-game testing kits.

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

Call these APIs on the game thread. Use `updates.ToServer(bytes)` to reach the world server and `updates.ToPeer(peer, bytes)` for one destination. On a client, even a send addressed to its own peer ID goes through the server. A host sending to itself receives the message on the next Volund update. `ToAll` attempts every matching remote connection, including those after a failure. It returns `Partial` for mixed success. With a valid payload and no ready peers it returns `Sent` and an empty result map. Use `ToAll(bytes, out var destinations)` for the result of each attempt. A handler runs inside Volund's callback guard, and Volund logs a handler exception and continues with later messages.

The server identifies the sender from the receiving connection. For client-to-client delivery the server stamps that original peer ID. On the receiving client, `Sender` is the origin and `FromServer` says whether the server originated the message. Treat application bytes as input from that sender.

`Api.GetStatus(ServiceNames.PeerChannel)` reports the local service's health. `Peers.Ready` lists matching direct connections. Each side announces its protocol version after the game admits a connection. An unmodified peer ignores the discovery RPC. Until versions match, sends to that connection return `NoPeerSupport`, and it receives no application traffic. The connection stays open. `NotConnected` means there is no direct route. `Sent` means the local transport accepted the message. The destination can still disconnect or drop it. A host loopback returns `Queued`.

Choose a payload limit between 0 and 8192 bytes. Both endpoints enforce their own limit, and the server checks its limit before relaying. In any trailing second the server accepts up to 200 frames and 65,536 frame bytes per sender, including the channel key and protocol header. It drops excess frames and records the cumulative count in `peerRateDrops` in its self-check report. Local loopback can return `RateLimited`. Remote drops have no acknowledgement.

The server limits relays to each destination to 100 frames and 16,384 frame bytes per trailing second across all senders. Each ready client, including the destination for self-relays, has an equal share of both limits. Unused shares stay available to their senders. Spending before a join still counts toward the destination's total until the second expires.

A Steam link shares roughly 150 KiB/s with the game. The server yields to world sync when the socket queue plus the next direct or relayed application frame would exceed 8,128 bytes. The game needs at least 2,048 bytes free in its 10,240-byte world-sync window. This threshold also leaves 64 bytes for the RPC envelope. Split downstream messages that exceed this threshold or their relay byte share. A direct server send that exceeds the queue limit returns `RateLimited`. The report counts relays dropped for destination limits in `peerRelayDrops`. A client sending to the server shares its own socket queue with the game without this check.

The real transport orders frames per connection. Volund delivers each admitted copy and does no deduplication. It discards queued messages when their connection closes. Each channel logs its first handler failure per second. The report counts further warnings in `peerWarningsSuppressed`.

### Identity and admin checks

On the server, `Peers.TryIdentify(peer, out var who)` reads a live remote connection. On Steam, `PlatformUser` is the ID supplied by the socket. It is empty on PlayFab and other backends where Volund has no socket-bound platform ID. `Backend` identifies Steam, PlayFab, or another socket. On both game builds, a refused Steam ticket-check request sends error 8 and returns before the peer becomes ready. The game does not wait for final Steam ticket confirmation. PlayFab can become ready while its asynchronous authentication check is pending. On failure the server sends error 5 and leaves the connection open. A client that ignores the error can remain ready.

Clients choose their peer IDs, and another connection can reuse a departed connection's ID. Subscribe to `Peers.Joined` and `Peers.Left` for update-time notifications and retain the `PeerConnection` for work that outlives a handler. Pass that handle to `ToPeer` or server-side `TryIdentify` to reject a replacement connection. A received message carries its original sender's handle in `Connection`, including on relays. Handles support equality and dictionary lookup on the receiving endpoint. The numeric overloads refer to whoever currently holds the ID. On a private server whose players know each other, a nonempty socket-bound ID can bind a record to the account that first used it. It provides no proof against a determined impostor.

`ReportedPlayerId` and `ReportedCharacter` are the last values the client reported. Character keys identify objects within one world session. `ReportedPlatformUser` is Valheim's list ID. Steam supplies the socket ID here; PlayFab takes it from the client. `TryIdentify` and `IsAdmin` return false on clients. The local host has admin rights and has no remote identity of its own.

Use `Peers.AskAdmin(answer => ...)` to ask about your own connection. On every role the callback runs from a subsequent Volund update. Calling before negotiation starts a five-second timeout without transmitting a request, even for an admin. A missing or late reply yields null. If Volund unloads while Unity is still running, it delivers pending cancellations as null from a final update. Process exit can end the frame loop before any callback. Enforce privileged operations on the server with `IsAdmin`, which checks the game's list ID. On PlayFab its answer is only as strong as the game's admin system.

The independent `admin-list-guard` service makes dedicated servers and hosts ignore incoming admin lists. Valheim registers the receiver on both roles, where an incoming snapshot could replace the live list. Clients still accept their server's snapshots. Check `Api.GetStatus(ServiceNames.AdminListGuard)` for this protection independently of channel availability.

For off-game tests, construct a `Volund.Testing.NetKit`, register handlers with `Server.Open` and `Clients[i].Open`, and call `Step` to advance time and delivery. By default the server registers first and the client silently misses its first announcement. Configure directional faults with `Link(from, to)`. Each `KitTrace` records time, kind, endpoints and data. The same seed and script reproduce the trace. Identity and admin-list fixtures supply the inputs to the production protocol.

Use `Relog(client, peerId)` to exercise ID reuse. `RestartServer()` assigns the server a new peer ID, discards its registrations and reconnects online clients. Subscribe to `ServerStarted` to register fresh channels and event subscriptions before those clients rejoin. The clock and account fixtures remain under the test's control.

### Requests to a body owner

Use `OwnerRequests.Handle(source, handler)` on each machine that can own the body. Pass the same source to `OwnerRequests.Send(source, target, payload, timeoutSeconds, answered, ended)`. The plugin GUID and local name identify a handler regardless of priority. Each part allows up to 512 UTF-8 bytes. Keep the registration until plugin unload. Get the target with `Peers.KeyOf` and discard its key on leaving the world.

The handler receives the loaded `Character` or `ItemDrop` and a copy of the payload. It returns `OwnerVerdict.Admit(reply)` or `OwnerVerdict.Refuse(reason)`. Payloads, replies and encoded reasons each allow up to 512 bytes. For a remote client, the server reads the requester's identity from its connection and stamps the forwarded request. The peer-channel section describes each field's source. For a request originating locally or from the server itself, only the local peer ID is available. Account strings are empty, backend is `Other`, player ID is zero and the character key is empty.

A request for a locally owned body runs without network traffic. Other requests go to the server, which reads its own copy of the ZDO. Replication lag has no upper bound. The destination checks its own owner and loaded instance before running a handler. An unloaded owner answers `OwnerChanged` with the peer it sees. A missing record has owner zero. On `OwnerChanged` the server can look up the owner and forward twice more. The dedicated server can own a record, but does not run a body handler. A host can handle its loaded local body. Routing never requests ownership.

Each requester allows eight pending requests and twenty submissions per trailing second. A positive timeout of up to ten seconds starts at submission on a monotonic clock. Remote hops check remaining time with a round trip. Delayed packets can exhaust the budget before a handler starts. A late reply is discarded. The owner remembers handled IDs for ten seconds, with room for 4,096 entries. Once the window fills it refuses new work until space opens.

`answered` runs once and may run before `Send` returns. An absent registration gives `Refused` with reason `NoHandler`. A handler exception gives `Refused`. Local limits give `RateLimited`. An invalid request, incompatible server, disconnected sender or unavailable service gives `Unavailable`. Silence gives `NoAnswer`, including when admission succeeded and its reply was lost. Canceling a pending ticket completes it locally as `Unavailable`. Use `Api.GetStatus(ServiceNames.OwnerRequests)` for local service health.

To drive a claim, queue the claim from the handler and return its admission decision. The body services refuse claim acquisition inside guarded callbacks. When the queued work runs, check that the same body is still loaded and owned. Call `OwnerRequests.NotifyEnded(request, reason)` from the claim's end callback, or on a failed start. The optional `ended` callback receives that best-effort notification separately from the admission answer. `ticket.Cancel()` releases the end listener when the caller no longer needs it. Ownership loss ends the old claim. A rebuild or handoff requires a fresh claim.

In `NetKit`, each machine has a `Requests` facade. `Spawn` loads an instance on a simulating owner. `Load` and `Unload` control replicas independently. `KitInstance.Motion` exposes the body claim service for that incarnation. Read `record.OwnerSeenBy(machine)` to make a machine-local decision. `record.Owner` is the fixture's last assignment. `Handoff(record, to)` models a claim by the new owner. Its overload taking `changedOn` models a relinquish by a former owner or a server assignment. Each hop waits `OwnerSyncDelay` (default 0.1 seconds), then uses its directional link. A held, lost or backlogged update can leave the old owner driving while the new owner starts. The monitor checks each claim's actual writes. Set the delay to positive infinity to freeze delivery. The kit models owner revisions with the data revision held constant. On both game builds a newer data revision can also replace the owner. Enable `SweepOwnership` to run the game's ordered sweep. Fixtures with clients default to a dedicated server. Set `DedicatedServer = false` for a host. Restart numbers persistent records from (1, 1) and clears owners and instances. An old key can name a different record after a restart. This step by itself models no save or crash boundary.

## Saving character progress in a world

Register the same scope on the host or dedicated server and on each participating client. Use a stable plugin GUID and scope name. Changing either selects different records. The scope's priority has no effect on storage.

```csharp
var progress = ServerRecords.Register(new Source("example.progress", "completions"));

// On the server, after it has admitted the achievement:
RecordWrite Award(PeerConnection connection, Guid achievementEventId)
{
    return progress.TryApply(connection, achievementEventId, before =>
    {
        var count = before.Bytes.Length == 0 ? 0 : BitConverter.ToInt32(before.Bytes, 0);
        return BitConverter.GetBytes(checked(count + 1));
    });
}
```

Give each achievement event an ID when you create it. Retry the same event with that ID. `AlreadyApplied` means the first grant succeeded and the callback did not run again. The server remembers the last 1024 successful grant IDs per record, including across saves. A retry after 1024 newer grants can run again. If your system must handle older retries, keep a sequence number or checkpoint in your payload. Put the whole progress change in the returned bytes. A thrown callback, an oversized payload or a refused binding leaves the previous revision and grant history intact. External effects inside the callback have their own lifetime.

`TryRead` on the server sees an applied change immediately. Each scope holds up to 4096 subjects, including its world record, and each payload can be up to 16,384 bytes. Set `RecordOptions.MaxBytes` for a smaller limit. Use `RecordSubject.World` for progress shared by the world. The subject overload of `TryApply` requires a connected character with an unambiguous platform identity. The connection overload pins the grant to the observed connection generation.

The next world save that starts after a grant includes it. A crash between saves returns progress, grant history, bindings and committed latches to the last completed world save. Restoring a world backup returns all four to the backup's state. Copying the world to another server carries them along. Single-player and listen hosts save through the same API. The server keeps the live records in memory, then repairs or recreates their persistent objects before Valheim takes its snapshot. A peer changing or deleting a backing object cannot change a server read.

### Who can read a character

The first successful character write binds that scope's record to the account on the connection reporting the player ID. Steam supplies its ID through the socket. Valheim starts a ticket check before admission and can admit the connection before final ticket confirmation. On crossplay the client supplies the platform ID that Valheim uses for its own lists. Volund uses this reported ID whenever a socket-bound ID is unavailable. The first claimant supplies the character ID in either case. On a local host, Volund reads the local player's ID and the local platform account directly.

A different platform ID gets a refusal and the server logs the mismatch. Rebinding changes who may receive future snapshots. An earlier recipient keeps any bytes already delivered. An administrator can call `scope.Rebind(playerId, newPlatformUser)` on the server after verifying who owns the character. A backend change can also change the spelling of the account ID. Gate any admin command that calls `Rebind` on the server.

A client calls `RequestOwn` for its current character. `OwnChanged` delivers the latest revision after a change, coalescing writes to a character in the same update. `RequestWorld` reads the world record if the server registered the scope with `WorldRecordPublic = true`. Clients receive a copy of the bytes, the subject, revision, world UID and server session. Discard cached views on leaving the world. Read callbacks receive null for a missing or refused record, a disconnect, or a five-second timeout. Re-request a snapshot if an update was lost.

### World latches and protected keys

Call `TryLatch(key, holderPlayerId)` on the server for an immediate decision. Only `Latched` grants the caller the event. `AlreadyLatched` returns the winning player ID. A client can call `RequestLatch(key, 0, answered)` for the same decision, or pass a finite positive duration in seconds to ask for a temporary claim. The key and request fields must fit in one channel message. `Claimed` reserves the key for that connection. Finish preparation, call `CommitLatch`, and act only on a `Latched` answer. Use `ReleaseLatch` to abandon preparation. Another claimant gets `Busy` until release, disconnect or expiry. Expiry uses server monotonic seconds and ignores world-clock jumps. Pending claims disappear on restart. A lost commit reply can leave a committed latch behind. Latching and an external effect, such as spawning an object, are separate operations.

Use `WorldKeys.Protect(source, "example.")` on the server to reject client set and remove requests matching the prefix. Valheim normally accepts such requests. Server-originated changes and unrelated keys still work. Dispose the registration to release the prefix.

### Replication and recovery after an update

Volund registers an empty network prefab and saves its vehicles in zone (255,255). A load assigns fresh IDs and clears ownership. The server scans the sector for the prefab and primitive record keys and takes ownership again. Distance alone cannot protect these objects because peers report their own reference positions. On the server, Volund excludes the vehicles from near, distant and forced sends, including the initial sync and flushes. It filters sector invalidations, destroy notices, routed object targets, object requests and serialized object links. Joining a peer registers the receiver. Its first object data uses the same sync list as later sends. The server filters invalidation IDs separately, even when the data list is empty. It runs destruction locally for a queued record vehicle and forwards ordinary destroy notices. An indirect reference in an ordinary object's connection field is omitted without dropping that object. Ordinary objects in the same sector still replicate.

Check `Api.GetStatus(ServiceNames.ServerRecords)` after a game update. If the replication filters cannot install, Volund logs a warning and creates no vehicles. Objects already in the save remain ordinary persistent objects and Valheim can replicate them while protection is unavailable. Clearing them in memory would let a later world save overwrite the only durable copy. Keep remote peers off that world until a compatible build restores protection. Keep a world backup before upgrading.

## Diagnosing service issues after a game update

### For mod authors and users

1. Search `BepInEx/LogOutput.log` for `"Volund self-check"` and check the state of each service you rely on:
   - `Available` — ready to use.
   - `Degraded` — usable, but some optional features (such as a pose) are unavailable.
   - `Disabled` — a required dependency failed or the service faulted.
   - `Pending` — self-check has not completed yet.
   - `Unknown` — this Volund build does not recognize that service name.
2. Inspect `Api.GetStatus` and its `Failures` collection before disabling features in your mod. Subscribe to `Api.StatusChanged` as well, since a deferred probe or runtime fault can change availability later—just schedule gameplay work after the handler returns.
3. Locate the runtime JSON report via `Api.ReportPath` (normally `BepInEx/volund-selfcheck.json`). When reporting a breakage to the maintainer, include that file, the warning line (entry ID plus expected/found members), and both the Valheim and Volund version numbers.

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
