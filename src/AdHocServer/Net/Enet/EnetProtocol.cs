// -----------------------------------------------------------------------------
//  ENet wire protocol constants and (de)serialisation helpers.
//
//  Values are taken from the reference implementation of ENet
//  (https://github.com/lsalzman/enet, MIT licence, copyright 2002-2024 Lee Salzman)
//  and are wire level facts: command numbers, header flags, structure layouts and
//  the default tuning constants of the library. The C# code below is ours.
//
//  Everything here is deliberately allocation free and endian explicit: PPSSPP's
//  aemu_postoffice client (kethen/aemu_postoffice) links the same ENet and talks
//  big endian on the wire on every platform we care about.
// -----------------------------------------------------------------------------
using System;

namespace Dpt.AdHoc.Net.Enet
{
    /// <summary>ENet protocol command numbers (low nibble of the command byte).</summary>
    public enum EnetProtocolCommand
    {
        /// <summary>Not a valid command.</summary>
        None = 0,
        /// <summary>Reliable acknowledgement of a command.</summary>
        Acknowledge = 1,
        /// <summary>Connection request.</summary>
        Connect = 2,
        /// <summary>Connection accepted.</summary>
        VerifyConnect = 3,
        /// <summary>Disconnection notice.</summary>
        Disconnect = 4,
        /// <summary>Keep alive probe.</summary>
        Ping = 5,
        /// <summary>Reliable payload.</summary>
        SendReliable = 6,
        /// <summary>Sequenced, unreliable payload.</summary>
        SendUnreliable = 7,
        /// <summary>Reliable fragment of a large payload.</summary>
        SendFragment = 8,
        /// <summary>Unsequenced payload.</summary>
        SendUnsequenced = 9,
        /// <summary>Bandwidth limit announcement.</summary>
        BandwidthLimit = 10,
        /// <summary>Packet throttle reconfiguration.</summary>
        ThrottleConfigure = 11,
        /// <summary>Unreliable fragment of a large payload.</summary>
        SendUnreliableFragment = 12,
        /// <summary>Number of command types (not a command).</summary>
        Count = 13
    }

    /// <summary>A single ENet protocol command in host byte order.</summary>
    /// <remarks>
    /// This is the equivalent of the C <c>ENetProtocol</c> union: one class holds the
    /// header plus the fields of every command so that queues can carry commands of
    /// mixed types without boxing gymnastics.
    /// </remarks>
    public sealed class EnetCommand
    {
        /// <summary>Command number ORed with the command flags.</summary>
        public byte Command;

        /// <summary>Channel the command belongs to; 0xFF for system commands.</summary>
        public byte ChannelID;

        /// <summary>Reliable sequence number of this command (host order).</summary>
        public ushort ReliableSequenceNumber;

        // --- ACKNOWLEDGE ---
        /// <summary>Sequence number being acknowledged.</summary>
        public ushort ReceivedReliableSequenceNumber;

        /// <summary>Send time (low 16 bits) of the acknowledged datagram.</summary>
        public ushort ReceivedSentTime;

        // --- CONNECT / VERIFY_CONNECT ---
        /// <summary>Peer index the remote side assigned to us.</summary>
        public ushort OutgoingPeerID;

        /// <summary>Session id the remote side uses for its incoming traffic.</summary>
        public byte IncomingSessionID;

        /// <summary>Session id we should use for the outgoing traffic.</summary>
        public byte OutgoingSessionID;

        /// <summary>Maximum transmission unit.</summary>
        public uint Mtu;

        /// <summary>Reliable window size.</summary>
        public uint WindowSize;

        /// <summary>Number of channels in the connection.</summary>
        public uint ChannelCount;

        /// <summary>Downstream bandwidth.</summary>
        public uint IncomingBandwidth;

        /// <summary>Upstream bandwidth.</summary>
        public uint OutgoingBandwidth;

        /// <summary>Throttle measurement interval.</summary>
        public uint PacketThrottleInterval;

        /// <summary>Throttle increase step.</summary>
        public uint PacketThrottleAcceleration;

