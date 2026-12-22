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

        /// <summary>On the server, one notice per kill ID, with the reporting connection in
        /// <see cref="KillReport.ReportingConnection"/>. The same kill ID is not raised again within 30 minutes in this
        /// session. The report is that connection's claim: the server does not check that the victim died, that the
        /// connection owned it, or the contributors' player IDs, and the same death can be reported again under a new kill
        /// ID. Reports beyond the server's rate limits are dropped, including a limit shared by all connections. Nothing is
        /// raised on a client. Subscribing throws <see cref="ServiceUnavailableException"/> while damage credit or the peer
        /// channel is unusable, or kill delivery is inactive.</summary>
        public static event Action<KillReport> Reported
        {
            add => RequireDelivery().Listen(true, value, true);
            remove => Delivery?.Listen(true, value, false);
        }
        /// <summary>On a contributing player's machine, one server notice per recent kill ID. The server sends it to the
        /// only ready connection that reports the contributor's player ID at that moment. When none or more than one does
        /// (a join or a death window, or two connections reporting the ID), the server holds the notice and checks again
        /// about once a second. A held notice goes to its contributor once they are identified again within 60 s of the
        /// server forwarding the kill; one still unmatched then is dropped. A notice already sent can still arrive after a
        /// second connection starts reporting the same ID. The player ID is the client's own report, and the kill is the
        /// victim owner's claim, which the server does not check. A notice can be lost, so grant nothing from it.
        /// Subscribing throws <see cref="ServiceUnavailableException"/> while damage credit or the peer channel is unusable,
        /// or kill delivery is inactive.</summary>
        public static event Action<KillReport> Credited
        {
            add => RequireDelivery().Listen(false, value, true);
            remove => Delivery?.Listen(false, value, false);
        }
    }
}
