using System;
using System.Collections.Generic;
using System.Net;

namespace Dpt.AdHoc.Net.Enet
{
    /// <summary>Lifecycle state of a peer (mirrors ENetPeerState).</summary>
    public enum EnetPeerState
    {
        /// <summary>Slot is free.</summary>
        Disconnected = 0,
        /// <summary>CONNECT sent, waiting for VERIFY_CONNECT.</summary>
        Connecting = 1,
        /// <summary>VERIFY_CONNECT queued, waiting for its acknowledgement.</summary>
        AcknowledgingConnect = 2,
        /// <summary>Handshake done but the CONNECT event was not delivered yet.</summary>
        ConnectionPending = 3,
        /// <summary>Handshake done and the CONNECT event was delivered inline.</summary>
        ConnectionSucceeded = 4,
        /// <summary>Usable connection.</summary>
        Connected = 5,
        /// <summary>DISCONNECT is queued behind outstanding traffic.</summary>
        DisconnectLater = 6,
        /// <summary>DISCONNECT queued, waiting for its acknowledgement.</summary>
        Disconnecting = 7,
        /// <summary>Remote DISCONNECT received, we still owe the acknowledgement.</summary>
        AcknowledgingDisconnect = 8,
        /// <summary>Dead, waiting for the DISCONNECT event to be dispatched.</summary>
        Zombie = 9
    }

    /// <summary>Reliable/unreliable sequence bookkeeping of one channel (ENetChannel).</summary>
    internal sealed class EnetChannel
    {
        internal ushort OutgoingReliableSequenceNumber;
        internal ushort OutgoingUnreliableSequenceNumber;
        internal ushort UsedReliableWindows;
        internal readonly ushort[] ReliableWindows = new ushort[EnetProtocol.PeerReliableWindows];
        internal ushort IncomingReliableSequenceNumber;
        internal ushort IncomingUnreliableSequenceNumber;
        internal readonly LinkedList<EnetIncomingCommand> IncomingReliableCommands = new LinkedList<EnetIncomingCommand>();
        internal readonly LinkedList<EnetIncomingCommand> IncomingUnreliableCommands = new LinkedList<EnetIncomingCommand>();
    }

    /// <summary>A command waiting to go out (ENetOutgoingCommand).</summary>
    internal sealed class EnetOutgoingCommand
    {
        internal ushort ReliableSequenceNumber;
        internal ushort UnreliableSequenceNumber;
        internal uint SentTime;
        internal uint RoundTripTimeout;
        internal uint QueueTime;
        internal uint FragmentOffset;
        internal ushort FragmentLength;
        internal ushort SendAttempts;
        internal EnetCommand Command;
        internal EnetPacket Packet;
    }

    /// <summary>A command that arrived and waits to be dispatched (ENetIncomingCommand).</summary>
    internal sealed class EnetIncomingCommand
    {
        internal ushort ReliableSequenceNumber;
        internal ushort UnreliableSequenceNumber;
        internal EnetCommand Command;
        internal uint FragmentCount;
        internal uint FragmentsRemaining;
        internal uint[] Fragments;
        internal EnetPacket Packet;
    }

    /// <summary>A pending acknowledgement of a received command (ENetAcknowledgement).</summary>
    internal sealed class EnetAcknowledgement
    {
        internal uint SentTime;
        internal EnetCommand Command;
    }

    /// <summary>
    /// One end of an ENet connection: address, sequence state, queues and timing.
    ///
    /// A peer object is a slot owned by <see cref="EnetHost"/>; it is reused after a
    /// disconnect, exactly like ENet reuses its peer array. Do not keep references to
    /// a peer across <see cref="EnetEventType.Disconnect"/> events.
    /// </summary>
    public sealed class EnetPeer
    {
        private static readonly EnetIncomingCommand DummyIncomingCommand = new EnetIncomingCommand();

        private readonly int _incomingPeerID;
        private EnetChannel[] _channels;
        private IPEndPoint _address;

        // ---- identity ---------------------------------------------------
        internal EnetHost Host { get; private set; }
        internal ushort OutgoingPeerID;
        internal byte OutgoingSessionID;
        internal byte IncomingSessionID;
        internal uint ConnectID;
        internal uint EventData;