        /// <summary>Throttle decrease step.</summary>
        public uint PacketThrottleDeceleration;

        /// <summary>Random connection identifier.</summary>
        public uint ConnectID;

        /// <summary>User data carried by CONNECT/DISCONNECT.</summary>
        public uint Data;

        // --- SEND_UNRELIABLE / SEND_UNSEQUENCED ---
        /// <summary>Unreliable sequence number (host order).</summary>
        public ushort UnreliableSequenceNumber;

        /// <summary>Unsequenced group number (host order).</summary>
        public ushort UnsequencedGroup;

        // --- SEND_RELIABLE / SEND_UNRELIABLE / SEND_UNSEQUENCED / SEND_FRAGMENT ---
        /// <summary>Length of the payload that follows the command.</summary>
        public ushort DataLength;

        // --- SEND_FRAGMENT ---
        /// <summary>Reliable sequence number of the first fragment of the packet.</summary>
        public ushort StartSequenceNumber;

        /// <summary>Total number of fragments of the packet.</summary>
        public uint FragmentCount;

        /// <summary>Index of this fragment.</summary>
        public uint FragmentNumber;

        /// <summary>Total length of the reassembled packet.</summary>
        public uint TotalLength;

        /// <summary>Byte offset of this fragment inside the packet.</summary>
        public uint FragmentOffset;

        /// <summary>Creates a shallow copy of the command.</summary>
        /// <returns>A new <see cref="EnetCommand"/> with identical fields.</returns>
        public EnetCommand Clone()
        {
            return (EnetCommand)MemberwiseClone();
        }

        /// <summary>Number of the command without the flag bits.</summary>
        public byte CommandNumber
        {
            get { return (byte)(Command & EnetProtocol.CommandMask); }
        }
    }

    /// <summary>Protocol constants, endian helpers and header serialisation.</summary>
    public static class EnetProtocol
    {
        // ---- protocol.h ------------------------------------------------
        /// <summary>Smallest MTU a host will negotiate.</summary>
        public const int MinimumMtu = 576;

        /// <summary>Largest MTU a host will negotiate.</summary>
        public const int MaximumMtu = 4096;

        /// <summary>Maximum number of commands packed into one datagram.</summary>
        public const int MaximumPacketCommands = 32;

        /// <summary>Smallest reliable window.</summary>
        public const int MinimumWindowSize = 4096;

        /// <summary>Largest reliable window.</summary>
        public const int MaximumWindowSize = 65536;

        /// <summary>Smallest allowed channel count.</summary>
        public const int MinimumChannelCount = 1;

        /// <summary>Largest allowed channel count.</summary>
        public const int MaximumChannelCount = 255;

        /// <summary>Sentinel peer id used by unconnected packets.</summary>
        public const int MaximumPeerID = 0xFFF;

        /// <summary>Upper bound of fragments in a single packet.</summary>
        public const int MaximumFragmentCount = 1024 * 1024;

        // ---- protocol flags -------------------------------------------
        /// <summary>Command must be acknowledged and retransmitted.</summary>
        public const byte CommandFlagAcknowledge = 1 << 7;

        /// <summary>Command is not sequenced with the reliable stream.</summary>
        public const byte CommandFlagUnsequenced = 1 << 6;

        /// <summary>Datagram is compressed (never used by us).</summary>
        public const int HeaderFlagCompressed = 1 << 14;

        /// <summary>Datagram carries the 16 bit send time needed for ACKs.</summary>
        public const int HeaderFlagSentTime = 1 << 15;

        /// <summary>Both header flag bits.</summary>
        public const int HeaderFlagMask = HeaderFlagCompressed | HeaderFlagSentTime;

        /// <summary>Session id bits of the peer id field.</summary>
        public const int HeaderSessionMask = 3 << 12;

        /// <summary>Shift of the session id inside the peer id field.</summary>
        public const int HeaderSessionShift = 12;

        /// <summary>Mask of the command number inside the command byte.</summary>
        public const byte CommandMask = 0x0F;

