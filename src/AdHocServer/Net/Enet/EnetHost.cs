using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace Dpt.AdHoc.Net.Enet
{
    /// <summary>
    /// A minimal but wire compatible ENet host: one UDP socket, a fixed array of
    /// <see cref="EnetPeer"/> slots and the ENet 1.3 protocol on top of it.
    ///
    /// Deliberately absent (all of them are optional in ENet and disabled by the
    /// PPSSPP client): compression, packet checksums, bandwidth throttling and the
    /// <c>ENET_PACKET_FLAG_NO_ALLOCATE</c> zero copy send path.
    ///
    /// The host is not thread safe by itself; the public methods take an internal
    /// lock so a single instance can be shared between the relay threads.
    /// </summary>
    public sealed class EnetHost : IDisposable
    {
        /// <summary>Collects at most one event per service pass, mirrors <c>ENetEvent*</c>.</summary>
        private sealed class EventSink
        {
            internal bool HasValue;
            internal EnetEvent Value;
        }

        private readonly object _sync = new object();
        private readonly EnetPeer[] _peers;
        private readonly int _peerCount;
        private readonly int _channelLimit;
        private readonly uint _incomingBandwidth;
        private readonly uint _outgoingBandwidth;
        private readonly uint _maximumPacketSize = EnetProtocol.HostDefaultMaximumPacketSize;
        private readonly LinkedList<EnetPeer> _dispatchQueue = new LinkedList<EnetPeer>();
        private readonly byte[] _packetData = new byte[EnetProtocol.MaximumMtu];
        private readonly byte[] _sendBuffer = new byte[EnetProtocol.SendBufferSize];
        private readonly LinkedList<EnetOutgoingCommand> _sentUnreliableCommands = new LinkedList<EnetOutgoingCommand>();

        private Socket _socket;
        private IPEndPoint _localEndPoint;
        private byte[] _receivedData;
        private int _receivedDataLength;
        private IPEndPoint _receivedAddress = new IPEndPoint(IPAddress.Any, 0);
        private uint _serviceTime;
        private uint _randomSeed;
        private int _headerFlags;
        private int _sendOffset;
        private int _commandCount;
        private bool _started;
        private readonly Queue<EnetEvent> _pendingEvents = new Queue<EnetEvent>();
        private const int MaxPendingEvents = 256;

        private uint _totalSentData;
        private uint _totalSentPackets;
        private uint _totalReceivedData;
        private uint _totalReceivedPackets;

        /// <summary>Creates a host with a fixed number of peer slots.</summary>
        /// <param name="peerCount">Number of simultaneous peers (1..4095).</param>
        /// <param name="channelLimit">Maximum channels honoured for incoming connections.</param>
        /// <param name="incomingBandwidth">Downstream bandwidth in bytes/s, 0 = unlimited.</param>
        /// <param name="outgoingBandwidth">Upstream bandwidth in bytes/s, 0 = unlimited.</param>
        public EnetHost(int peerCount, int channelLimit, uint incomingBandwidth, uint outgoingBandwidth)
        {
            if (peerCount < 1) peerCount = 1;
            if (peerCount > EnetProtocol.MaximumPeerID) peerCount = EnetProtocol.MaximumPeerID;

            if (channelLimit <= 0 || channelLimit > EnetProtocol.MaximumChannelCount)
                channelLimit = EnetProtocol.MaximumChannelCount;
            else if (channelLimit < EnetProtocol.MinimumChannelCount)
                channelLimit = EnetProtocol.MinimumChannelCount;

            _peerCount = peerCount;
            _channelLimit = channelLimit;
            _incomingBandwidth = incomingBandwidth;
            _outgoingBandwidth = outgoingBandwidth;
            MaximumWaitingData = EnetProtocol.HostDefaultMaximumWaitingData;
            Mtu = EnetProtocol.HostDefaultMtu;

            _randomSeed = unchecked((uint)Environment.TickCount * 2654435761u);
            _randomSeed ^= (uint)GetHashCode();

            _peers = new EnetPeer[peerCount];
            for (int i = 0; i < peerCount; i++) _peers[i] = new EnetPeer(this, i);
        }

        // ---- configuration ---------------------------------------------

        /// <summary>Maximum number of channels an incoming connection may request.</summary>
        public int ChannelLimit { get { return _channelLimit; } }

        /// <summary>Number of peer slots owned by the host.</summary>
        public int PeerCount { get { return _peerCount; } }

        /// <summary>True once the socket is open.</summary>
        public bool IsRunning { get { return _started; } }

        /// <summary>Local endpoint the socket is bound to, null when not started.</summary>
        public IPEndPoint LocalEndPoint { get { return _localEndPoint; } }

        /// <summary>Base protocol unit negotiated before the handshake.</summary>
        public uint MtuSize { get { return Mtu; } }

        /// <summary>Bytes sent so far (wraps, informational only).</summary>
        public uint TotalSentData { get { return _totalSentData; } }

        /// <summary>Datagrams sent so far.</summary>
        public uint TotalSentPackets { get { return _totalSentPackets; } }

        /// <summary>Bytes received so far.</summary>
        public uint TotalReceivedData { get { return _totalReceivedData; } }

        /// <summary>Datagrams received so far.</summary>
        public uint TotalReceivedPackets { get { return _totalReceivedPackets; } }

        internal uint Mtu { get; private set; }
        internal long MaximumWaitingData { get; private set; }
        internal uint TotalQueued { get; set; }
        internal int ConnectedPeerCount { get; set; }
        internal int BandwidthLimitedPeerCount { get; set; }

        /// <summary>Peers currently in <see cref="EnetPeerState.Connected"/>.</summary>
        public int ConnectedPeers { get { return ConnectedPeerCount; } }

        /// <summary>Snapshot of the peer slots (includes disconnected ones).</summary>
        /// <returns>A new array referencing the live peer objects.</returns>
        public EnetPeer[] GetPeers()
        {
            EnetPeer[] copy = new EnetPeer[_peerCount];
            Array.Copy(_peers, copy, _peerCount);
            return copy;
        }

        // ---- lifecycle -------------------------------------------------

        /// <summary>Opens the UDP socket.</summary>
        /// <param name="bind">Local endpoint, or null to leave the socket unbound like ENet does for clients.</param>
        /// <returns>True when the socket is ready.</returns>
        public bool Start(IPEndPoint bind)
        {
            lock (_sync)
            {
                if (_started) return true;

                Socket socket = null;
                try
                {
                    socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    if (bind != null) socket.Bind(bind);

                    TrySetOption(socket, SocketOptionName.Broadcast, true);
                    TrySetOption(socket, SocketOptionName.ReceiveBuffer, EnetProtocol.HostReceiveBufferSize);
                    TrySetOption(socket, SocketOptionName.SendBuffer, EnetProtocol.HostSendBufferSize);

                    socket.Blocking = false;
                    _socket = socket;
                    _localEndPoint = socket.LocalEndPoint as IPEndPoint;
                    _started = true;
                    EnetLog.Info("host started on " + Describe(_localEndPoint));
                    return true;
                }
                catch (Exception ex)
                {
                    EnetLog.Error("cannot open UDP socket: " + ex.Message);
                    if (socket != null)
                    {
                        try { socket.Close(); } catch { }
                    }
                    return false;
                }
            }
        }

        /// <summary>Closes the socket and frees every peer slot.</summary>
        public void Stop()
        {
            lock (_sync)
            {
                if (!_started && _socket == null) return;

                _started = false;
                _pendingEvents.Clear();
                _dispatchQueue.Clear();

                for (int i = 0; i < _peerCount; i++) _peers[i].Reset();

                Socket socket = _socket;
                _socket = null;
                if (socket != null)
                {
                    try { socket.Close(); } catch { }
                }
                EnetLog.Info("host stopped");
            }
        }

        /// <summary>Closes the socket and frees every peer slot.</summary>
        public void Dispose()
        {
            Stop();
        }

        private static void TrySetOption(Socket socket, SocketOptionName option, int value)
        {
            try { socket.SetSocketOption(SocketOptionLevel.Socket, option, value); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        private static void TrySetOption(Socket socket, SocketOptionName option, bool value)
        {
            try { socket.SetSocketOption(SocketOptionLevel.Socket, option, value); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        // ---- event pump ------------------------------------------------

        /// <summary>
        /// Non blocking equivalent of <c>enet_host_service(host, &amp;event, 0)</c>.
        /// </summary>
        /// <returns>The next event, or null when nothing happened.</returns>
        public EnetEvent? Poll()
        {
            lock (_sync)
            {
                if (_pendingEvents.Count == 0) RunService();
                if (_pendingEvents.Count == 0) return null;
                return _pendingEvents.Dequeue();
            }
        }

        /// <summary>Non blocking event pump with an out parameter.</summary>
        /// <param name="value">Receives the event when the call returns true.</param>
        /// <returns>True when an event was produced.</returns>
        public bool TryPoll(out EnetEvent value)
        {
            EnetEvent? result = Poll();
            if (result.HasValue)
            {
                value = result.Value;
                return true;
            }
            value = default(EnetEvent);
            return false;
        }

        /// <summary>
        /// Runs one service pass without waiting for an event. Safe to call in a loop;
        /// produced events are queued until <see cref="Poll"/> consumes them.
        /// </summary>
        public void Service()
        {
            lock (_sync)
            {
                RunService();
            }
        }

        /// <summary>Sends everything that is queued right now (ENet's enet_host_flush).</summary>
        public void Flush()
        {
            lock (_sync)
            {
                if (!_started) return;
                _serviceTime = TimeNow();
                SendOutgoingCommands(null, false);
            }
        }

        private void RunService()
        {
            if (!_started) return;

            // Never grow the queue without bound when the caller forgets to poll.
            if (_pendingEvents.Count >= MaxPendingEvents) return;

            _serviceTime = TimeNow();

            EventSink sink = new EventSink();

            if (DispatchIncomingCommands(sink) == 1)
            {
                _pendingEvents.Enqueue(sink.Value);
                return;
            }

            if (SendOutgoingCommands(sink, true) == 1)
            {
                _pendingEvents.Enqueue(sink.Value);
                return;
            }

            if (ReceiveIncomingCommands(sink) == 1)
            {
                _pendingEvents.Enqueue(sink.Value);
                return;
            }

            if (SendOutgoingCommands(sink, true) == 1)
            {
                _pendingEvents.Enqueue(sink.Value);
                return;
            }

            if (DispatchIncomingCommands(sink) == 1) _pendingEvents.Enqueue(sink.Value);
        }

        // ---- public connection API -------------------------------------

        /// <summary>Starts a connection attempt (ENet's enet_host_connect).</summary>
        /// <param name="remote">Remote endpoint.</param>
        /// <param name="channels">Requested channel count.</param>
        /// <returns>The peer in <see cref="EnetPeerState.Connecting"/>, or null when no slot is free.</returns>
        public EnetPeer Connect(IPEndPoint remote, int channels)
        {
            if (remote == null) throw new ArgumentNullException("remote");

            lock (_sync)
            {
                if (!_started) return null;

                if (channels < EnetProtocol.MinimumChannelCount) channels = EnetProtocol.MinimumChannelCount;
                else if (channels > EnetProtocol.MaximumChannelCount) channels = EnetProtocol.MaximumChannelCount;

                EnetPeer peer = null;
                for (int i = 0; i < _peerCount; i++)
                {
                    if (_peers[i].PeerState == EnetPeerState.Disconnected)
                    {
                        peer = _peers[i];
                        break;
                    }
                }

                if (peer == null) return null;

                peer.AllocateChannels(channels);
                peer.PeerState = EnetPeerState.Connecting;
                peer.SetAddress(remote);
                peer.ConnectID = NextRandom();
                peer.Mtu = Mtu;

                if (_outgoingBandwidth == 0)
                {
                    peer.WindowSize = EnetProtocol.MaximumWindowSize;
                }
                else
                {
                    peer.WindowSize = (_outgoingBandwidth / EnetProtocol.PeerWindowSizeScale) * EnetProtocol.MinimumWindowSize;
                }

                if (peer.WindowSize < EnetProtocol.MinimumWindowSize) peer.WindowSize = EnetProtocol.MinimumWindowSize;
                else if (peer.WindowSize > EnetProtocol.MaximumWindowSize) peer.WindowSize = EnetProtocol.MaximumWindowSize;

                EnetCommand command = new EnetCommand();
                command.Command = (byte)((byte)EnetProtocolCommand.Connect | EnetProtocol.CommandFlagAcknowledge);
                command.ChannelID = 0xFF;
                command.OutgoingPeerID = (ushort)peer.Id;
                command.IncomingSessionID = peer.IncomingSessionID;
                command.OutgoingSessionID = peer.OutgoingSessionID;
                command.Mtu = peer.Mtu;
                command.WindowSize = peer.WindowSize;
                command.ChannelCount = (uint)channels;
                command.IncomingBandwidth = _incomingBandwidth;
                command.OutgoingBandwidth = _outgoingBandwidth;
                command.PacketThrottleInterval = peer.PacketThrottleInterval;
                command.PacketThrottleAcceleration = peer.PacketThrottleAcceleration;
                command.PacketThrottleDeceleration = peer.PacketThrottleDeceleration;
                command.ConnectID = peer.ConnectID;
                command.Data = 0;

                peer.QueueOutgoingCommand(command, null, 0, 0);

                EnetLog.Debug("connect -> " + remote + " channels=" + channels + " connectID=" + peer.ConnectID);
                return peer;
            }
        }

        /// <summary>
        /// Queues payload for delivery. <paramref name="reliable"/> selects between
        /// SEND_RELIABLE and SEND_UNSEQUENCED, which is exactly what the PPSSPP
        /// postoffice client uses.
        /// </summary>
        /// <param name="peer">Destination peer.</param>
        /// <param name="data">Payload buffer.</param>
        /// <param name="offset">Offset of the payload inside <paramref name="data"/>.</param>
        /// <param name="count">Payload length.</param>
        /// <param name="channel">Channel index.</param>
        /// <param name="reliable">True for reliable delivery, false for unsequenced.</param>
        /// <returns>True when the packet was queued.</returns>
        public bool Send(EnetPeer peer, byte[] data, int offset, int count, int channel, bool reliable)
        {
            EnetPacketFlags flags = reliable ? EnetPacketFlags.Reliable : EnetPacketFlags.Unsequenced;
            return SendPacket(peer, data, offset, count, channel, flags);
        }

        /// <summary>Queues payload as SEND_UNRELIABLE (sequenced but not retransmitted).</summary>
        /// <param name="peer">Destination peer.</param>
        /// <param name="data">Payload buffer.</param>
        /// <param name="offset">Offset of the payload inside <paramref name="data"/>.</param>
        /// <param name="count">Payload length.</param>
        /// <param name="channel">Channel index.</param>
        /// <returns>True when the packet was queued.</returns>
        public bool SendUnreliable(EnetPeer peer, byte[] data, int offset, int count, int channel)
        {
            return SendPacket(peer, data, offset, count, channel, EnetPacketFlags.None);
        }

        /// <summary>Queues payload with an explicit flag set (advanced use).</summary>
        /// <param name="peer">Destination peer.</param>
        /// <param name="data">Payload buffer.</param>
        /// <param name="offset">Offset of the payload inside <paramref name="data"/>.</param>
        /// <param name="count">Payload length.</param>
        /// <param name="channel">Channel index.</param>
        /// <param name="flags">Delivery flags.</param>
        /// <returns>True when the packet was queued.</returns>
        public bool SendPacket(EnetPeer peer, byte[] data, int offset, int count, int channel, EnetPacketFlags flags)
        {
            if (peer == null) throw new ArgumentNullException("peer");
            if (data == null) throw new ArgumentNullException("data");
            if (offset < 0) throw new ArgumentOutOfRangeException("offset");
            if (count < 0) throw new ArgumentOutOfRangeException("count");
            if (offset + count > data.Length) throw new ArgumentOutOfRangeException("count");

            lock (_sync)
            {
                if (!_started) return false;
                return PeerSend(peer, data, offset, count, channel, flags);
            }
        }

        private bool PeerSend(EnetPeer peer, byte[] data, int offset, int count, int channel, EnetPacketFlags flags)
        {
            if (peer.PeerState != EnetPeerState.Connected ||
                channel < 0 || channel >= peer.ChannelCount ||
                count > _maximumPacketSize)
                return false;

            EnetChannel enetChannel = peer.Channel(channel);
            int fragmentLength = (int)peer.Mtu - EnetProtocol.HeaderSize -
                                 EnetProtocol.CommandSize((byte)EnetProtocolCommand.SendFragment);
            if (fragmentLength <= 0) return false;

            if (count > fragmentLength)
            {
                uint fragmentCount = (uint)((count + fragmentLength - 1) / fragmentLength);
                if (fragmentCount > EnetProtocol.MaximumFragmentCount) return false;

                byte commandNumber;
                ushort startSequenceNumber;
                bool isUnreliableFragment = (flags & (EnetPacketFlags.Reliable | EnetPacketFlags.UnreliableFragment)) ==
                                            EnetPacketFlags.UnreliableFragment &&
                                            enetChannel.OutgoingUnreliableSequenceNumber < 0xFFFF;

                if (isUnreliableFragment)
                {
                    commandNumber = (byte)EnetProtocolCommand.SendUnreliableFragment;
                    startSequenceNumber = (ushort)(enetChannel.OutgoingUnreliableSequenceNumber + 1);
                }
                else
                {
                    commandNumber = (byte)((byte)EnetProtocolCommand.SendFragment | EnetProtocol.CommandFlagAcknowledge);
                    startSequenceNumber = (ushort)(enetChannel.OutgoingReliableSequenceNumber + 1);
                }

                EnetPacket packet = new EnetPacket(data, offset, count, flags);

                int fragmentOffset = 0;
                for (uint fragmentNumber = 0; fragmentOffset < count; fragmentNumber++)
                {
                    if (count - fragmentOffset < fragmentLength) fragmentLength = count - fragmentOffset;

                    EnetCommand fragment = new EnetCommand();
                    fragment.Command = commandNumber;
                    fragment.ChannelID = (byte)channel;
                    fragment.StartSequenceNumber = startSequenceNumber;
                    fragment.DataLength = (ushort)fragmentLength;
                    fragment.FragmentCount = fragmentCount;
                    fragment.FragmentNumber = fragmentNumber;
                    fragment.TotalLength = (uint)count;
                    fragment.FragmentOffset = (uint)fragmentOffset;

                    peer.QueueOutgoingCommand(fragment, packet, (uint)fragmentOffset, (ushort)fragmentLength);

                    fragmentOffset += fragmentLength;
                }

                return true;
            }

            EnetCommand command = new EnetCommand();
            command.ChannelID = (byte)channel;

            if ((flags & (EnetPacketFlags.Reliable | EnetPacketFlags.Unsequenced)) == EnetPacketFlags.Unsequenced)
            {
                command.Command = (byte)((byte)EnetProtocolCommand.SendUnsequenced | EnetProtocol.CommandFlagUnsequenced);
                command.DataLength = (ushort)count;
            }
            else if ((flags & EnetPacketFlags.Reliable) != 0 || enetChannel.OutgoingUnreliableSequenceNumber >= 0xFFFF)
            {
                command.Command = (byte)((byte)EnetProtocolCommand.SendReliable | EnetProtocol.CommandFlagAcknowledge);
                command.DataLength = (ushort)count;
            }
            else
            {
                command.Command = (byte)EnetProtocolCommand.SendUnreliable;
                command.DataLength = (ushort)count;
            }

            EnetPacket plain = new EnetPacket(data, offset, count, flags);
            peer.QueueOutgoingCommand(command, plain, 0, (ushort)count);
            return true;
        }

        /// <summary>Requests a disconnection.</summary>
        /// <param name="peer">Peer to disconnect.</param>
        /// <param name="now">True to send an unsequenced DISCONNECT and reset immediately.</param>
        public void Disconnect(EnetPeer peer, bool now)
        {
            if (peer == null) return;

            lock (_sync)
            {
                if (!_started) return;
                if (now) PeerDisconnectNow(peer, 0);
                else PeerDisconnect(peer, 0);
            }
        }

        /// <summary>Adjusts the timeout tuning of a peer (ENet's enet_peer_timeout).</summary>
        /// <param name="peer">Peer to tune.</param>
        /// <param name="limit">Attempts limit, 0 keeps the default.</param>
        /// <param name="minimum">Minimum time in ms before dropping, 0 keeps the default.</param>
        /// <param name="maximum">Maximum time in ms before dropping, 0 keeps the default.</param>
        public void SetPeerTimeout(EnetPeer peer, uint limit, uint minimum, uint maximum)
        {
            if (peer == null) return;
            lock (_sync)
            {
                peer.TimeoutLimit = limit != 0 ? limit : EnetProtocol.PeerTimeoutLimit;
                peer.TimeoutMinimum = minimum != 0 ? minimum : EnetProtocol.PeerTimeoutMinimum;
                peer.TimeoutMaximum = maximum != 0 ? maximum : EnetProtocol.PeerTimeoutMaximum;
            }
        }

        /// <summary>Adjusts how often an idle peer is pinged (ENet's enet_peer_ping_interval).</summary>
        /// <param name="peer">Peer to tune.</param>
        /// <param name="intervalMs">Interval in milliseconds, 0 keeps the default.</param>
        public void SetPeerPingInterval(EnetPeer peer, uint intervalMs)
        {
            if (peer == null) return;
            lock (_sync)
            {
                peer.PingInterval = intervalMs != 0 ? intervalMs : EnetProtocol.PeerPingInterval;
            }
        }

        // ---- internal helpers used by EnetPeer -------------------------

        internal void MarkNeedsDispatch(EnetPeer peer)
        {
            if (peer.NeedsDispatch) return;
            _dispatchQueue.AddLast(peer);
            peer.NeedsDispatch = true;
        }

        internal void RemoveFromDispatchQueue(EnetPeer peer)
        {
            _dispatchQueue.Remove(peer);
        }

        // ---- state transitions -----------------------------------------

        private void ChangePeerState(EnetPeer peer, EnetPeerState state)
        {
            if (state == EnetPeerState.Connected || state == EnetPeerState.DisconnectLater)
                peer.OnConnect();
            else
                peer.OnDisconnect();

            peer.PeerState = state;
        }

        private void DispatchPeerState(EnetPeer peer, EnetPeerState state)
        {
            ChangePeerState(peer, state);
            MarkNeedsDispatch(peer);
        }

        private void NotifyConnect(EnetPeer peer, EventSink sink)
        {
            if (sink != null)
            {
                ChangePeerState(peer, EnetPeerState.Connected);
                sink.HasValue = true;
                sink.Value = EnetEvent.Create(EnetEventType.Connect, peer);
                sink.Value.Data = peer.EventData;
            }
            else
            {
                DispatchPeerState(peer, peer.PeerState == EnetPeerState.Connecting
                    ? EnetPeerState.ConnectionSucceeded
                    : EnetPeerState.ConnectionPending);
            }
        }

        private void NotifyDisconnect(EnetPeer peer, EventSink sink, bool isTimeout)
        {
            if (peer.PeerState != EnetPeerState.Connecting && peer.PeerState < EnetPeerState.ConnectionSucceeded)
            {
                peer.Reset();
            }
            else if (sink != null)
            {
                sink.HasValue = true;
                sink.Value = EnetEvent.Create(isTimeout ? EnetEventType.Timeout : EnetEventType.Disconnect, peer);
                sink.Value.Data = 0;
                peer.Reset();
            }
            else
            {
                peer.EventData = 0;
                peer.EventIsTimeout = isTimeout;
                DispatchPeerState(peer, EnetPeerState.Zombie);
            }
        }

        // ---- peer disconnect -------------------------------------------

        private void PeerDisconnect(EnetPeer peer, uint data)
        {
            if (peer.PeerState == EnetPeerState.Disconnecting ||
                peer.PeerState == EnetPeerState.Disconnected ||
                peer.PeerState == EnetPeerState.AcknowledgingDisconnect ||
                peer.PeerState == EnetPeerState.Zombie)
                return;

            peer.ResetQueues();

            EnetCommand command = new EnetCommand();
            command.Command = (byte)EnetProtocolCommand.Disconnect;
            command.ChannelID = 0xFF;
            command.Data = data;

            if (peer.PeerState == EnetPeerState.Connected || peer.PeerState == EnetPeerState.DisconnectLater)
                command.Command |= EnetProtocol.CommandFlagAcknowledge;
            else
                command.Command |= EnetProtocol.CommandFlagUnsequenced;

            peer.QueueOutgoingCommand(command, null, 0, 0);

            if (peer.PeerState == EnetPeerState.Connected || peer.PeerState == EnetPeerState.DisconnectLater)
            {
                peer.OnDisconnect();
                peer.PeerState = EnetPeerState.Disconnecting;
            }
            else
            {
                Flush();
                peer.Reset();
            }
        }

        private void PeerDisconnectNow(EnetPeer peer, uint data)
        {
            if (peer.PeerState == EnetPeerState.Disconnected) return;

            if (peer.PeerState != EnetPeerState.Zombie && peer.PeerState != EnetPeerState.Disconnecting)
            {
                peer.ResetQueues();

                EnetCommand command = new EnetCommand();
                command.Command = (byte)((byte)EnetProtocolCommand.Disconnect | EnetProtocol.CommandFlagUnsequenced);
                command.ChannelID = 0xFF;
                command.Data = data;

                peer.QueueOutgoingCommand(command, null, 0, 0);
                Flush();
            }

            peer.Reset();
        }

        private void PeerPing(EnetPeer peer)
        {
            if (peer.PeerState != EnetPeerState.Connected) return;

            EnetCommand command = new EnetCommand();
            command.Command = (byte)((byte)EnetProtocolCommand.Ping | EnetProtocol.CommandFlagAcknowledge);
            command.ChannelID = 0xFF;
            peer.QueueOutgoingCommand(command, null, 0, 0);
        }

        private static void PeerThrottle(EnetPeer peer, uint roundTripTime)
        {
            if (peer.LastRoundTripTime <= peer.LastRoundTripTimeVariance)
            {
                peer.PacketThrottle = peer.PacketThrottleLimit;
                return;
            }

            if (roundTripTime <= peer.LastRoundTripTime)
            {
                peer.PacketThrottle += peer.PacketThrottleAcceleration;
                if (peer.PacketThrottle > peer.PacketThrottleLimit)
                    peer.PacketThrottle = peer.PacketThrottleLimit;
                return;
            }

            if (roundTripTime > peer.LastRoundTripTime + 2 * peer.LastRoundTripTimeVariance)
            {
                if (peer.PacketThrottle > peer.PacketThrottleDeceleration)
                    peer.PacketThrottle -= peer.PacketThrottleDeceleration;
                else
                    peer.PacketThrottle = 0;
            }
        }

        // ---- outgoing side ---------------------------------------------

        private int SendOutgoingCommands(EventSink sink, bool checkForTimeouts)
        {
            if (_socket == null) return 0;

            _sentUnreliableCommands.Clear();
            int continueSendingPass = 0;

            for (int sendPass = 0; sendPass <= continueSendingPass; sendPass++)
            {
                for (int i = 0; i < _peerCount; i++)
                {
                    EnetPeer peer = _peers[i];

                    if (peer.PeerState == EnetPeerState.Disconnected || peer.PeerState == EnetPeerState.Zombie)
                        continue;
                    if (sendPass > 0 && !peer.ContinueSending)
                        continue;

                    bool wantContinue;
                    int result = SendPeerCommands(peer, sink, checkForTimeouts, out wantContinue);
                    if (result == 1) return 1;
                    if (result < 0) return -1;
                    if (wantContinue) continueSendingPass = sendPass + 1;
                }
            }

            return 0;
        }

        /// <summary>Builds and sends one datagram for a single peer.</summary>
        private int SendPeerCommands(EnetPeer peer, EventSink sink, bool checkForTimeouts, out bool wantContinue)
        {
            wantContinue = false;
            peer.ContinueSending = false;

            _headerFlags = 0;
            _commandCount = 0;
            _sendOffset = EnetProtocol.HeaderSize;

            if (peer.Acknowledgements.Count != 0)
                SendAcknowledgements(peer);

            if (checkForTimeouts &&
                peer.SentReliableCommands.Count != 0 &&
                !EnetProtocol.TimeLess(_serviceTime, peer.NextTimeout) &&
                CheckTimeouts(peer, sink) == 1)
            {
                wantContinue = peer.ContinueSending;
                if (sink != null && sink.HasValue) return 1;
                return 0;
            }

            bool queueEmpty = peer.OutgoingCommands.Count == 0 && peer.OutgoingSendReliableCommands.Count == 0;
            if ((queueEmpty || CheckOutgoingCommands(peer) != 0) &&
                peer.SentReliableCommands.Count == 0 &&
                EnetProtocol.TimeDifference(_serviceTime, peer.LastReceiveTime) >= peer.PingInterval &&
                (int)peer.Mtu - _sendOffset >= EnetProtocol.CommandHeaderSize)
            {
                PeerPing(peer);
                CheckOutgoingCommands(peer);
            }

            if (_commandCount == 0)
            {
                wantContinue = peer.ContinueSending;
                return 0;
            }

            UpdatePacketLoss(peer);

            int headerLength;
            if ((_headerFlags & EnetProtocol.HeaderFlagSentTime) != 0)
            {
                EnetProtocol.WriteUInt16(_sendBuffer, 2, (ushort)(_serviceTime & 0xFFFF));
                headerLength = EnetProtocol.HeaderSize;
            }
            else
            {
                headerLength = EnetProtocol.HeaderPeerIDSize;
            }

            int peerIDField = peer.OutgoingPeerID;
            if (peer.OutgoingPeerID < EnetProtocol.MaximumPeerID)
                peerIDField |= peer.OutgoingSessionID << EnetProtocol.HeaderSessionShift;
            peerIDField |= _headerFlags;

            if (headerLength != EnetProtocol.HeaderSize && _sendOffset > EnetProtocol.HeaderSize)
            {
                Buffer.BlockCopy(_sendBuffer, EnetProtocol.HeaderSize, _sendBuffer,
                                 EnetProtocol.HeaderPeerIDSize, _sendOffset - EnetProtocol.HeaderSize);
                _sendOffset -= EnetProtocol.HeaderSize - EnetProtocol.HeaderPeerIDSize;
            }

            EnetProtocol.WriteUInt16(_sendBuffer, 0, (ushort)peerIDField);

            peer.LastSendTime = _serviceTime;

            IPEndPoint address = peer.Address;
            if (address != null)
            {
                try
                {
                    int sent = _socket.SendTo(_sendBuffer, 0, _sendOffset, SocketFlags.None, address);
                    _totalSentData += (uint)sent;
                    _totalSentPackets++;
                }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode != SocketError.WouldBlock &&
                        ex.SocketErrorCode != SocketError.ConnectionReset &&
                        ex.SocketErrorCode != SocketError.MessageSize)
                    {
                        EnetLog.Warn("send to " + address + " failed: " + ex.SocketErrorCode);
                    }
                }
                catch (ObjectDisposedException)
                {
                    wantContinue = peer.ContinueSending;
                    return -1;
                }
            }

            RemoveSentUnreliableCommands(peer);

            wantContinue = peer.ContinueSending;
            return 0;
        }

        private void UpdatePacketLoss(EnetPeer peer)
        {
            if (peer.PacketLossEpoch == 0)
            {
                peer.PacketLossEpoch = _serviceTime;
                return;
            }

            if (EnetProtocol.TimeDifference(_serviceTime, peer.PacketLossEpoch) < EnetProtocol.PeerPacketLossInterval ||
                peer.PacketsSent == 0)
                return;

            uint packetLoss = peer.PacketsLost * EnetProtocol.PeerPacketLossScale / peer.PacketsSent;
            peer.PacketLossVariance = (peer.PacketLossVariance * 3 + AbsDifference(packetLoss, peer.PacketLoss)) / 4;
            peer.PacketLoss = (peer.PacketLoss * 7 + packetLoss) / 8;
            peer.PacketLossEpoch = _serviceTime;
            peer.PacketsSent = 0;
            peer.PacketsLost = 0;
        }

        private static uint AbsDifference(uint a, uint b)
        {
            return a > b ? a - b : b - a;
        }

        private void SendAcknowledgements(EnetPeer peer)
        {
            LinkedListNode<EnetAcknowledgement> current = peer.Acknowledgements.First;

            while (current != null)
            {
                LinkedListNode<EnetAcknowledgement> next = current.Next;

                if (_commandCount >= EnetProtocol.MaximumPacketCommands ||
                    (int)peer.Mtu - _sendOffset < EnetProtocol.CommandSize((byte)EnetProtocolCommand.Acknowledge))
                {
                    peer.ContinueSending = true;
                    break;
                }

                EnetAcknowledgement acknowledgement = current.Value;

                EnetCommand command = new EnetCommand();
                command.Command = (byte)EnetProtocolCommand.Acknowledge;
                command.ChannelID = acknowledgement.Command.ChannelID;
                command.ReliableSequenceNumber = acknowledgement.Command.ReliableSequenceNumber;
                command.ReceivedReliableSequenceNumber = acknowledgement.Command.ReliableSequenceNumber;
                command.ReceivedSentTime = (ushort)acknowledgement.SentTime;

                if (acknowledgement.Command.CommandNumber == (byte)EnetProtocolCommand.Disconnect)
                    DispatchPeerState(peer, EnetPeerState.Zombie);

                peer.Acknowledgements.Remove(current);

                EnetProtocol.WriteCommand(_sendBuffer, _sendOffset, command);
                _sendOffset += EnetProtocol.CommandSize((byte)EnetProtocolCommand.Acknowledge);
                _commandCount++;

                current = next;
            }
        }

        private int CheckOutgoingCommands(EnetPeer peer)
        {
            EnetChannel channel = null;
            int reliableWindow = 0;
            bool windowWrap = false;
            bool canPing = true;

            LinkedListNode<EnetOutgoingCommand> currentCommand = peer.OutgoingCommands.First;
            LinkedListNode<EnetOutgoingCommand> currentSendReliableCommand = peer.OutgoingSendReliableCommands.First;

            while (true)
            {
                LinkedListNode<EnetOutgoingCommand> outgoingNode;
                LinkedListNode<EnetOutgoingCommand> nextCommand;
                LinkedListNode<EnetOutgoingCommand> nextSendReliableCommand;
                bool fromSendReliable;

                if (currentCommand != null)
                {
                    if (currentSendReliableCommand != null &&
                        EnetProtocol.TimeLess(currentSendReliableCommand.Value.QueueTime, currentCommand.Value.QueueTime))
                    {
                        outgoingNode = currentSendReliableCommand;
                        nextSendReliableCommand = currentSendReliableCommand.Next;
                        nextCommand = currentCommand;
                        fromSendReliable = true;
                    }
                    else
                    {
                        outgoingNode = currentCommand;
                        nextCommand = currentCommand.Next;
                        nextSendReliableCommand = currentSendReliableCommand;
                        fromSendReliable = false;
                    }
                }
                else if (currentSendReliableCommand != null)
                {
                    outgoingNode = currentSendReliableCommand;
                    nextSendReliableCommand = currentSendReliableCommand.Next;
                    nextCommand = null;
                    fromSendReliable = true;
                }
                else
                {
                    break;
                }

                EnetOutgoingCommand outgoingCommand = outgoingNode.Value;
                currentCommand = nextCommand;
                currentSendReliableCommand = nextSendReliableCommand;

                if ((outgoingCommand.Command.Command & EnetProtocol.CommandFlagAcknowledge) != 0)
                {
                    channel = outgoingCommand.Command.ChannelID < peer.ChannelCount
                        ? peer.Channel(outgoingCommand.Command.ChannelID)
                        : null;
                    reliableWindow = outgoingCommand.ReliableSequenceNumber / EnetProtocol.PeerReliableWindowSize;

                    if (channel != null)
                    {
                        if (windowWrap)
                        {
                            continue;
                        }

                        if (outgoingCommand.SendAttempts < 1 &&
                            (outgoingCommand.ReliableSequenceNumber % EnetProtocol.PeerReliableWindowSize) == 0 &&
                            (channel.ReliableWindows[(reliableWindow + EnetProtocol.PeerReliableWindows - 1) % EnetProtocol.PeerReliableWindows] >=
                                EnetProtocol.PeerReliableWindowSize ||
                             (channel.UsedReliableWindows & ReliableWindowMask(reliableWindow)) != 0))
                        {
                            windowWrap = true;
                            currentSendReliableCommand = null;
                            continue;
                        }
                    }

                    if (outgoingCommand.Packet != null)
                    {
                        uint windowSize = (peer.PacketThrottle * peer.WindowSize) / EnetProtocol.PeerPacketThrottleScale;

                        if (peer.ReliableDataInTransit + outgoingCommand.FragmentLength > Math.Max(windowSize, peer.Mtu))
                        {
                            currentSendReliableCommand = null;
                            continue;
                        }
                    }

                    canPing = false;
                }

                int commandSize = EnetProtocol.CommandSize(outgoingCommand.Command.Command);
                int fragmentLength = outgoingCommand.FragmentLength;
                int available = (int)peer.Mtu - _sendOffset;

                if (_commandCount >= EnetProtocol.MaximumPacketCommands ||
                    available < commandSize ||
                    (outgoingCommand.Packet != null && available < commandSize + fragmentLength))
                {
                    peer.ContinueSending = true;
                    break;
                }

                if ((outgoingCommand.Command.Command & EnetProtocol.CommandFlagAcknowledge) != 0)
                {
                    if (channel != null && outgoingCommand.SendAttempts < 1)
                    {
                        channel.UsedReliableWindows |= (ushort)(1 << reliableWindow);
                        channel.ReliableWindows[reliableWindow]++;
                    }

                    outgoingCommand.SendAttempts++;

                    if (outgoingCommand.RoundTripTimeout == 0)
                        outgoingCommand.RoundTripTimeout = peer.RoundTripTime + 4 * peer.RoundTripTimeVariance;

                    if (peer.SentReliableCommands.Count == 0)
                        peer.NextTimeout = _serviceTime + outgoingCommand.RoundTripTimeout;

                    LinkedList<EnetOutgoingCommand> source = fromSendReliable
                        ? peer.OutgoingSendReliableCommands
                        : peer.OutgoingCommands;
                    source.Remove(outgoingNode);
                    peer.SentReliableCommands.AddLast(outgoingNode);

                    outgoingCommand.SentTime = _serviceTime;

                    _headerFlags |= EnetProtocol.HeaderFlagSentTime;

                    peer.ReliableDataInTransit += outgoingCommand.FragmentLength;
                }
                else
                {
                    if (outgoingCommand.Packet != null && outgoingCommand.FragmentOffset == 0)
                    {
                        peer.PacketThrottleCounter += EnetProtocol.PeerPacketThrottleCounter;
                        peer.PacketThrottleCounter %= EnetProtocol.PeerPacketThrottleScale;

                        if (peer.PacketThrottleCounter > peer.PacketThrottle)
                        {
                            ushort reliableSequenceNumber = outgoingCommand.ReliableSequenceNumber;
                            ushort unreliableSequenceNumber = outgoingCommand.UnreliableSequenceNumber;
                            LinkedListNode<EnetOutgoingCommand> dropNode = outgoingNode;

                            while (true)
                            {
                                EnetOutgoingCommand drop = dropNode.Value;
                                if (drop.Packet != null) drop.Packet.ReferenceCount--;

                                peer.OutgoingCommands.Remove(dropNode);

                                if (currentCommand == null) break;
                                if (currentCommand.Value.ReliableSequenceNumber != reliableSequenceNumber ||
                                    currentCommand.Value.UnreliableSequenceNumber != unreliableSequenceNumber)
                                    break;

                                dropNode = currentCommand;
                                currentCommand = currentCommand.Next;
                            }

                            continue;
                        }
                    }

                    LinkedList<EnetOutgoingCommand> source = fromSendReliable
                        ? peer.OutgoingSendReliableCommands
                        : peer.OutgoingCommands;
                    source.Remove(outgoingNode);

                    if (outgoingCommand.Packet != null)
                        _sentUnreliableCommands.AddLast(outgoingNode);
                }

                EnetProtocol.WriteCommand(_sendBuffer, _sendOffset, outgoingCommand.Command);
                _sendOffset += commandSize;
                _commandCount++;

                if (outgoingCommand.Packet != null)
                {
                    Buffer.BlockCopy(outgoingCommand.Packet.Data, (int)outgoingCommand.FragmentOffset,
                                     _sendBuffer, _sendOffset, fragmentLength);
                    _sendOffset += fragmentLength;
                }

                peer.PacketsSent++;
            }

            if (peer.PeerState == EnetPeerState.DisconnectLater &&
                !peer.HasOutgoingCommands() &&
                _sentUnreliableCommands.Count == 0)
            {
                PeerDisconnect(peer, peer.EventData);
            }

            return canPing ? 1 : 0;
        }

        /// <summary>Bit mask of the reliable windows that would collide with the given one.</summary>
        private static uint ReliableWindowMask(int reliableWindow)
        {
            const uint span = (1u << (EnetProtocol.PeerFreeReliableWindows + 2)) - 1;
            int shift = EnetProtocol.PeerReliableWindows - reliableWindow;
            return (span << reliableWindow) | (span >> shift);
        }

        private void RemoveSentUnreliableCommands(EnetPeer peer)
        {
            if (_sentUnreliableCommands.First == null) return;

            while (_sentUnreliableCommands.First != null)
            {
                EnetOutgoingCommand outgoingCommand = _sentUnreliableCommands.First.Value;
                _sentUnreliableCommands.RemoveFirst();

                if (outgoingCommand.Packet != null) outgoingCommand.Packet.ReferenceCount--;
            }

            if (peer.PeerState == EnetPeerState.DisconnectLater && !peer.HasOutgoingCommands())
                PeerDisconnect(peer, peer.EventData);
        }

        private int CheckTimeouts(EnetPeer peer, EventSink sink)
        {
            LinkedListNode<EnetOutgoingCommand> currentCommand = peer.SentReliableCommands.First;
            LinkedListNode<EnetOutgoingCommand> insertPosition = peer.OutgoingCommands.First;
            LinkedListNode<EnetOutgoingCommand> insertSendReliablePosition = peer.OutgoingSendReliableCommands.First;

            while (currentCommand != null)
            {
                EnetOutgoingCommand outgoingCommand = currentCommand.Value;
                LinkedListNode<EnetOutgoingCommand> next = currentCommand.Next;

                if (EnetProtocol.TimeDifference(_serviceTime, outgoingCommand.SentTime) < outgoingCommand.RoundTripTimeout)
                {
                    currentCommand = next;
                    continue;
                }

                if (peer.EarliestTimeout == 0 ||
                    EnetProtocol.TimeLess(outgoingCommand.SentTime, peer.EarliestTimeout))
                    peer.EarliestTimeout = outgoingCommand.SentTime;

                if (peer.EarliestTimeout != 0 &&
                    (EnetProtocol.TimeDifference(_serviceTime, peer.EarliestTimeout) >= peer.TimeoutMaximum ||
                     (AttemptScale(outgoingCommand.SendAttempts) >= peer.TimeoutLimit &&
                      EnetProtocol.TimeDifference(_serviceTime, peer.EarliestTimeout) >= peer.TimeoutMinimum)))
                {
                    NotifyDisconnect(peer, sink, true);
                    return 1;
                }

                peer.PacketsLost++;

                outgoingCommand.RoundTripTimeout *= 2;

                if (outgoingCommand.Packet != null)
                {
                    peer.ReliableDataInTransit -= outgoingCommand.FragmentLength;
                    MoveOutgoingNode(peer.SentReliableCommands, peer.OutgoingSendReliableCommands,
                                     currentCommand, insertSendReliablePosition);
                }
                else
                {
                    MoveOutgoingNode(peer.SentReliableCommands, peer.OutgoingCommands,
                                     currentCommand, insertPosition);
                }

                if (next != null && peer.SentReliableCommands.First == next)
                {
                    EnetOutgoingCommand head = next.Value;
                    peer.NextTimeout = head.SentTime + head.RoundTripTimeout;
                }

                currentCommand = next;
            }

            return 0;
        }

        private static uint AttemptScale(ushort sendAttempts)
        {
            if (sendAttempts == 0) return 0;
            if (sendAttempts >= 32) return 0xFFFFFFFFu;
            return 1u << (sendAttempts - 1);
        }

        private static void MoveOutgoingNode(LinkedList<EnetOutgoingCommand> source, LinkedList<EnetOutgoingCommand> destination,
                                             LinkedListNode<EnetOutgoingCommand> node,
                                             LinkedListNode<EnetOutgoingCommand> insertBefore)
        {
            source.Remove(node);
            if (insertBefore == null) destination.AddLast(node);
            else destination.AddBefore(insertBefore, node);
        }

        // ---- incoming side ---------------------------------------------

        private int ReceiveIncomingCommands(EventSink sink)
        {
            for (int packets = 0; packets < 256; packets++)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int receivedLength;

                try
                {
                    receivedLength = _socket.ReceiveFrom(_packetData, 0, _packetData.Length, SocketFlags.None, ref from);
                }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode == SocketError.WouldBlock ||
                        ex.SocketErrorCode == SocketError.ConnectionReset)
                        return 0;
                    if (ex.SocketErrorCode == SocketError.MessageSize ||
                        ex.SocketErrorCode == SocketError.Interrupted)
                        continue;
                    // Windows returns WSAEINVAL while a socket created the way ENet clients
                    // do (no bind) has not been implicitly bound by its first send yet.
                    if (ex.SocketErrorCode == SocketError.InvalidArgument)
                        return 0;
                    EnetLog.Warn("receive failed: " + ex.SocketErrorCode);
                    return -1;
                }
                catch (ObjectDisposedException)
                {
                    return 0;
                }

                if (receivedLength <= 0) return 0;

                IPEndPoint receivedEndPoint = from as IPEndPoint;
                if (receivedEndPoint == null) continue;

                _receivedAddress = receivedEndPoint;
                _receivedData = _packetData;
                _receivedDataLength = receivedLength;
                _totalReceivedData += (uint)receivedLength;
                _totalReceivedPackets++;

                if (HandleIncomingCommands(sink) == 1) return 1;
            }

            return 0;
        }

        private int HandleIncomingCommands(EventSink sink)
        {
            byte[] data = _receivedData;
            int length = _receivedDataLength;

            if (length < EnetProtocol.HeaderPeerIDSize) return 0;

            ushort peerID = EnetProtocol.ReadUInt16(data, 0);
            byte sessionID = (byte)((peerID & EnetProtocol.HeaderSessionMask) >> EnetProtocol.HeaderSessionShift);
            int flags = peerID & EnetProtocol.HeaderFlagMask;
            peerID = (ushort)(peerID & ~(EnetProtocol.HeaderFlagMask | EnetProtocol.HeaderSessionMask));

            int headerSize = (flags & EnetProtocol.HeaderFlagSentTime) != 0
                ? EnetProtocol.HeaderSize
                : EnetProtocol.HeaderPeerIDSize;

            if ((flags & EnetProtocol.HeaderFlagCompressed) != 0)
            {
                // We never enable compression, so a compressed datagram is a bug or a stranger.
                return 0;
            }

            EnetPeer peer;

            if (peerID == EnetProtocol.MaximumPeerID)
            {
                peer = null;
            }
            else if (peerID >= _peerCount)
            {
                return 0;
            }
            else
            {
                peer = _peers[peerID];

                if (peer.PeerState == EnetPeerState.Disconnected ||
                    peer.PeerState == EnetPeerState.Zombie ||
                    (!AddressEquals(peer.Address, _receivedAddress) &&
                     !(peer.Address != null && peer.Address.Address.Equals(IPAddress.Broadcast))) ||
                    (peer.OutgoingPeerID < EnetProtocol.MaximumPeerID && sessionID != peer.IncomingSessionID))
                    return 0;
            }

            if (peer != null)
            {
                peer.SetAddress(_receivedAddress);
                peer.IncomingDataTotal += (uint)length;
            }

            int currentData = headerSize;

            while (currentData < length)
            {
                if (currentData + EnetProtocol.CommandHeaderSize > length) break;

                byte commandNumber = (byte)(data[currentData] & EnetProtocol.CommandMask);
                if (commandNumber >= (byte)EnetProtocolCommand.Count) break;

                int commandSize = EnetProtocol.CommandSize(commandNumber);
                if (commandSize == 0 || currentData + commandSize > length) break;

                int commandOffset = currentData;
                currentData += commandSize;

                if (peer == null && commandNumber != (byte)EnetProtocolCommand.Connect) break;

                EnetCommand command = EnetProtocol.ReadCommand(data, commandOffset);
                if (command == null) break;

                switch ((EnetProtocolCommand)commandNumber)
                {
                    case EnetProtocolCommand.Acknowledge:
                        if (HandleAcknowledge(peer, command, sink) != 0) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.Connect:
                        if (peer != null) return FinishIncoming(sink);
                        peer = HandleConnect(command);
                        if (peer == null) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.VerifyConnect:
                        if (HandleVerifyConnect(peer, command, sink) != 0) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.Disconnect:
                        if (HandleDisconnect(peer, command) != 0) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.Ping:
                        if (HandlePing(peer) != 0) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.SendReliable:
                        if (HandleSendReliable(peer, command, ref currentData) != 0) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.SendUnreliable:
                        if (HandleSendUnreliable(peer, command, ref currentData) != 0) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.SendUnsequenced:
                        if (HandleSendUnsequenced(peer, command, ref currentData) != 0) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.SendFragment:
                        if (HandleSendFragment(peer, command, ref currentData) != 0) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.SendUnreliableFragment:
                        if (HandleSendUnreliableFragment(peer, command, ref currentData) != 0) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.BandwidthLimit:
                        if (HandleBandwidthLimit(peer, command) != 0) return FinishIncoming(sink);
                        break;

                    case EnetProtocolCommand.ThrottleConfigure:
                        if (HandleThrottleConfigure(peer, command) != 0) return FinishIncoming(sink);
                        break;

                    default:
                        return FinishIncoming(sink);
                }

                if (peer != null && (command.Command & EnetProtocol.CommandFlagAcknowledge) != 0)
                {
                    if ((flags & EnetProtocol.HeaderFlagSentTime) == 0) break;

                    ushort sentTime = EnetProtocol.ReadUInt16(data, 2);

                    switch (peer.PeerState)
                    {
                        case EnetPeerState.Disconnecting:
                        case EnetPeerState.AcknowledgingConnect:
                        case EnetPeerState.Disconnected:
                        case EnetPeerState.Zombie:
                            break;

                        case EnetPeerState.AcknowledgingDisconnect:
                            if (command.CommandNumber == (byte)EnetProtocolCommand.Disconnect)
                                peer.QueueAcknowledgement(command, sentTime);
                            break;

                        default:
                            peer.QueueAcknowledgement(command, sentTime);
                            break;
                    }
                }
            }

            return FinishIncoming(sink);
        }

        private static int FinishIncoming(EventSink sink)
        {
            return sink != null && sink.HasValue ? 1 : 0;
        }

        // ---- command handlers ------------------------------------------

        private EnetPeer HandleConnect(EnetCommand command)
        {
            uint channelCount = command.ChannelCount;

            if (channelCount < EnetProtocol.MinimumChannelCount || channelCount > EnetProtocol.MaximumChannelCount)
                return null;

            EnetPeer peer = null;
            int duplicatePeers = 0;

            for (int i = 0; i < _peerCount; i++)
            {
                EnetPeer currentPeer = _peers[i];

                if (currentPeer.PeerState == EnetPeerState.Disconnected)
                {
                    if (peer == null) peer = currentPeer;
                }
                else if (currentPeer.PeerState != EnetPeerState.Connecting &&
                         currentPeer.Address != null &&
                         currentPeer.Address.Address.Equals(_receivedAddress.Address))
                {
                    if (currentPeer.Address.Port == _receivedAddress.Port &&
                        currentPeer.ConnectID == command.ConnectID)
                        return null;

                    duplicatePeers++;
                }
            }

            if (peer == null || duplicatePeers >= DuplicatePeers) return null;

            if (channelCount > (uint)_channelLimit) channelCount = (uint)_channelLimit;

            peer.AllocateChannels((int)channelCount);
            peer.PeerState = EnetPeerState.AcknowledgingConnect;
            peer.ConnectID = command.ConnectID;
            peer.SetAddress(_receivedAddress);
            peer.Mtu = Mtu;
            peer.OutgoingPeerID = command.OutgoingPeerID;
            peer.IncomingBandwidth = command.IncomingBandwidth;
            peer.OutgoingBandwidth = command.OutgoingBandwidth;
            peer.PacketThrottleInterval = command.PacketThrottleInterval;
            peer.PacketThrottleAcceleration = command.PacketThrottleAcceleration;
            peer.PacketThrottleDeceleration = command.PacketThrottleDeceleration;
            peer.EventData = command.Data;

            byte incomingSessionID = command.IncomingSessionID == 0xFF ? peer.OutgoingSessionID : command.IncomingSessionID;
            incomingSessionID = (byte)((incomingSessionID + 1) & (EnetProtocol.HeaderSessionMask >> EnetProtocol.HeaderSessionShift));
            if (incomingSessionID == peer.OutgoingSessionID)
                incomingSessionID = (byte)((incomingSessionID + 1) & (EnetProtocol.HeaderSessionMask >> EnetProtocol.HeaderSessionShift));
            peer.OutgoingSessionID = incomingSessionID;

            byte outgoingSessionID = command.OutgoingSessionID == 0xFF ? peer.IncomingSessionID : command.OutgoingSessionID;
            outgoingSessionID = (byte)((outgoingSessionID + 1) & (EnetProtocol.HeaderSessionMask >> EnetProtocol.HeaderSessionShift));
            if (outgoingSessionID == peer.IncomingSessionID)
                outgoingSessionID = (byte)((outgoingSessionID + 1) & (EnetProtocol.HeaderSessionMask >> EnetProtocol.HeaderSessionShift));
            peer.IncomingSessionID = outgoingSessionID;

            uint mtu = command.Mtu;
            if (mtu < EnetProtocol.MinimumMtu) mtu = EnetProtocol.MinimumMtu;
            else if (mtu > EnetProtocol.MaximumMtu) mtu = EnetProtocol.MaximumMtu;
            if (mtu < peer.Mtu) peer.Mtu = mtu;

            if (_outgoingBandwidth == 0 && peer.IncomingBandwidth == 0)
                peer.WindowSize = EnetProtocol.MaximumWindowSize;
            else if (_outgoingBandwidth == 0 || peer.IncomingBandwidth == 0)
                peer.WindowSize = (Math.Max(_outgoingBandwidth, peer.IncomingBandwidth) / EnetProtocol.PeerWindowSizeScale) *
                                  EnetProtocol.MinimumWindowSize;
            else
                peer.WindowSize = (Math.Min(_outgoingBandwidth, peer.IncomingBandwidth) / EnetProtocol.PeerWindowSizeScale) *
                                  EnetProtocol.MinimumWindowSize;

            if (peer.WindowSize < EnetProtocol.MinimumWindowSize) peer.WindowSize = EnetProtocol.MinimumWindowSize;
            else if (peer.WindowSize > EnetProtocol.MaximumWindowSize) peer.WindowSize = EnetProtocol.MaximumWindowSize;

            uint windowSize;
            if (_incomingBandwidth == 0)
                windowSize = EnetProtocol.MaximumWindowSize;
            else
                windowSize = (_incomingBandwidth / EnetProtocol.PeerWindowSizeScale) * EnetProtocol.MinimumWindowSize;

            if (windowSize > command.WindowSize) windowSize = command.WindowSize;

            if (windowSize < EnetProtocol.MinimumWindowSize) windowSize = EnetProtocol.MinimumWindowSize;
            else if (windowSize > EnetProtocol.MaximumWindowSize) windowSize = EnetProtocol.MaximumWindowSize;

            EnetCommand verify = new EnetCommand();
            verify.Command = (byte)((byte)EnetProtocolCommand.VerifyConnect | EnetProtocol.CommandFlagAcknowledge);
            verify.ChannelID = 0xFF;
            verify.OutgoingPeerID = (ushort)peer.Id;
            verify.IncomingSessionID = incomingSessionID;
            verify.OutgoingSessionID = outgoingSessionID;
            verify.Mtu = peer.Mtu;
            verify.WindowSize = windowSize;
            verify.ChannelCount = channelCount;
            verify.IncomingBandwidth = _incomingBandwidth;
            verify.OutgoingBandwidth = _outgoingBandwidth;
            verify.PacketThrottleInterval = peer.PacketThrottleInterval;
            verify.PacketThrottleAcceleration = peer.PacketThrottleAcceleration;
            verify.PacketThrottleDeceleration = peer.PacketThrottleDeceleration;
            verify.ConnectID = peer.ConnectID;

            peer.QueueOutgoingCommand(verify, null, 0, 0);

            EnetLog.Debug("incoming connect from " + _receivedAddress + " channels=" + channelCount);
            return peer;
        }

        private int HandleAcknowledge(EnetPeer peer, EnetCommand command, EventSink sink)
        {
            if (peer.PeerState == EnetPeerState.Disconnected || peer.PeerState == EnetPeerState.Zombie)
                return 0;

            uint receivedSentTime = command.ReceivedSentTime;
            receivedSentTime |= _serviceTime & 0xFFFF0000;
            if ((receivedSentTime & 0x8000) > (_serviceTime & 0x8000))
                receivedSentTime = unchecked(receivedSentTime - 0x10000);

            if (EnetProtocol.TimeLess(_serviceTime, receivedSentTime)) return 0;

            uint roundTripTime = EnetProtocol.TimeDifference(_serviceTime, receivedSentTime);
            roundTripTime = Math.Max(roundTripTime, 1);

            if (peer.LastReceiveTime > 0)
            {
                PeerThrottle(peer, roundTripTime);

                peer.RoundTripTimeVariance -= peer.RoundTripTimeVariance / 4;

                if (roundTripTime >= peer.RoundTripTime)
                {
                    uint diff = roundTripTime - peer.RoundTripTime;
                    peer.RoundTripTimeVariance += diff / 4;
                    peer.RoundTripTime += diff / 8;
                }
                else
                {
                    uint diff = peer.RoundTripTime - roundTripTime;
                    peer.RoundTripTimeVariance += diff / 4;
                    peer.RoundTripTime -= diff / 8;
                }
            }
            else
            {
                peer.RoundTripTime = roundTripTime;
                peer.RoundTripTimeVariance = (roundTripTime + 1) / 2;
            }

            if (peer.RoundTripTime < peer.LowestRoundTripTime)
                peer.LowestRoundTripTime = peer.RoundTripTime;

            if (peer.RoundTripTimeVariance > peer.HighestRoundTripTimeVariance)
                peer.HighestRoundTripTimeVariance = peer.RoundTripTimeVariance;

            if (peer.PacketThrottleEpoch == 0 ||
                EnetProtocol.TimeDifference(_serviceTime, peer.PacketThrottleEpoch) >= peer.PacketThrottleInterval)
            {
                peer.LastRoundTripTime = peer.LowestRoundTripTime;
                peer.LastRoundTripTimeVariance = Math.Max(peer.HighestRoundTripTimeVariance, 1);
                peer.LowestRoundTripTime = peer.RoundTripTime;
                peer.HighestRoundTripTimeVariance = peer.RoundTripTimeVariance;
                peer.PacketThrottleEpoch = _serviceTime;
            }

            peer.LastReceiveTime = Math.Max(_serviceTime, 1);
            peer.EarliestTimeout = 0;

            EnetProtocolCommand commandNumber = RemoveSentReliableCommand(peer, command.ReceivedReliableSequenceNumber,
                                                                         command.ChannelID);

            switch (peer.PeerState)
            {
                case EnetPeerState.AcknowledgingConnect:
                    if (commandNumber != EnetProtocolCommand.VerifyConnect) return -1;
                    NotifyConnect(peer, sink);
                    break;

                case EnetPeerState.Disconnecting:
                    if (commandNumber != EnetProtocolCommand.Disconnect) return -1;
                    NotifyDisconnect(peer, sink, false);
                    break;

                case EnetPeerState.DisconnectLater:
                    if (!peer.HasOutgoingCommands()) PeerDisconnect(peer, peer.EventData);
                    break;

                default:
                    break;
            }

            return 0;
        }

        private EnetProtocolCommand RemoveSentReliableCommand(EnetPeer peer, ushort reliableSequenceNumber, byte channelID)
        {
            LinkedListNode<EnetOutgoingCommand> foundNode = null;
            bool wasSent = true;

            LinkedListNode<EnetOutgoingCommand> current = peer.SentReliableCommands.First;
            while (current != null)
            {
                if (current.Value.ReliableSequenceNumber == reliableSequenceNumber &&
                    current.Value.Command.ChannelID == channelID)
                {
                    foundNode = current;
                    break;
                }
                current = current.Next;
            }

            if (foundNode == null)
            {
                foundNode = FindSentReliableCommand(peer.OutgoingCommands, reliableSequenceNumber, channelID);
                if (foundNode == null)
                    foundNode = FindSentReliableCommand(peer.OutgoingSendReliableCommands, reliableSequenceNumber, channelID);

                wasSent = false;
            }

            if (foundNode == null) return EnetProtocolCommand.None;

            EnetOutgoingCommand outgoingCommand = foundNode.Value;

            if (channelID < peer.ChannelCount)
            {
                EnetChannel channel = peer.Channel(channelID);
                int reliableWindow = (int)(reliableSequenceNumber / (uint)EnetProtocol.PeerReliableWindowSize);

                if (channel.ReliableWindows[reliableWindow] > 0)
                {
                    channel.ReliableWindows[reliableWindow]--;

                    if (channel.ReliableWindows[reliableWindow] == 0)
                        channel.UsedReliableWindows &= (ushort)~(1 << reliableWindow);
                }
            }

            EnetProtocolCommand commandNumber = (EnetProtocolCommand)outgoingCommand.Command.CommandNumber;

            if (foundNode.List == peer.SentReliableCommands) peer.SentReliableCommands.Remove(foundNode);
            else if (foundNode.List == peer.OutgoingCommands) peer.OutgoingCommands.Remove(foundNode);
            else if (foundNode.List == peer.OutgoingSendReliableCommands) peer.OutgoingSendReliableCommands.Remove(foundNode);

            if (outgoingCommand.Packet != null)
            {
                if (wasSent) peer.ReliableDataInTransit -= outgoingCommand.FragmentLength;
                outgoingCommand.Packet.ReferenceCount--;
            }

            if (peer.SentReliableCommands.First == null) return commandNumber;

            EnetOutgoingCommand head = peer.SentReliableCommands.First.Value;
            peer.NextTimeout = head.SentTime + head.RoundTripTimeout;

            return commandNumber;
        }

        private static LinkedListNode<EnetOutgoingCommand> FindSentReliableCommand(LinkedList<EnetOutgoingCommand> list,
                                                                                   ushort reliableSequenceNumber,
                                                                                   byte channelID)
        {
            LinkedListNode<EnetOutgoingCommand> current = list.First;

            while (current != null)
            {
                EnetOutgoingCommand outgoingCommand = current.Value;

                if ((outgoingCommand.Command.Command & EnetProtocol.CommandFlagAcknowledge) == 0)
                {
                    current = current.Next;
                    continue;
                }

                if (outgoingCommand.SendAttempts < 1) return null;

                if (outgoingCommand.ReliableSequenceNumber == reliableSequenceNumber &&
                    outgoingCommand.Command.ChannelID == channelID)
                    return current;

                current = current.Next;
            }

            return null;
        }

        private int HandleVerifyConnect(EnetPeer peer, EnetCommand command, EventSink sink)
        {
            if (peer.PeerState != EnetPeerState.Connecting) return 0;

            uint channelCount = command.ChannelCount;

            if (channelCount < EnetProtocol.MinimumChannelCount ||
                channelCount > EnetProtocol.MaximumChannelCount ||
                command.PacketThrottleInterval != peer.PacketThrottleInterval ||
                command.PacketThrottleAcceleration != peer.PacketThrottleAcceleration ||
                command.PacketThrottleDeceleration != peer.PacketThrottleDeceleration ||
                command.ConnectID != peer.ConnectID)
            {
                peer.EventData = 0;
                DispatchPeerState(peer, EnetPeerState.Zombie);
                return -1;
            }

            RemoveSentReliableCommand(peer, 1, 0xFF);

            if (channelCount < (uint)peer.ChannelCount)
                peer.ShrinkChannels((int)channelCount);

            peer.OutgoingPeerID = command.OutgoingPeerID;
            peer.IncomingSessionID = command.IncomingSessionID;
            peer.OutgoingSessionID = command.OutgoingSessionID;

            uint mtu = command.Mtu;
            if (mtu < EnetProtocol.MinimumMtu) mtu = EnetProtocol.MinimumMtu;
            else if (mtu > EnetProtocol.MaximumMtu) mtu = EnetProtocol.MaximumMtu;
            if (mtu < peer.Mtu) peer.Mtu = mtu;

            uint windowSize = command.WindowSize;
            if (windowSize < EnetProtocol.MinimumWindowSize) windowSize = EnetProtocol.MinimumWindowSize;
            if (windowSize > EnetProtocol.MaximumWindowSize) windowSize = EnetProtocol.MaximumWindowSize;
            if (windowSize < peer.WindowSize) peer.WindowSize = windowSize;

            peer.IncomingBandwidth = command.IncomingBandwidth;
            peer.OutgoingBandwidth = command.OutgoingBandwidth;

            NotifyConnect(peer, sink);
            return 0;
        }

        private int HandleDisconnect(EnetPeer peer, EnetCommand command)
        {
            if (peer.PeerState == EnetPeerState.Disconnected ||
                peer.PeerState == EnetPeerState.Zombie ||
                peer.PeerState == EnetPeerState.AcknowledgingDisconnect)
                return 0;

            peer.ResetQueues();

            if (peer.PeerState == EnetPeerState.ConnectionSucceeded ||
                peer.PeerState == EnetPeerState.Disconnecting ||
                peer.PeerState == EnetPeerState.Connecting)
            {
                DispatchPeerState(peer, EnetPeerState.Zombie);
            }
            else if (peer.PeerState != EnetPeerState.Connected && peer.PeerState != EnetPeerState.DisconnectLater)
            {
                peer.Reset();
            }
            else if ((command.Command & EnetProtocol.CommandFlagAcknowledge) != 0)
            {
                ChangePeerState(peer, EnetPeerState.AcknowledgingDisconnect);
            }
            else
            {
                DispatchPeerState(peer, EnetPeerState.Zombie);
            }

            if (peer.PeerState != EnetPeerState.Disconnected)
                peer.EventData = command.Data;

            return 0;
        }

        private static int HandlePing(EnetPeer peer)
        {
            if (peer.PeerState != EnetPeerState.Connected && peer.PeerState != EnetPeerState.DisconnectLater)
                return -1;
            return 0;
        }

        private int HandleBandwidthLimit(EnetPeer peer, EnetCommand command)
        {
            if (peer.PeerState != EnetPeerState.Connected && peer.PeerState != EnetPeerState.DisconnectLater)
                return -1;

            if (peer.IncomingBandwidth != 0) BandwidthLimitedPeerCount--;

            peer.IncomingBandwidth = command.IncomingBandwidth;
            peer.OutgoingBandwidth = command.OutgoingBandwidth;

            if (peer.IncomingBandwidth != 0) BandwidthLimitedPeerCount++;

            if (peer.IncomingBandwidth == 0 && _outgoingBandwidth == 0)
                peer.WindowSize = EnetProtocol.MaximumWindowSize;
            else if (peer.IncomingBandwidth == 0 || _outgoingBandwidth == 0)
                peer.WindowSize = (Math.Max(peer.IncomingBandwidth, _outgoingBandwidth) / EnetProtocol.PeerWindowSizeScale) *
                                  EnetProtocol.MinimumWindowSize;
            else
                peer.WindowSize = (Math.Min(peer.IncomingBandwidth, _outgoingBandwidth) / EnetProtocol.PeerWindowSizeScale) *
                                  EnetProtocol.MinimumWindowSize;

            if (peer.WindowSize < EnetProtocol.MinimumWindowSize) peer.WindowSize = EnetProtocol.MinimumWindowSize;
            else if (peer.WindowSize > EnetProtocol.MaximumWindowSize) peer.WindowSize = EnetProtocol.MaximumWindowSize;

            return 0;
        }

        private static int HandleThrottleConfigure(EnetPeer peer, EnetCommand command)
        {
            if (peer.PeerState != EnetPeerState.Connected && peer.PeerState != EnetPeerState.DisconnectLater)
                return -1;

            peer.PacketThrottleInterval = command.PacketThrottleInterval;
            peer.PacketThrottleAcceleration = command.PacketThrottleAcceleration;
            peer.PacketThrottleDeceleration = command.PacketThrottleDeceleration;

            return 0;
        }

        private int HandleSendReliable(EnetPeer peer, EnetCommand command, ref int currentData)
        {
            if (!AcceptPayload(peer, command)) return -1;

            int dataLength = command.DataLength;
            currentData += dataLength;

            if (dataLength > _maximumPacketSize || currentData > _receivedDataLength) return -1;

            if (peer.QueueIncomingCommand(command, _receivedData, currentData - dataLength, dataLength,
                                          EnetPacketFlags.Reliable, 0) == null)
                return -1;

            return 0;
        }

        private int HandleSendUnreliable(EnetPeer peer, EnetCommand command, ref int currentData)
        {
            if (!AcceptPayload(peer, command)) return -1;

            int dataLength = command.DataLength;
            currentData += dataLength;

            if (dataLength > _maximumPacketSize || currentData > _receivedDataLength) return -1;

            if (peer.QueueIncomingCommand(command, _receivedData, currentData - dataLength, dataLength,
                                          EnetPacketFlags.None, 0) == null)
                return -1;

            return 0;
        }

        private int HandleSendUnsequenced(EnetPeer peer, EnetCommand command, ref int currentData)
        {
            if (!AcceptPayload(peer, command)) return -1;

            int dataLength = command.DataLength;
            currentData += dataLength;

            if (dataLength > _maximumPacketSize || currentData > _receivedDataLength) return -1;

            uint unsequencedGroup = command.UnsequencedGroup;
            uint index = unsequencedGroup % EnetProtocol.PeerUnsequencedWindowSize;

            if (unsequencedGroup < peer.IncomingUnsequencedGroup)
                unsequencedGroup += 0x10000;

            if (unsequencedGroup >= (uint)peer.IncomingUnsequencedGroup +
                                    EnetProtocol.PeerFreeUnsequencedWindows * EnetProtocol.PeerUnsequencedWindowSize)
                return 0;

            unsequencedGroup &= 0xFFFF;

            if (unsequencedGroup - index != peer.IncomingUnsequencedGroup)
            {
                peer.IncomingUnsequencedGroup = (ushort)(unsequencedGroup - index);
                Array.Clear(peer.UnsequencedWindow, 0, peer.UnsequencedWindow.Length);
            }
            else if ((peer.UnsequencedWindow[index / 32] & (1u << (int)(index % 32))) != 0)
            {
                return 0;
            }

            if (peer.QueueIncomingCommand(command, _receivedData, currentData - dataLength, dataLength,
                                          EnetPacketFlags.Unsequenced, 0) == null)
                return -1;

            peer.UnsequencedWindow[index / 32] |= 1u << (int)(index % 32);

            return 0;
        }

        private int HandleSendFragment(EnetPeer peer, EnetCommand command, ref int currentData)
        {
            if (!AcceptPayload(peer, command)) return -1;

            uint fragmentLength = command.DataLength;
            currentData += (int)fragmentLength;

            if (fragmentLength == 0 || fragmentLength > _maximumPacketSize || currentData > _receivedDataLength)
                return -1;

            EnetChannel channel = peer.Channel(command.ChannelID);

            uint startSequenceNumber = command.StartSequenceNumber;
            int startWindow = (int)(startSequenceNumber / (uint)EnetProtocol.PeerReliableWindowSize);
            int currentWindow = channel.IncomingReliableSequenceNumber / EnetProtocol.PeerReliableWindowSize;

            if (startSequenceNumber < channel.IncomingReliableSequenceNumber)
                startWindow += EnetProtocol.PeerReliableWindows;

            if (startWindow < currentWindow || startWindow >= currentWindow + EnetProtocol.PeerFreeReliableWindows - 1)
                return 0;

            uint fragmentNumber = command.FragmentNumber;
            uint fragmentCount = command.FragmentCount;
            uint fragmentOffset = command.FragmentOffset;
            uint totalLength = command.TotalLength;

            if (fragmentCount > EnetProtocol.MaximumFragmentCount ||
                fragmentNumber >= fragmentCount ||
                totalLength > _maximumPacketSize ||
                totalLength < fragmentCount ||
                fragmentOffset >= totalLength ||
                fragmentLength > totalLength - fragmentOffset)
                return -1;

            EnetIncomingCommand startCommand = null;

            LinkedListNode<EnetIncomingCommand> current = channel.IncomingReliableCommands.Last;
            while (current != null)
            {
                EnetIncomingCommand incomingCommand = current.Value;

                if (startSequenceNumber >= channel.IncomingReliableSequenceNumber)
                {
                    if (incomingCommand.ReliableSequenceNumber < channel.IncomingReliableSequenceNumber)
                    {
                        current = current.Previous;
                        continue;
                    }
                }
                else if (incomingCommand.ReliableSequenceNumber >= channel.IncomingReliableSequenceNumber)
                {
                    break;
                }

                if (incomingCommand.ReliableSequenceNumber <= startSequenceNumber)
                {
                    if (incomingCommand.ReliableSequenceNumber < startSequenceNumber) break;

                    if (incomingCommand.Command.CommandNumber != (byte)EnetProtocolCommand.SendFragment ||
                        totalLength != incomingCommand.Packet.Length ||
                        fragmentCount != incomingCommand.FragmentCount)
                        return -1;

                    startCommand = incomingCommand;
                    break;
                }

                current = current.Previous;
            }

            if (startCommand == null)
            {
                EnetCommand hostCommand = command.Clone();
                hostCommand.ReliableSequenceNumber = (ushort)startSequenceNumber;

                startCommand = peer.QueueIncomingCommand(hostCommand, null, 0, (int)totalLength,
                                                        EnetPacketFlags.Reliable, fragmentCount);
                if (startCommand == null) return -1;
            }

            if ((startCommand.Fragments[fragmentNumber / 32] & (1u << (int)(fragmentNumber % 32))) == 0)
            {
                startCommand.FragmentsRemaining--;
                startCommand.Fragments[fragmentNumber / 32] |= 1u << (int)(fragmentNumber % 32);

                int copyLength = (int)fragmentLength;
                if (fragmentOffset + fragmentLength > startCommand.Packet.Length)
                    copyLength = startCommand.Packet.Length - (int)fragmentOffset;

                Buffer.BlockCopy(_receivedData, currentData - (int)fragmentLength,
                                 startCommand.Packet.Data, (int)fragmentOffset, copyLength);

                if (startCommand.FragmentsRemaining <= 0)
                    peer.DispatchIncomingReliableCommands(channel, null);
            }

            return 0;
        }

        private int HandleSendUnreliableFragment(EnetPeer peer, EnetCommand command, ref int currentData)
        {
            if (!AcceptPayload(peer, command)) return -1;

            uint fragmentLength = command.DataLength;
            currentData += (int)fragmentLength;

            if (fragmentLength == 0 || fragmentLength > _maximumPacketSize || currentData > _receivedDataLength)
                return -1;

            EnetChannel channel = peer.Channel(command.ChannelID);

            uint reliableSequenceNumber = command.ReliableSequenceNumber;
            uint startSequenceNumber = command.StartSequenceNumber;

            int reliableWindow = (int)(reliableSequenceNumber / (uint)EnetProtocol.PeerReliableWindowSize);
            int currentWindow = channel.IncomingReliableSequenceNumber / EnetProtocol.PeerReliableWindowSize;

            if (reliableSequenceNumber < channel.IncomingReliableSequenceNumber)
                reliableWindow += EnetProtocol.PeerReliableWindows;

            if (reliableWindow < currentWindow || reliableWindow >= currentWindow + EnetProtocol.PeerFreeReliableWindows - 1)
                return 0;

            if (reliableSequenceNumber == channel.IncomingReliableSequenceNumber &&
                startSequenceNumber <= channel.IncomingUnreliableSequenceNumber)
                return 0;

            uint fragmentNumber = command.FragmentNumber;
            uint fragmentCount = command.FragmentCount;
            uint fragmentOffset = command.FragmentOffset;
            uint totalLength = command.TotalLength;

            if (fragmentCount > EnetProtocol.MaximumFragmentCount ||
                fragmentNumber >= fragmentCount ||
                totalLength > _maximumPacketSize ||
                totalLength < fragmentCount ||
                fragmentOffset >= totalLength ||
                fragmentLength > totalLength - fragmentOffset)
                return -1;

            EnetIncomingCommand startCommand = null;

            LinkedListNode<EnetIncomingCommand> current = channel.IncomingUnreliableCommands.Last;
            while (current != null)
            {
                EnetIncomingCommand incomingCommand = current.Value;

                if (reliableSequenceNumber >= channel.IncomingReliableSequenceNumber)
                {
                    if (incomingCommand.ReliableSequenceNumber < channel.IncomingReliableSequenceNumber)
                    {
                        current = current.Previous;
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
                    current = current.Previous;
                    continue;
                }

                if (incomingCommand.UnreliableSequenceNumber <= startSequenceNumber)
                {
                    if (incomingCommand.UnreliableSequenceNumber < startSequenceNumber) break;

                    if (incomingCommand.Command.CommandNumber != (byte)EnetProtocolCommand.SendUnreliableFragment ||
                        totalLength != incomingCommand.Packet.Length ||
                        fragmentCount != incomingCommand.FragmentCount)
                        return -1;

                    startCommand = incomingCommand;
                    break;
                }

                current = current.Previous;
            }

            if (startCommand == null)
            {
                startCommand = peer.QueueIncomingCommand(command, null, 0, (int)totalLength,
                                                        EnetPacketFlags.UnreliableFragment, fragmentCount);
                if (startCommand == null) return -1;
            }

            if ((startCommand.Fragments[fragmentNumber / 32] & (1u << (int)(fragmentNumber % 32))) == 0)
            {
                startCommand.FragmentsRemaining--;
                startCommand.Fragments[fragmentNumber / 32] |= 1u << (int)(fragmentNumber % 32);

                int copyLength = (int)fragmentLength;
                if (fragmentOffset + fragmentLength > startCommand.Packet.Length)
                    copyLength = startCommand.Packet.Length - (int)fragmentOffset;

                Buffer.BlockCopy(_receivedData, currentData - (int)fragmentLength,
                                 startCommand.Packet.Data, (int)fragmentOffset, copyLength);

                if (startCommand.FragmentsRemaining <= 0)
                    peer.DispatchIncomingUnreliableCommands(channel, null);
            }

            return 0;
        }

        private static bool AcceptPayload(EnetPeer peer, EnetCommand command)
        {
            if (command.ChannelID >= peer.ChannelCount) return false;
            if (peer.PeerState != EnetPeerState.Connected && peer.PeerState != EnetPeerState.DisconnectLater) return false;
            return true;
        }

        // ---- queue dispatch --------------------------------------------

        private int DispatchIncomingCommands(EventSink sink)
        {
            while (_dispatchQueue.First != null)
            {
                EnetPeer peer = _dispatchQueue.First.Value;
                _dispatchQueue.RemoveFirst();
                peer.NeedsDispatch = false;

                switch (peer.PeerState)
                {
                    case EnetPeerState.ConnectionPending:
                    case EnetPeerState.ConnectionSucceeded:
                    {
                        ChangePeerState(peer, EnetPeerState.Connected);
                        sink.HasValue = true;
                        sink.Value = EnetEvent.Create(EnetEventType.Connect, peer);
                        sink.Value.Data = peer.EventData;
                        return 1;
                    }

                    case EnetPeerState.Zombie:
                    {
                        bool wasTimeout = peer.EventIsTimeout;
                        sink.HasValue = true;
                        sink.Value = EnetEvent.Create(wasTimeout ? EnetEventType.Timeout : EnetEventType.Disconnect, peer);
                        sink.Value.Data = peer.EventData;
                        peer.Reset();
                        return 1;
                    }

                    case EnetPeerState.Connected:
                    {
                        if (peer.DispatchedCommands.First == null) continue;

                        byte channelID;
                        EnetPacket packet = peer.Receive(out channelID);
                        if (packet == null) continue;

                        if (peer.DispatchedCommands.First != null) MarkNeedsDispatch(peer);

                        sink.HasValue = true;
                        sink.Value = EnetEvent.Create(EnetEventType.Receive, peer);
                        sink.Value.ChannelID = channelID;
                        sink.Value.Packet = packet;
                        return 1;
                    }

                    default:
                        break;
                }
            }

            return 0;
        }

        // ---- misc ------------------------------------------------------

        private static uint TimeNow()
        {
            return unchecked((uint)Environment.TickCount);
        }

        private static bool AddressEquals(IPEndPoint a, IPEndPoint b)
        {
            if (a == null || b == null) return false;
            return a.Port == b.Port && a.Address.Equals(b.Address);
        }

        private static string Describe(IPEndPoint endpoint)
        {
            return endpoint == null ? "<unbound>" : endpoint.ToString();
        }

        private uint NextRandom()
        {
            // Mulberry32, same generator ENet uses for connect ids.
            uint n = unchecked(_randomSeed += 0x6D2B79F5u);
            n = unchecked((n ^ (n >> 15)) * (n | 1u));
            n ^= unchecked(n + unchecked((n ^ (n >> 7)) * (n | 61u)));
            return n ^ (n >> 14);
        }

        private int DuplicatePeers { get { return EnetProtocol.MaximumPeerID; } }
    }
}
