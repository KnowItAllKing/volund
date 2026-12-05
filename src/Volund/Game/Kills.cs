using System;
using Volund.Control;
using Volund.Game;
using Volund.Net;
using Volund.Registry.Dependencies;

namespace Volund
{
    /// <summary>Bounded notifications of owner-reported kills.</summary>
    public static class Kills
    {
        internal static KillDelivery Delivery { get; private set; }
        private sealed class World : IKillWorld
        {
            private readonly GameStaticField<Player> local = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
            public double Now => PeerNetwork.Instance.Now;
            public void Warn(string error) => VolundPlugin.Warn(error);
            public long Player(PeerConnection connection) => connection.Peer == Peers.Local
                ? Health.LocalIdentity(local.Get())
                : Peers.TryIdentify(connection, out var who) ? who.ReportedPlayerId : 0;
        }
        internal static void Install() => Delivery = new KillDelivery(PeerNetwork.Instance.Protocol, Callbacks.Guard, new World());
        internal static void Stop() { Delivery?.Dispose(); Delivery = null; }

        private static KillDelivery RequireDelivery()
        {
            Api.Require(ServiceNames.DamageCredit);
            Api.Require(ServiceNames.PeerChannel);
            return Delivery ?? throw new ServiceUnavailableException(new ServiceStatus(ServiceNames.DamageCredit,
                ServiceState.Disabled, null, "Kill delivery is inactive."));
        }

        /// <summary>On the server, one notice per recent kill ID, with the reporting connection.</summary>
        public static event Action<KillReport> Reported
        {
            add => RequireDelivery().Listen(true, value, true);
            remove => Delivery?.Listen(true, value, false);
        }
        /// <summary>On a contributing player's machine, one server notice per recent kill ID. When no single connection
        /// reports the contributor's player ID as the server forwards the kill (a join or a death window, or two ready
        /// connections reporting the ID), the server holds the notice. A held notice is delivered when its contributor is
        /// identified again, up to 60 s after the server forwarded the kill; a notice older than that is dropped. Neither
        /// of two connections reporting the same ID receives it while both do. It can still be lost, so grant nothing from
        /// it.</summary>
        public static event Action<KillReport> Credited
        {
            add => RequireDelivery().Listen(false, value, true);
            remove => Delivery?.Listen(false, value, false);
        }
    }
}