        // ---- enet.h defaults ------------------------------------------
        /// <summary>Socket receive buffer size requested on start.</summary>
        public const int HostReceiveBufferSize = 256 * 1024;

        /// <summary>Socket send buffer size requested on start.</summary>
        public const int HostSendBufferSize = 256 * 1024;

        /// <summary>Interval of the bandwidth recalculation pass.</summary>
        public const uint HostBandwidthThrottleInterval = 1000;

        /// <summary>Default MTU of a host.</summary>
        public const int HostDefaultMtu = 1392;

        /// <summary>Largest payload accepted for a single packet.</summary>
        public const int HostDefaultMaximumPacketSize = 32 * 1024 * 1024;

        /// <summary>Largest amount of buffered data a peer may hold back.</summary>
        public const int HostDefaultMaximumWaitingData = 32 * 1024 * 1024;

        /// <summary>Round trip time assumed before the first measurement.</summary>
        public const uint PeerDefaultRoundTripTime = 500;

        /// <summary>Initial packet throttle value.</summary>
        public const uint PeerDefaultPacketThrottle = 32;

        /// <summary>Scale of the packet throttle (100%).</summary>
        public const uint PeerPacketThrottleScale = 32;

        /// <summary>Throttle counter step applied per unreliable packet.</summary>
        public const uint PeerPacketThrottleCounter = 7;

        /// <summary>Throttle increase per good measurement.</summary>
        public const uint PeerPacketThrottleAcceleration = 2;

        /// <summary>Throttle decrease per bad measurement.</summary>
        public const uint PeerPacketThrottleDeceleration = 2;

        /// <summary>Throttle measurement interval.</summary>
        public const uint PeerPacketThrottleInterval = 5000;

        /// <summary>Scale of the packet loss ratio.</summary>
        public const uint PeerPacketLossScale = 1 << 16;

        /// <summary>Interval of the packet loss recalculation.</summary>
        public const uint PeerPacketLossInterval = 10000;

        /// <summary>Divisor used to derive a window size from a bandwidth.</summary>
        public const uint PeerWindowSizeScale = 64 * 1024;

        /// <summary>Timeout limit after which a peer is dropped.</summary>
        public const uint PeerTimeoutLimit = 32;

        /// <summary>Minimum time before an unacknowledged peer is dropped.</summary>
        public const uint PeerTimeoutMinimum = 5000;

        /// <summary>Maximum time before an unacknowledged peer is dropped.</summary>
        public const uint PeerTimeoutMaximum = 30000;

        /// <summary>Idle interval after which a ping is sent.</summary>
        public const uint PeerPingInterval = 500;

        /// <summary>Number of unsequenced windows tracked.</summary>
        public const int PeerUnsequencedWindows = 64;

        /// <summary>Size of one unsequenced window.</summary>
        public const int PeerUnsequencedWindowSize = 1024;

        /// <summary>Number of free unsequenced windows.</summary>
        public const int PeerFreeUnsequencedWindows = 32;

        /// <summary>Number of reliable windows tracked per channel.</summary>
        public const int PeerReliableWindows = 16;

        /// <summary>Size of one reliable window.</summary>
        public const int PeerReliableWindowSize = 0x1000;

        /// <summary>Number of free reliable windows.</summary>
        public const int PeerFreeReliableWindows = 8;

        // ---- derived layout -------------------------------------------
        /// <summary>Size of the smallest protocol header (peer id only).</summary>
        public const int HeaderPeerIDSize = 2;

        /// <summary>Size of the protocol header when the send time is present.</summary>
        public const int HeaderSize = 4;

        /// <summary>Size of the common command header.</summary>
        public const int CommandHeaderSize = 4;

        /// <summary>Upper bound of datagram segments, mirrors ENET_BUFFER_MAXIMUM.</summary>
        public const int BufferMaximum = 1 + 2 * MaximumPacketCommands;

        /// <summary>Largest datagram we ever build (MTU plus slack).</summary>
        public const int SendBufferSize = MaximumMtu + 16;

