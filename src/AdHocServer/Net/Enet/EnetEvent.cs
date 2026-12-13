using System;

namespace Dpt.AdHoc.Net.Enet
{
    /// <summary>Kind of event produced by <see cref="EnetHost.Poll"/>.</summary>
    public enum EnetEventType
    {
        /// <summary>No event.</summary>
        None = 0,
        /// <summary>A connection attempt finished (either side).</summary>
        Connect = 1,
        /// <summary>The peer disconnected gracefully (DISCONNECT received or acknowledged).</summary>
        Disconnect = 2,
        /// <summary>Payload arrived on a channel.</summary>
        Receive = 3,
        /// <summary>The peer stopped acknowledging reliable traffic and was dropped.</summary>
        Timeout = 4
    }

    /// <summary>
    /// One event handed out by <see cref="EnetHost.Poll"/>.
    /// Also doubles as the <c>out</c> value of <see cref="EnetHost.TryPoll"/>.
    /// </summary>
    public struct EnetEvent
    {
        /// <summary>Event kind.</summary>
        public EnetEventType Type;

        /// <summary>Peer that produced the event; null for <see cref="EnetEventType.None"/>.</summary>
        public EnetPeer Peer;

        /// <summary>Channel the payload arrived on (only for <see cref="EnetEventType.Receive"/>).</summary>
        public byte ChannelID;

        /// <summary>User data carried by CONNECT or DISCONNECT, zero otherwise.</summary>
        public uint Data;

        /// <summary>Received payload; owned by the caller (only for <see cref="EnetEventType.Receive"/>).</summary>
        public EnetPacket Packet;

        /// <summary>Creates an event of the given kind.</summary>
        /// <param name="type">Event kind.</param>
        /// <param name="peer">Peer that produced the event.</param>
        /// <returns>The initialised event.</returns>
        public static EnetEvent Create(EnetEventType type, EnetPeer peer)
        {
            EnetEvent e = new EnetEvent();
            e.Type = type;
            e.Peer = peer;
            return e;
        }
    }
}