        // ---- lifecycle --------------------------------------------------
        internal EnetPeerState PeerState;
        internal bool NeedsDispatch;
        internal bool ContinueSending;
        internal bool EventIsTimeout;

        // ---- channels ---------------------------------------------------
        internal int ChannelCount;

        // ---- bandwidth / windows ---------------------------------------
        internal uint IncomingBandwidth;
        internal uint OutgoingBandwidth;
        internal uint IncomingBandwidthThrottleEpoch;
        internal uint OutgoingBandwidthThrottleEpoch;
        internal uint IncomingDataTotal;
        internal uint OutgoingDataTotal;
        internal uint WindowSize;
        internal uint ReliableDataInTransit;

        // ---- timing -----------------------------------------------------
        internal uint LastSendTime;
        internal uint LastReceiveTime;
        internal uint NextTimeout;
        internal uint EarliestTimeout;
        internal uint PacketLossEpoch;
        internal uint PacketLoss;
        internal uint PacketLossVariance;
        internal uint PacketsSent;
        internal uint PacketsLost;
        internal uint PacketThrottle;
        internal uint PacketThrottleLimit;
        internal uint PacketThrottleCounter;
        internal uint PacketThrottleEpoch;
        internal uint PacketThrottleAcceleration;
        internal uint PacketThrottleDeceleration;
        internal uint PacketThrottleInterval;
        internal uint PingInterval;
        internal uint TimeoutLimit;
        internal uint TimeoutMinimum;
        internal uint TimeoutMaximum;
        internal uint LastRoundTripTime;
        internal uint LowestRoundTripTime;
        internal uint LastRoundTripTimeVariance;
        internal uint HighestRoundTripTimeVariance;
        internal uint RoundTripTime;
        internal uint RoundTripTimeVariance;
        internal uint Mtu;

        // ---- queues -----------------------------------------------------
        internal ushort OutgoingReliableSequenceNumber;
        internal readonly LinkedList<EnetAcknowledgement> Acknowledgements = new LinkedList<EnetAcknowledgement>();
        internal readonly LinkedList<EnetOutgoingCommand> SentReliableCommands = new LinkedList<EnetOutgoingCommand>();
        internal readonly LinkedList<EnetOutgoingCommand> OutgoingSendReliableCommands = new LinkedList<EnetOutgoingCommand>();
        internal readonly LinkedList<EnetOutgoingCommand> OutgoingCommands = new LinkedList<EnetOutgoingCommand>();
        internal readonly LinkedList<EnetIncomingCommand> DispatchedCommands = new LinkedList<EnetIncomingCommand>();

        // ---- unsequenced tracking --------------------------------------
        internal ushort IncomingUnsequencedGroup;
        internal ushort OutgoingUnsequencedGroup;
        internal readonly uint[] UnsequencedWindow = new uint[EnetProtocol.PeerUnsequencedWindowSize / 32];

        internal long TotalWaitingData;

        /// <summary>Creates a peer slot bound to a host.</summary>
        /// <param name="host">Owning host.</param>
        /// <param name="incomingPeerID">Index of the slot, i.e. the peer id we advertise.</param>
        internal EnetPeer(EnetHost host, int incomingPeerID)
        {
            Host = host;
            _incomingPeerID = incomingPeerID;
            OutgoingSessionID = 0xFF;
            IncomingSessionID = 0xFF;
            Reset();
        }

        // ---- public surface --------------------------------------------

        /// <summary>Peer id this host assigned to the slot (not the remote peer id).</summary>
        public int Id { get { return _incomingPeerID; } }

        /// <summary>Current lifecycle state.</summary>
        public EnetPeerState State { get { return PeerState; } }

        /// <summary>True while payload may be exchanged.</summary>
        public bool IsConnected
        {
            get { return PeerState == EnetPeerState.Connected || PeerState == EnetPeerState.DisconnectLater; }
        }

        /// <summary>Remote UDP endpoint, or null while the slot is unused.</summary>
        public IPEndPoint Address
        {
            get { return _address; }
        }

        /// <summary>Number of channels negotiated with the remote side.</summary>
        public int Channels { get { return ChannelCount; } }

