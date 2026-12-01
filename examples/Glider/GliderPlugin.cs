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
