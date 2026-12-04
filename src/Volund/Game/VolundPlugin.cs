using System;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;
using Volund.Checking;
using Volund.Control;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Game
{
    /// <summary>
    /// Volund's BepInEx entry point. Not part of the API: consumers use <see cref="Api"/>. On load it runs the
    /// start-up self-check, publishes service states, logs one summary line (plus a warning per failure) and writes
    /// <c>BepInEx/volund-selfcheck.json</c>. Nothing here throws past the plugin; a crash in the check disables
    /// every service with that reason instead.
    /// </summary>
    [BepInPlugin(PluginIdentity.Guid, PluginIdentity.Name, PluginIdentity.Version)]
    public sealed class VolundPlugin : BaseUnityPlugin
    {
        /// <summary>File name of the self-check report, written next to BepInEx's LogOutput.log.</summary>
        internal const string ReportFileName = "volund-selfcheck.json";

        private static ManualLogSource s_log;
        private static readonly GameMethod<Func<bool, string>> s_versionString = Bind.Method<Func<bool, string>>(DiagnosticsDependencies.GetVersionString);

        private SelfCheck _check;
        private Probes _probes;

        internal static void LogInfo(string message) => s_log?.LogInfo(message);
        internal static void Warn(string message) => s_log?.LogWarning(message);

        private void Awake()
        {
            s_log = Logger;
            Callbacks.Warn = Warn;
            TestOutages.Start(Environment.GetCommandLineArgs(), Application.isBatchMode);
            try
            {
                ServiceStates.HandlerError = Warn;
                ServiceStates.Warn = Warn;
                _check = new SelfCheck(Catalog.Main, LogInfo, Warn)
                {
                    ReportPath = Path.Combine(Paths.BepInExRootPath, ReportFileName),
                };
                var loaded = ReflectionView.FromLoadedAssemblies();
                bool dedicated = Application.platform == RuntimePlatform.WindowsServer ||
                    Application.platform == RuntimePlatform.LinuxServer || Application.platform == RuntimePlatform.OSXServer ||
                    string.Equals(Paths.ProcessName, "valheim_server", StringComparison.OrdinalIgnoreCase);
                _check.Run(loaded, Identity(loaded), dedicated);
                Check = _check;
                if (_check.Report != null && Api.IsUsable(ServiceNames.Diagnostics))
                {
                    _check.Report.Game.Version = ServiceGate.Run(ServiceNames.Diagnostics, "reading the game version",
                        () => s_versionString.Call(false), null);
                    _check.Write();
                }
                _check.Log("plugin start");
                _probes = new Probes(_check);
                InstallServices();
            }
            catch (Exception e)
            {
                // SelfCheck catches its own failures; this is the last line of defence for everything around it.
                Logger.LogError("Volund: start-up failed: " + e);
            }
        }

        /// <summary>
        /// Installs the services' hooks once their states are known. A dedicated server (batch mode, no graphics) has no
        /// local player: no player hooks are installed there and no lease can start.
        /// </summary>
        private static void InstallServices()
        {
            ServiceGate.TryRun(ServiceNames.AdminListGuard, "protecting the server admin list", AdminListGuard.Install);
            ServiceGate.TryRun(ServiceNames.PeerChannel, "installing peer channel", PeerNetwork.Install);
            ServiceGate.TryRun(ServiceNames.ServerRecords, "installing record replication filters", RecordService.Install);
            if (!Api.IsUsable(ServiceNames.ServerRecords))
                Warn("server-records unavailable. Existing vehicles in the loaded world may replicate. No new records will be created.");
            ServiceGate.TryRun(ServiceNames.OwnerRequests, "installing owner requests", OwnerNetwork.Install);
            ServiceGate.TryRun(ServiceNames.WorldClock, "installing world clock", ClockDriver.Install);
            ServiceGate.TryRun(ServiceNames.BodyHolds, "installing body holds", HoldNetwork.Install);
            // Ending a test outage starts these two afresh at once, as their next update would.
            TestOutages.Ended = () => { OwnerNetwork.Restart(); HoldNetwork.Restart(); };
            bool headless = Application.isBatchMode;
            ServiceGate.TryRun(ServiceNames.PlayerContacts, "checking character contact layers", PlayerContacts.CheckLayers);
            ServiceGate.TryRun(ServiceNames.Health, "installing owner health hooks", Health.Install);
            if (!Api.IsUsable(ServiceNames.Health)) Hooks.Remove(ServiceCatalog.Health);
            ServiceGate.TryRun(ServiceNames.DamageCredit, "installing damage credit", Health.InstallCredit);
            if (!Api.IsUsable(ServiceNames.DamageCredit)) Hooks.Remove(ServiceCatalog.DamageCredit);
            ServiceGate.TryRun(ServiceNames.DamageCredit, "opening kill channels", Kills.Install);
            ServiceGate.TryRun(ServiceNames.DamageCredit, "registering requested hits", Health.OpenRequests);
            ServiceGate.TryRun(ServiceNames.EquipCompletion, "installing timed equip completion", Items.InstallEquipCompletion);
            ServiceGate.TryRun(ServiceNames.Items, "installing inventory hooks", Items.Install);
            LooseBodies.Start();
            try { CreatureBodies.Install(); }
            catch (Exception e) { ServiceStates.Fault(ServiceNames.Bodies, "installing creature movement hooks", e); }
            try
            {
                MotionDriver.Install(headless);
            }
            catch (Exception e)
            {
                ServiceStates.Fault(ServiceNames.Motion, "installing the motion service", e);
            }
            try
            {
                WindDriver.Install(headless);
            }
            catch (Exception e)
            {
                ServiceStates.Fault(ServiceNames.Wind, "installing the wind service", e);
            }
            try
            {
                TestInputDriver.Install(headless);
            }
            catch (Exception e)
            {
                ServiceStates.Fault(ServiceNames.TestInput, "installing the test-input service", e);
            }
            // Each of the two services installs behind its own fault boundary inside.
            PlayerHoldsDriver.Install(headless);
            if (!headless)
            {
                ServiceGate.TryRun(ServiceNames.Growth, "installing native maturity clocks", Growth.Install);
                if (!Api.IsUsable(ServiceNames.Growth)) Hooks.Remove(ServiceCatalog.Growth);
                ServiceGate.TryRun(ServiceNames.TraversalInput, "installing traversal input", TraversalFrame.InstallInput);
                ServiceGate.TryRun(ServiceNames.OrientedPresentation, "installing oriented presentation", TraversalFrame.InstallVisual);
                if (!Api.IsUsable(ServiceNames.TraversalInput)) Hooks.Remove(ServiceCatalog.TraversalInput);
                if (!Api.IsUsable(ServiceNames.OrientedPresentation)) Hooks.Remove(ServiceCatalog.OrientedPresentation);
            }
            // Every service, after installation: an install fault shows here, after the self-check line.
            s_log?.LogInfo("Volund services: " + string.Join(", ", ServiceCatalog.All.Select(s => s.Id + " " + Api.GetState(s.Id))) +
                           $"; role {(headless ? "dedicated server (player hooks not installed)" : "client")}.");
        }

        private void FixedUpdate() => LooseBodies.FixedStep(Time.fixedDeltaTime);

        private void Update()
        {
            // Flush the inspection report before subscribers can cause another change. A fault since the last update
            // rewrites it at once.
            _check?.FlushPendingWrite();
            _check?.WriteStatusChanges();
            // Lambdas without captures: the compiler keeps one delegate, so the frame allocates none.
            if (!ServiceGate.TryRun(ServiceNames.PeerChannel, "updating peer connections", () => PeerNetwork.Instance.Tick()))
            {
                PeerNetwork.Instance.Protocol.ExpireQueries();
                // Frames kept for a service that can no longer run are dropped and reported, never sent later.
                PeerNetwork.Instance.Protocol.DropKeptWhileUnavailable();
            }
            if (!ServiceGate.TryRun(ServiceNames.ServerRecords, "updating records", RecordService.Tick))
                RecordService.CancelRegistrations();
            OwnerNetwork.Update();
            ClockDriver.Update();
            HoldNetwork.Update();
            ServiceGate.TryRun(ServiceNames.DamageCredit, "delivering kill reports", () => Kills.Delivery?.Update());
            ServiceStates.Deliver();
            ServiceGate.TryRun(ServiceNames.Items, "observing local inventory", Items.Observe);
            Health.RetryFloorSelections();
            ServiceGate.TryRun(ServiceNames.DamageCredit, "publishing credit records", Health.FlushCredit);
            PlayerContacts.Observe();
            PlayerHoldsDriver.Observe();
            MotionDriver.Watchdog();
            CreatureBodies.Sweep();
            try
            {
                MotionDriver.SweepRegistrations();
                WindDriver.SweepRegistrations();
            }
            catch (Exception e)
            {
                Logger.LogError("Volund: clearing registrations of departed players failed: " + e);
            }
            try
            {
                _probes?.Tick();
            }
            catch (Exception e)
            {
                Logger.LogError("Volund: in-game probe failed: " + e);
                _probes = null;
            }
        }

        private static bool quitting;
        private void OnApplicationQuit() => quitting = true;

        private void OnDestroy()
        {
            // Visible at once to every decision (even inside a running callback); the unload itself, including the hook
            // removal, waits until no callback runs. The player is handed back before the hooks go.
            Callbacks.Guard.RequestShutdown(s_shutdown);
        }

        private static readonly Action s_shutdown = () =>
        {
            Check?.FlushPendingWrite();
            Check?.WriteStatusChanges();
            try { LooseBodies.Stop(); CreatureBodies.Shutdown(); }
            catch (Exception e) { Warn("Volund: shutting down creature movement failed: " + e.Message); }
            try
            {
                MotionDriver.ShutdownNow();
            }
            catch (Exception e)
            {
                Warn("Volund: shutting the motion service down failed: " + e.Message);
            }
            try
            {
                WindDriver.ShutdownNow();
            }
            catch (Exception e)
            {
                Warn("Volund: shutting the wind service down failed: " + e.Message);
            }
            TraversalFrame.Shutdown();
            PlayerContacts.Shutdown();
            PlayerHoldsDriver.Shutdown();
            Items.Shutdown();
            Health.Shutdown();
            RecordService.Stop();
            HoldNetwork.Stop(quitting);
            Health.CloseRequests();
            Kills.Stop();
            OwnerNetwork.Stop();
            TestOutages.Ended = null;
            ClockDriver.Stop();
            PeerNetwork.Stop(quitting);
            Hooks.UnpatchAll();
        };

        /// <summary>The start-up self-check (in-game probe results included), for services that skip what it found missing.</summary>
        internal static SelfCheck Check { get; private set; }

        internal static void CompleteWorldTypes(bool inspectingLocation)
        {
            if (Check == null || Check.PendingTypes.Count == 0) return;
            var loaded = ReflectionView.FromLoadedAssemblies();
            foreach (var name in Check.PendingTypes.Select(t => t.Assembly).Distinct())
                loaded.RecordIdentity(Check.Report.Game, name);
            Check.CompleteWorldTypes(loaded, inspectingLocation);
        }

        private static GameIdentity Identity(ReflectionView loaded)
        {
            var game = new GameIdentity();
            try
            {
                game.Unity = Application.unityVersion;
            }
            catch
            {
                // Headless or early: no engine version.
            }
            foreach (string name in Catalog.Main.Entries.OfType<AssemblyTypeTarget>().Select(t => t.Assembly).Distinct().OrderBy(n => n))
                loaded.RecordIdentity(game, name);
            return game;
        }
    }
}