        /// <summary>Negotiated MTU.</summary>
        public uint MtuSize { get { return Mtu; } }

        /// <summary>Smoothed round trip time in milliseconds.</summary>
        public uint RoundTripTimeMs { get { return RoundTripTime; } }

        /// <summary>Number of commands waiting to be sent.</summary>
        public int PendingOutgoing
        {
            get { return OutgoingCommands.Count + OutgoingSendReliableCommands.Count; }
        }

        // ---- reset ------------------------------------------------------

        /// <summary>Returns the slot to the disconnected state (ENet's enet_peer_reset).</summary>
        internal void Reset()
        {
            OnDisconnect();

            OutgoingPeerID = EnetProtocol.MaximumPeerID;
            ConnectID = 0;
            PeerState = EnetPeerState.Disconnected;

            IncomingBandwidth = 0;
            OutgoingBandwidth = 0;
            IncomingBandwidthThrottleEpoch = 0;
            OutgoingBandwidthThrottleEpoch = 0;
            IncomingDataTotal = 0;
            OutgoingDataTotal = 0;
            LastSendTime = 0;
            LastReceiveTime = 0;
            NextTimeout = 0;
            EarliestTimeout = 0;
            PacketLossEpoch = 0;
            PacketsSent = 0;
            PacketsLost = 0;
            PacketLoss = 0;
            PacketLossVariance = 0;
            PacketThrottle = EnetProtocol.PeerDefaultPacketThrottle;
            PacketThrottleLimit = EnetProtocol.PeerPacketThrottleScale;
            PacketThrottleCounter = 0;
            PacketThrottleEpoch = 0;
            PacketThrottleAcceleration = EnetProtocol.PeerPacketThrottleAcceleration;
            PacketThrottleDeceleration = EnetProtocol.PeerPacketThrottleDeceleration;
            PacketThrottleInterval = EnetProtocol.PeerPacketThrottleInterval;
            PingInterval = EnetProtocol.PeerPingInterval;
            TimeoutLimit = EnetProtocol.PeerTimeoutLimit;
            TimeoutMinimum = EnetProtocol.PeerTimeoutMinimum;
            TimeoutMaximum = EnetProtocol.PeerTimeoutMaximum;
            LastRoundTripTime = EnetProtocol.PeerDefaultRoundTripTime;
            LowestRoundTripTime = EnetProtocol.PeerDefaultRoundTripTime;
            LastRoundTripTimeVariance = 0;
            HighestRoundTripTimeVariance = 0;
            RoundTripTime = EnetProtocol.PeerDefaultRoundTripTime;
            RoundTripTimeVariance = 0;
            Mtu = Host.Mtu;
            ReliableDataInTransit = 0;
            OutgoingReliableSequenceNumber = 0;
            WindowSize = EnetProtocol.MaximumWindowSize;
            IncomingUnsequencedGroup = 0;
            OutgoingUnsequencedGroup = 0;
            EventData = 0;
            TotalWaitingData = 0;
            NeedsDispatch = false;
            ContinueSending = false;
            EventIsTimeout = false;

            Array.Clear(UnsequencedWindow, 0, UnsequencedWindow.Length);
            ResetQueues();
        }

        /// <summary>Drops every queued command and the channel array (ENet's enet_peer_reset_queues).</summary>
        internal void ResetQueues()
        {
            if (NeedsDispatch)
            {
                Host.RemoveFromDispatchQueue(this);
                NeedsDispatch = false;
            }

            Acknowledgements.Clear();
            ResetOutgoingCommands(SentReliableCommands);
            ResetOutgoingCommands(OutgoingCommands);
            ResetOutgoingCommands(OutgoingSendReliableCommands);
            RemoveIncomingCommands(DispatchedCommands, DispatchedCommands.First, null, null);

            if (_channels != null && ChannelCount > 0)
            {
                for (int i = 0; i < ChannelCount; i++)
                {
                    EnetChannel channel = _channels[i];
                    RemoveIncomingCommands(channel.IncomingReliableCommands, channel.IncomingReliableCommands.First, null, null);
                    RemoveIncomingCommands(channel.IncomingUnreliableCommands, channel.IncomingUnreliableCommands.First, null, null);
                }
            }

            _channels = null;
            ChannelCount = 0;
        }

