using System;
using Volund.Contracts;
using Volund.Control;

namespace Volund
{
    /// <summary>Identity fields for one connection on the server.</summary>
    public readonly struct PeerIdentity
    {
        internal PeerIdentity(long peer, string socketUser, string gameUser, bool accepted, long player, ObjectKey character)
        {
            Peer = peer;
            PlatformUser = socketUser ?? "";
            GamePlatformUser = gameUser ?? "";
            TicketAccepted = accepted;
            PlayerId = player;
            Character = character;
        }
        /// <summary>Peer ID of the live connection.</summary>
        public long Peer { get; }
        /// <summary>Platform ID bound to the socket, or empty when unavailable.</summary>
        public string PlatformUser { get; }
        /// <summary>ID used by the game's lists. Crossplay clients report this ID.</summary>
        public string GamePlatformUser { get; }
        /// <summary>The platform accepted the game's request to begin checking the ticket. The game does not record final confirmation. False on backends without this ticket check.</summary>
        public bool TicketAccepted { get; }
        /// <summary>Last player ID reported by this client.</summary>
        public long PlayerId { get; }
        /// <summary>Last character key reported by this client.</summary>
        public ObjectKey Character { get; }
    }

    /// <summary>The result of submitting a message to the local transport.</summary>
    public enum SendResult
    {
        /// <summary>Submitted to the connection.</summary>
        Sent,
        /// <summary>Scheduled for the next update.</summary>
        Queued,
        /// <summary>No connection to the destination.</summary>
        NotConnected,
        /// <summary>The peer has not announced a matching version.</summary>
        NoPeerSupport,
        /// <summary>The channel limit was exceeded.</summary>
        TooLarge,
        /// <summary>The sender's budget was exhausted.</summary>
        RateLimited,
        /// <summary>The channel or requested operation is unavailable.</summary>
        Unavailable
    }

    /// <summary>A delivered application message.</summary>
    public readonly struct ChannelMessage
    {
        internal ChannelMessage(long sender, bool server, byte[] payload)
        { Sender = sender; FromServer = server; Payload = payload; }
        /// <summary>Original sender, stamped by the server for relayed messages.</summary>
        public long Sender { get; }
        /// <summary>True when the server originated the message.</summary>
        public bool FromServer { get; }
        /// <summary>Bytes owned by the recipient.</summary>
        public byte[] Payload { get; }
    }

    /// <summary>A source-keyed registration. Use on the game thread.</summary>
    public sealed class Channel : IDisposable
    {
        internal readonly Net.PeerProtocol Protocol;
        internal readonly string Key;
        internal readonly int Maximum;
        internal readonly ConsumerAction<ChannelMessage> Handler;
        internal Channel(Net.PeerProtocol protocol, string key, int maximum, Action<ChannelMessage> handler)
        {
            Protocol = protocol; Key = key; Maximum = maximum;
            Handler = new ConsumerAction<ChannelMessage>(handler);
        }
        /// <summary>Send to the world server.</summary>
        public SendResult ToServer(byte[] payload) => Protocol.Send(this, Protocol.Server, payload);
        /// <summary>Send to a peer through the world server.</summary>
        public SendResult ToPeer(long peer, byte[] payload) => Protocol.Send(this, peer, payload);
        /// <summary>Send from the server to each matching remote connection.</summary>
        public SendResult ToAll(byte[] payload) => Protocol.Broadcast(this, payload);
        /// <summary>Close this registration.</summary>
        public void Dispose() => Protocol.Close(this);
    }
}