        /// <summary>Milliseconds after which 32 bit time arithmetic wraps.</summary>
        public const uint TimeOverflow = 86400000;

        private static readonly byte[] CommandSizes =
        {
            0,  // NONE
            8,  // ACKNOWLEDGE
            48, // CONNECT
            44, // VERIFY_CONNECT
            8,  // DISCONNECT
            4,  // PING
            6,  // SEND_RELIABLE
            8,  // SEND_UNRELIABLE
            24, // SEND_FRAGMENT
            8,  // SEND_UNSEQUENCED
            12, // BANDWIDTH_LIMIT
            16, // THROTTLE_CONFIGURE
            24  // SEND_UNRELIABLE_FRAGMENT
        };

        /// <summary>Size of a command on the wire, 0 for unknown command numbers.</summary>
        /// <param name="commandNumber">Command number, flags are ignored.</param>
        /// <returns>Number of bytes the command occupies.</returns>
        public static int CommandSize(byte commandNumber)
        {
            int index = commandNumber & CommandMask;
            if (index >= CommandSizes.Length) return 0;
            return CommandSizes[index];
        }

        // ---- time helpers (32 bit wrapping, same semantics as ENet) ----
        /// <summary>True when <paramref name="a"/> is before <paramref name="b"/>.</summary>
        public static bool TimeLess(uint a, uint b)
        {
            return unchecked(a - b) >= TimeOverflow;
        }

        /// <summary>True when <paramref name="a"/> is strictly after <paramref name="b"/>.</summary>
        public static bool TimeGreater(uint a, uint b)
        {
            return unchecked(b - a) >= TimeOverflow;
        }

        /// <summary>Absolute distance between two timestamps, in milliseconds.</summary>
        public static uint TimeDifference(uint a, uint b)
        {
            uint difference = unchecked(a - b);
            return difference >= TimeOverflow ? unchecked(b - a) : difference;
        }

        // ---- big endian helpers ---------------------------------------
        /// <summary>Reads a big endian 16 bit value.</summary>
        public static ushort ReadUInt16(byte[] buffer, int offset)
        {
            return (ushort)((buffer[offset] << 8) | buffer[offset + 1]);
        }

        /// <summary>Writes a big endian 16 bit value.</summary>
        public static void WriteUInt16(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)(value >> 8);
            buffer[offset + 1] = (byte)value;
        }

        /// <summary>Reads a big endian 32 bit value.</summary>
        public static uint ReadUInt32(byte[] buffer, int offset)
        {
            return ((uint)buffer[offset] << 24) |
                   ((uint)buffer[offset + 1] << 16) |
                   ((uint)buffer[offset + 2] << 8) |
                   buffer[offset + 3];
        }