        private void ResetOutgoingCommands(LinkedList<EnetOutgoingCommand> queue)
        {
            while (queue.First != null)
            {
                EnetOutgoingCommand command = queue.First.Value;
                queue.RemoveFirst();
                if (command.Packet != null) command.Packet.ReferenceCount--;
            }
        }

        internal void OnConnect()
        {
            if (PeerState != EnetPeerState.Connected && PeerState != EnetPeerState.DisconnectLater)
            {
                if (IncomingBandwidth != 0) Host.BandwidthLimitedPeerCount++;
                Host.ConnectedPeerCount++;
            }
        }

        internal void OnDisconnect()
        {
            if (PeerState == EnetPeerState.Connected || PeerState == EnetPeerState.DisconnectLater)
            {
                if (IncomingBandwidth != 0) Host.BandwidthLimitedPeerCount--;
                Host.ConnectedPeerCount--;
            }
        }

        /// <summary>True when any outgoing or unacknowledged command is still queued.</summary>
        internal bool HasOutgoingCommands()
        {
            return OutgoingCommands.Count != 0 || OutgoingSendReliableCommands.Count != 0 || SentReliableCommands.Count != 0;
        }

        // ---- channel helpers -------------------------------------------

        internal void AllocateChannels(int channelCount)
        {
            _channels = new EnetChannel[channelCount];
            for (int i = 0; i < channelCount; i++) _channels[i] = new EnetChannel();
            ChannelCount = channelCount;
        }

        /// <summary>Lowers the negotiated channel count without dropping the array.</summary>
        internal void ShrinkChannels(int channelCount)
        {
            if (channelCount < 0) channelCount = 0;
            if (channelCount > ChannelCount) return;
            ChannelCount = channelCount;
        }

        internal void SetAddress(IPEndPoint address)
        {
            _address = address;
        }

        internal EnetChannel Channel(int index)
        {
            if (_channels == null || index >= ChannelCount) return null;
            return _channels[index];
        }

        // ---- outgoing queue --------------------------------------------

        internal EnetOutgoingCommand QueueOutgoingCommand(EnetCommand command, EnetPacket packet, uint offset, ushort length)
        {
            EnetOutgoingCommand outgoingCommand = new EnetOutgoingCommand();
            outgoingCommand.Command = command.Clone();
            outgoingCommand.FragmentOffset = offset;
            outgoingCommand.FragmentLength = length;
            outgoingCommand.Packet = packet;
            if (packet != null) packet.ReferenceCount++;

            SetupOutgoingCommand(outgoingCommand);
            return outgoingCommand;
        }

        private void SetupOutgoingCommand(EnetOutgoingCommand outgoingCommand)
        {
            OutgoingDataTotal += (uint)(EnetProtocol.CommandSize(outgoingCommand.Command.Command) + outgoingCommand.FragmentLength);

            if (outgoingCommand.Command.ChannelID == 0xFF)
            {
                OutgoingReliableSequenceNumber++;
                outgoingCommand.ReliableSequenceNumber = OutgoingReliableSequenceNumber;
                outgoingCommand.UnreliableSequenceNumber = 0;
            }
            else
            {
                EnetChannel channel = _channels[outgoingCommand.Command.ChannelID];

                if ((outgoingCommand.Command.Command & EnetProtocol.CommandFlagAcknowledge) != 0)
                {
                    channel.OutgoingReliableSequenceNumber++;
                    channel.OutgoingUnreliableSequenceNumber = 0;
                    outgoingCommand.ReliableSequenceNumber = channel.OutgoingReliableSequenceNumber;
                    outgoingCommand.UnreliableSequenceNumber = 0;
                }
                else if ((outgoingCommand.Command.Command & EnetProtocol.CommandFlagUnsequenced) != 0)
                {
                    OutgoingUnsequencedGroup++;
                    outgoingCommand.ReliableSequenceNumber = 0;
                    outgoingCommand.UnreliableSequenceNumber = 0;
                }
                else
                {
                    if (outgoingCommand.FragmentOffset == 0) channel.OutgoingUnreliableSequenceNumber++;
                    outgoingCommand.ReliableSequenceNumber = channel.OutgoingReliableSequenceNumber;
                    outgoingCommand.UnreliableSequenceNumber = channel.OutgoingUnreliableSequenceNumber;
                }
            }

            outgoingCommand.SendAttempts = 0;
            outgoingCommand.SentTime = 0;
            outgoingCommand.RoundTripTimeout = 0;
            outgoingCommand.Command.ReliableSequenceNumber = outgoingCommand.ReliableSequenceNumber;
            outgoingCommand.QueueTime = ++Host.TotalQueued;

            switch (outgoingCommand.Command.CommandNumber)
            {
                case (byte)EnetProtocolCommand.SendUnreliable:
                    outgoingCommand.Command.UnreliableSequenceNumber = outgoingCommand.UnreliableSequenceNumber;
                    break;

                case (byte)EnetProtocolCommand.SendUnsequenced:
                    outgoingCommand.Command.UnsequencedGroup = OutgoingUnsequencedGroup;
                    break;

                default:
                    break;
            }

            LinkedListNode<EnetOutgoingCommand> node = new LinkedListNode<EnetOutgoingCommand>(outgoingCommand);
            if ((outgoingCommand.Command.Command & EnetProtocol.CommandFlagAcknowledge) != 0 && outgoingCommand.Packet != null)
                OutgoingSendReliableCommands.AddLast(node);
            else
                OutgoingCommands.AddLast(node);
        }

        // ---- acknowledgements ------------------------------------------

        internal EnetAcknowledgement QueueAcknowledgement(EnetCommand command, ushort sentTime)
        {
            if (command.ChannelID < ChannelCount)
            {
                EnetChannel channel = _channels[command.ChannelID];
                int reliableWindow = command.ReliableSequenceNumber / EnetProtocol.PeerReliableWindowSize;
                int currentWindow = channel.IncomingReliableSequenceNumber / EnetProtocol.PeerReliableWindowSize;

                if (command.ReliableSequenceNumber < channel.IncomingReliableSequenceNumber)
                    reliableWindow += EnetProtocol.PeerReliableWindows;

                if (reliableWindow >= currentWindow + EnetProtocol.PeerFreeReliableWindows - 1 &&
                    reliableWindow <= currentWindow + EnetProtocol.PeerFreeReliableWindows)
                    return null;
            }

            OutgoingDataTotal += (uint)EnetProtocol.CommandSize((byte)EnetProtocolCommand.Acknowledge);

            EnetAcknowledgement acknowledgement = new EnetAcknowledgement();
            acknowledgement.SentTime = sentTime;
            acknowledgement.Command = command.Clone();
            Acknowledgements.AddLast(acknowledgement);
            return acknowledgement;
        }

        // ---- incoming queue --------------------------------------------