        /// <summary>Writes a big endian 32 bit value.</summary>
        public static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }

        /// <summary>Serialises a command into a datagram.</summary>
        /// <param name="buffer">Destination datagram.</param>
        /// <param name="offset">Where the command starts.</param>
        /// <param name="command">Command to write; numbers are big endian on the wire.</param>
        public static void WriteCommand(byte[] buffer, int offset, EnetCommand command)
        {
            buffer[offset] = command.Command;
            buffer[offset + 1] = command.ChannelID;
            WriteUInt16(buffer, offset + 2, command.ReliableSequenceNumber);

            switch ((EnetProtocolCommand)command.CommandNumber)
            {
                case EnetProtocolCommand.Acknowledge:
                    WriteUInt16(buffer, offset + 4, command.ReceivedReliableSequenceNumber);
                    WriteUInt16(buffer, offset + 6, command.ReceivedSentTime);
                    break;

                case EnetProtocolCommand.Connect:
                    WriteUInt16(buffer, offset + 4, command.OutgoingPeerID);
                    buffer[offset + 6] = command.IncomingSessionID;
                    buffer[offset + 7] = command.OutgoingSessionID;
                    WriteUInt32(buffer, offset + 8, command.Mtu);
                    WriteUInt32(buffer, offset + 12, command.WindowSize);
                    WriteUInt32(buffer, offset + 16, command.ChannelCount);
                    WriteUInt32(buffer, offset + 20, command.IncomingBandwidth);
                    WriteUInt32(buffer, offset + 24, command.OutgoingBandwidth);
                    WriteUInt32(buffer, offset + 28, command.PacketThrottleInterval);
                    WriteUInt32(buffer, offset + 32, command.PacketThrottleAcceleration);
                    WriteUInt32(buffer, offset + 36, command.PacketThrottleDeceleration);
                    WriteUInt32(buffer, offset + 40, command.ConnectID);
                    WriteUInt32(buffer, offset + 44, command.Data);
                    break;

                case EnetProtocolCommand.VerifyConnect:
                    WriteUInt16(buffer, offset + 4, command.OutgoingPeerID);
                    buffer[offset + 6] = command.IncomingSessionID;
                    buffer[offset + 7] = command.OutgoingSessionID;
                    WriteUInt32(buffer, offset + 8, command.Mtu);
                    WriteUInt32(buffer, offset + 12, command.WindowSize);
                    WriteUInt32(buffer, offset + 16, command.ChannelCount);
                    WriteUInt32(buffer, offset + 20, command.IncomingBandwidth);
                    WriteUInt32(buffer, offset + 24, command.OutgoingBandwidth);
                    WriteUInt32(buffer, offset + 28, command.PacketThrottleInterval);
                    WriteUInt32(buffer, offset + 32, command.PacketThrottleAcceleration);
                    WriteUInt32(buffer, offset + 36, command.PacketThrottleDeceleration);
                    WriteUInt32(buffer, offset + 40, command.ConnectID);
                    break;

                case EnetProtocolCommand.Disconnect:
                    WriteUInt32(buffer, offset + 4, command.Data);
                    break;

                case EnetProtocolCommand.Ping:
                    break;

                case EnetProtocolCommand.SendReliable:
                    WriteUInt16(buffer, offset + 4, command.DataLength);
                    break;

                case EnetProtocolCommand.SendUnreliable:
                    WriteUInt16(buffer, offset + 4, command.UnreliableSequenceNumber);
                    WriteUInt16(buffer, offset + 6, command.DataLength);
                    break;

                case EnetProtocolCommand.SendUnsequenced:
                    WriteUInt16(buffer, offset + 4, command.UnsequencedGroup);
                    WriteUInt16(buffer, offset + 6, command.DataLength);
                    break;

                case EnetProtocolCommand.SendFragment:
                case EnetProtocolCommand.SendUnreliableFragment:
                    WriteUInt16(buffer, offset + 4, command.StartSequenceNumber);
                    WriteUInt16(buffer, offset + 6, command.DataLength);
                    WriteUInt32(buffer, offset + 8, command.FragmentCount);
                    WriteUInt32(buffer, offset + 12, command.FragmentNumber);
                    WriteUInt32(buffer, offset + 16, command.TotalLength);
                    WriteUInt32(buffer, offset + 20, command.FragmentOffset);
                    break;

                case EnetProtocolCommand.BandwidthLimit:
                    WriteUInt32(buffer, offset + 4, command.IncomingBandwidth);
                    WriteUInt32(buffer, offset + 8, command.OutgoingBandwidth);
                    break;

                case EnetProtocolCommand.ThrottleConfigure:
                    WriteUInt32(buffer, offset + 4, command.PacketThrottleInterval);
                    WriteUInt32(buffer, offset + 8, command.PacketThrottleAcceleration);
                    WriteUInt32(buffer, offset + 12, command.PacketThrottleDeceleration);
                    break;

                default:
                    throw new ArgumentOutOfRangeException("command", "Cannot serialise command " + command.CommandNumber);
            }
        }

        /// <summary>Parses a command out of a datagram into host byte order.</summary>
        /// <param name="buffer">Received datagram.</param>
        /// <param name="offset">Offset of the command inside the datagram.</param>
        /// <returns>The parsed command, or null when the command number is unknown.</returns>
        public static EnetCommand ReadCommand(byte[] buffer, int offset)
        {
            EnetCommand command = new EnetCommand();
            command.Command = buffer[offset];
            command.ChannelID = buffer[offset + 1];
            command.ReliableSequenceNumber = ReadUInt16(buffer, offset + 2);

            switch ((EnetProtocolCommand)command.CommandNumber)
            {
                case EnetProtocolCommand.Acknowledge:
                    command.ReceivedReliableSequenceNumber = ReadUInt16(buffer, offset + 4);
                    command.ReceivedSentTime = ReadUInt16(buffer, offset + 6);
                    break;

                case EnetProtocolCommand.Connect:
                case EnetProtocolCommand.VerifyConnect:
                    command.OutgoingPeerID = ReadUInt16(buffer, offset + 4);
                    command.IncomingSessionID = buffer[offset + 6];
                    command.OutgoingSessionID = buffer[offset + 7];
                    command.Mtu = ReadUInt32(buffer, offset + 8);
                    command.WindowSize = ReadUInt32(buffer, offset + 12);
                    command.ChannelCount = ReadUInt32(buffer, offset + 16);
                    command.IncomingBandwidth = ReadUInt32(buffer, offset + 20);
                    command.OutgoingBandwidth = ReadUInt32(buffer, offset + 24);
                    command.PacketThrottleInterval = ReadUInt32(buffer, offset + 28);
                    command.PacketThrottleAcceleration = ReadUInt32(buffer, offset + 32);
                    command.PacketThrottleDeceleration = ReadUInt32(buffer, offset + 36);
                    command.ConnectID = ReadUInt32(buffer, offset + 40);
                    if (command.CommandNumber == (byte)EnetProtocolCommand.Connect)
                        command.Data = ReadUInt32(buffer, offset + 44);
                    break;

                case EnetProtocolCommand.Disconnect:
                    command.Data = ReadUInt32(buffer, offset + 4);
                    break;

                case EnetProtocolCommand.Ping:
                    break;

                case EnetProtocolCommand.SendReliable:
                    command.DataLength = ReadUInt16(buffer, offset + 4);
                    break;

                case EnetProtocolCommand.SendUnreliable:
                    command.UnreliableSequenceNumber = ReadUInt16(buffer, offset + 4);
                    command.DataLength = ReadUInt16(buffer, offset + 6);
                    break;

                case EnetProtocolCommand.SendUnsequenced:
                    command.UnsequencedGroup = ReadUInt16(buffer, offset + 4);
                    command.DataLength = ReadUInt16(buffer, offset + 6);
                    break;

                case EnetProtocolCommand.SendFragment:
                case EnetProtocolCommand.SendUnreliableFragment:
                    command.StartSequenceNumber = ReadUInt16(buffer, offset + 4);
                    command.DataLength = ReadUInt16(buffer, offset + 6);
                    command.FragmentCount = ReadUInt32(buffer, offset + 8);
                    command.FragmentNumber = ReadUInt32(buffer, offset + 12);
                    command.TotalLength = ReadUInt32(buffer, offset + 16);
                    command.FragmentOffset = ReadUInt32(buffer, offset + 20);
                    // startSequenceNumber and unreliableSequenceNumber share a slot.
                    command.UnreliableSequenceNumber = command.StartSequenceNumber;
                    break;

                case EnetProtocolCommand.BandwidthLimit:
                    command.IncomingBandwidth = ReadUInt32(buffer, offset + 4);
                    command.OutgoingBandwidth = ReadUInt32(buffer, offset + 8);
                    break;

                case EnetProtocolCommand.ThrottleConfigure:
                    command.PacketThrottleInterval = ReadUInt32(buffer, offset + 4);
                    command.PacketThrottleAcceleration = ReadUInt32(buffer, offset + 8);
                    command.PacketThrottleDeceleration = ReadUInt32(buffer, offset + 12);
                    break;

                default:
                    return null;
            }

            return command;
        }
    }
}