        /// <summary>
        /// Validates and queues an inbound payload command, then dispatches whatever became
        /// contiguous. Returns null when the command must abort the datagram, and
        /// <see cref="DummyIncomingCommand"/> when it is simply discarded (ENet's sentinel).
        /// </summary>
        internal EnetIncomingCommand QueueIncomingCommand(EnetCommand command, byte[] data, int dataOffset, int dataLength,
                                                          EnetPacketFlags flags, uint fragmentCount)
        {
            EnetChannel channel = _channels[command.ChannelID];
            uint unreliableSequenceNumber = 0;
            int reliableSequenceNumber = 0;
            int reliableWindow;
            int currentWindow;
            LinkedListNode<EnetIncomingCommand> currentCommand;

            if (PeerState == EnetPeerState.DisconnectLater)
                return DiscardIncoming(fragmentCount);

            if (command.CommandNumber != (byte)EnetProtocolCommand.SendUnsequenced)
            {
                reliableSequenceNumber = command.ReliableSequenceNumber;
                reliableWindow = reliableSequenceNumber / EnetProtocol.PeerReliableWindowSize;
                currentWindow = channel.IncomingReliableSequenceNumber / EnetProtocol.PeerReliableWindowSize;

                if (reliableSequenceNumber < channel.IncomingReliableSequenceNumber)
                    reliableWindow += EnetProtocol.PeerReliableWindows;

                if (reliableWindow < currentWindow || reliableWindow >= currentWindow + EnetProtocol.PeerFreeReliableWindows - 1)
                    return DiscardIncoming(fragmentCount);
            }

            switch ((EnetProtocolCommand)command.CommandNumber)
            {
                case EnetProtocolCommand.SendFragment:
                case EnetProtocolCommand.SendReliable:
                    if (reliableSequenceNumber == channel.IncomingReliableSequenceNumber)
                        return DiscardIncoming(fragmentCount);

                    currentCommand = channel.IncomingReliableCommands.Last;
                    while (currentCommand != null)
                    {
                        EnetIncomingCommand incomingCommand = currentCommand.Value;

                        if (reliableSequenceNumber >= channel.IncomingReliableSequenceNumber)
                        {
                            if (incomingCommand.ReliableSequenceNumber < channel.IncomingReliableSequenceNumber)
                            {
                                currentCommand = currentCommand.Previous;
                                continue;
                            }
                        }
                        else if (incomingCommand.ReliableSequenceNumber >= channel.IncomingReliableSequenceNumber)
                        {
                            break;
                        }

                        if (incomingCommand.ReliableSequenceNumber <= reliableSequenceNumber)
                        {
                            if (incomingCommand.ReliableSequenceNumber < reliableSequenceNumber) break;
                            return DiscardIncoming(fragmentCount);
                        }

                        currentCommand = currentCommand.Previous;
                    }
                    break;

                case EnetProtocolCommand.SendUnreliable:
                case EnetProtocolCommand.SendUnreliableFragment:
                    unreliableSequenceNumber = command.UnreliableSequenceNumber;

                    if (reliableSequenceNumber == channel.IncomingReliableSequenceNumber &&
                        unreliableSequenceNumber <= channel.IncomingUnreliableSequenceNumber)
                        return DiscardIncoming(fragmentCount);

                    currentCommand = channel.IncomingUnreliableCommands.Last;
                    while (currentCommand != null)
                    {
                        EnetIncomingCommand incomingCommand = currentCommand.Value;

                        if (incomingCommand.Command.CommandNumber == (byte)EnetProtocolCommand.SendUnsequenced)
                        {
                            currentCommand = currentCommand.Previous;
                            continue;
                        }

                        if (reliableSequenceNumber >= channel.IncomingReliableSequenceNumber)
                        {
                            if (incomingCommand.ReliableSequenceNumber < channel.IncomingReliableSequenceNumber)
                            {
                                currentCommand = currentCommand.Previous;
                                continue;
                            }
                        }
                        else if (incomingCommand.ReliableSequenceNumber >= channel.IncomingReliableSequenceNumber)
                        {
                            break;
                        }

                        if (incomingCommand.ReliableSequenceNumber < reliableSequenceNumber) break;
                        if (incomingCommand.ReliableSequenceNumber > reliableSequenceNumber)
                        {
                            currentCommand = currentCommand.Previous;
                            continue;
                        }

                        if (incomingCommand.UnreliableSequenceNumber <= unreliableSequenceNumber)
                        {
                            if (incomingCommand.UnreliableSequenceNumber < unreliableSequenceNumber) break;
                            return DiscardIncoming(fragmentCount);
                        }

                        currentCommand = currentCommand.Previous;
                    }
                    break;

                case EnetProtocolCommand.SendUnsequenced:
                    currentCommand = null;
                    break;

                default:
                    return DiscardIncoming(fragmentCount);
            }

            if (TotalWaitingData >= Host.MaximumWaitingData)
                return null;

            EnetPacket packet = new EnetPacket(data, dataOffset, dataLength, flags);
            EnetIncomingCommand queued = new EnetIncomingCommand();
            queued.ReliableSequenceNumber = command.ReliableSequenceNumber;
            queued.UnreliableSequenceNumber = (ushort)(unreliableSequenceNumber & 0xFFFF);
            queued.Command = command.Clone();
            queued.FragmentCount = fragmentCount;
            queued.FragmentsRemaining = fragmentCount;
            queued.Packet = packet;

            if (fragmentCount > 0)
            {
                if (fragmentCount > EnetProtocol.MaximumFragmentCount) return null;
                queued.Fragments = new uint[(fragmentCount + 31) / 32];
            }

            packet.ReferenceCount++;
            TotalWaitingData += packet.Length;

            LinkedListNode<EnetIncomingCommand> node = new LinkedListNode<EnetIncomingCommand>(queued);
            if (currentCommand == null)
            {
                if (command.CommandNumber == (byte)EnetProtocolCommand.SendUnsequenced)
                    channel.IncomingUnreliableCommands.AddFirst(node);
                else if (IsReliableIncomingCommand(command))
                    channel.IncomingReliableCommands.AddFirst(node);
                else
                    channel.IncomingUnreliableCommands.AddFirst(node);
            }
            else
            {
                LinkedList<EnetIncomingCommand> target = IsReliableIncomingCommand(command)
                    ? channel.IncomingReliableCommands
                    : channel.IncomingUnreliableCommands;
                target.AddAfter(currentCommand, node);
            }

            if (IsReliableIncomingCommand(command))
                DispatchIncomingReliableCommands(channel, queued);
            else
                DispatchIncomingUnreliableCommands(channel, queued);

            return queued;
        }

        private static bool IsReliableIncomingCommand(EnetCommand command)
        {
            byte number = command.CommandNumber;
            return number == (byte)EnetProtocolCommand.SendFragment || number == (byte)EnetProtocolCommand.SendReliable;
        }

        private static EnetIncomingCommand DiscardIncoming(uint fragmentCount)
        {
            // ENet discards silently for non fragment commands and errors for fragments.
            return fragmentCount > 0 ? null : DummyIncomingCommand;
        }

        internal void DispatchIncomingReliableCommands(EnetChannel channel, EnetIncomingCommand queuedCommand)
        {
            LinkedList<EnetIncomingCommand> list = channel.IncomingReliableCommands;
            LinkedListNode<EnetIncomingCommand> currentCommand = list.First;

            while (currentCommand != null)
            {
                EnetIncomingCommand incomingCommand = currentCommand.Value;

                if (incomingCommand.FragmentsRemaining > 0 ||
                    incomingCommand.ReliableSequenceNumber != (ushort)(channel.IncomingReliableSequenceNumber + 1))
                    break;

                channel.IncomingReliableSequenceNumber = incomingCommand.ReliableSequenceNumber;

                if (incomingCommand.FragmentCount > 0)
                    channel.IncomingReliableSequenceNumber = (ushort)(channel.IncomingReliableSequenceNumber + incomingCommand.FragmentCount - 1);

                currentCommand = currentCommand.Next;
            }

            if (currentCommand == list.First) return;

            channel.IncomingUnreliableSequenceNumber = 0;

            while (list.First != null && list.First != currentCommand)
            {
                LinkedListNode<EnetIncomingCommand> node = list.First;
                list.RemoveFirst();
                DispatchedCommands.AddLast(node);
            }

            Host.MarkNeedsDispatch(this);

            if (channel.IncomingUnreliableCommands.Count != 0)
                DispatchIncomingUnreliableCommands(channel, queuedCommand);
        }

        internal void DispatchIncomingUnreliableCommands(EnetChannel channel, EnetIncomingCommand queuedCommand)
        {
            LinkedList<EnetIncomingCommand> list = channel.IncomingUnreliableCommands;
            LinkedListNode<EnetIncomingCommand> droppedCommand = list.First;
            LinkedListNode<EnetIncomingCommand> startCommand = list.First;
            LinkedListNode<EnetIncomingCommand> currentCommand = list.First;

            while (currentCommand != null)
            {
                EnetIncomingCommand incomingCommand = currentCommand.Value;

                if (incomingCommand.Command.CommandNumber == (byte)EnetProtocolCommand.SendUnsequenced)
                {
                    currentCommand = currentCommand.Next;
                    continue;
                }

                if (incomingCommand.ReliableSequenceNumber == channel.IncomingReliableSequenceNumber)
                {
                    if (incomingCommand.FragmentsRemaining <= 0)
                    {
                        channel.IncomingUnreliableSequenceNumber = incomingCommand.UnreliableSequenceNumber;
                        currentCommand = currentCommand.Next;
                        continue;
                    }

                    if (startCommand != currentCommand)
                    {
                        MoveRange(list, DispatchedCommands, startCommand, currentCommand.Previous);
                        Host.MarkNeedsDispatch(this);
                        droppedCommand = currentCommand;
                    }
                    else if (droppedCommand != currentCommand)
                    {
                        droppedCommand = currentCommand.Previous;
                    }
                }
                else
                {
                    int reliableWindow = incomingCommand.ReliableSequenceNumber / EnetProtocol.PeerReliableWindowSize;
                    int currentWindow = channel.IncomingReliableSequenceNumber / EnetProtocol.PeerReliableWindowSize;

                    if (incomingCommand.ReliableSequenceNumber < channel.IncomingReliableSequenceNumber)
                        reliableWindow += EnetProtocol.PeerReliableWindows;

                    if (reliableWindow >= currentWindow && reliableWindow < currentWindow + EnetProtocol.PeerFreeReliableWindows - 1)
                        break;

                    droppedCommand = currentCommand.Next;

                    if (startCommand != currentCommand)
                    {
                        MoveRange(list, DispatchedCommands, startCommand, currentCommand.Previous);
                        Host.MarkNeedsDispatch(this);
                    }
                }

                startCommand = currentCommand.Next;
                currentCommand = currentCommand.Next;
            }

            if (startCommand != currentCommand)
            {
                MoveRange(list, DispatchedCommands, startCommand, currentCommand == null ? list.Last : currentCommand.Previous);
                Host.MarkNeedsDispatch(this);
                droppedCommand = currentCommand;
            }

            RemoveIncomingCommands(list, list.First, droppedCommand, queuedCommand);
        }

        /// <summary>Moves the inclusive node range [first, lastInclusive] to another queue.</summary>
        private static void MoveRange(LinkedList<EnetIncomingCommand> source, LinkedList<EnetIncomingCommand> destination,
                                      LinkedListNode<EnetIncomingCommand> first, LinkedListNode<EnetIncomingCommand> lastInclusive)
        {
            if (first == null) return;

            LinkedListNode<EnetIncomingCommand> node = first;
            while (node != null)
            {
                bool stop = node == lastInclusive;
                LinkedListNode<EnetIncomingCommand> next = node.Next;
                source.Remove(node);
                destination.AddLast(node);
                if (stop) break;
                node = next;
            }
        }

        /// <summary>Drops incoming commands in [first, endExclusive) except the excluded one.</summary>
        internal void RemoveIncomingCommands(LinkedList<EnetIncomingCommand> queue,
                                             LinkedListNode<EnetIncomingCommand> first,
                                             LinkedListNode<EnetIncomingCommand> endExclusive,
                                             EnetIncomingCommand excludeCommand)
        {
            LinkedListNode<EnetIncomingCommand> currentCommand = first;

            while (currentCommand != null && currentCommand != endExclusive)
            {
                EnetIncomingCommand incomingCommand = currentCommand.Value;
                LinkedListNode<EnetIncomingCommand> next = currentCommand.Next;

                if (incomingCommand != excludeCommand)
                {
                    queue.Remove(currentCommand);

                    if (incomingCommand.Packet != null)
                    {
                        incomingCommand.Packet.ReferenceCount--;
                        TotalWaitingData -= Math.Min(TotalWaitingData, incomingCommand.Packet.Length);
                    }
                }

                currentCommand = next;
            }
        }

        /// <summary>Dequeues one dispatched command (ENet's enet_peer_receive).</summary>
        /// <param name="channelID">Receives the channel the payload arrived on.</param>
        /// <returns>The packet, or null when nothing is pending.</returns>
        internal EnetPacket Receive(out byte channelID)
        {
            channelID = 0;

            if (DispatchedCommands.First == null) return null;

            EnetIncomingCommand incomingCommand = DispatchedCommands.First.Value;
            DispatchedCommands.RemoveFirst();

            channelID = incomingCommand.Command.ChannelID;

            EnetPacket packet = incomingCommand.Packet;
            packet.ReferenceCount--;
            TotalWaitingData -= Math.Min(TotalWaitingData, packet.Length);

            return packet;
        }
    }
}
