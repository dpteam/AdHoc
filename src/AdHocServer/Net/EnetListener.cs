using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using Dpt.AdHoc.Core;
using Dpt.AdHoc.Net.Enet;

namespace Dpt.AdHoc.Net
{
    /// <summary>Event payload for a new or finished ENet session.</summary>
    public sealed class EnetSessionEventArgs : EventArgs
    {
        /// <summary>ENet peer (becomes stale once the session is gone).</summary>
        public EnetPeer Peer { get; private set; }

        /// <summary>Stream wrapper used by the relay / control server.</summary>
        public EnetStream Stream { get; private set; }

        /// <summary>Remote UDP endpoint.</summary>
        public IPEndPoint Remote { get; private set; }

        /// <summary>Why the session ended (empty for "opened").</summary>
        public string Reason { get; private set; }

        internal EnetSessionEventArgs(EnetPeer peer, EnetStream stream, string reason)
        {
            Peer = peer;
            Stream = stream;
            Remote = stream != null ? stream.RemoteEndPoint : null;
            Reason = reason ?? "";
        }
    }

    /// <summary>
    /// UDP/ENet listener for PPSSPP 2.0 ("AdhocUseUdp"). One host serves every player on a
    /// port, exactly like the TCP listener, and every peer turns into an <see cref="EnetStream"/>
    /// so the existing session code works unchanged. Purely additive: when it cannot start,
    /// TCP keeps serving and the relay logs a warning.
    /// </summary>
    public sealed class EnetListener : IDisposable
    {
        private readonly EnetHost _host;
        private readonly object _sync = new object();
        private readonly Dictionary<EnetPeer, EnetStream> _streams = new Dictionary<EnetPeer, EnetStream>();

        private Thread _pump;
        private volatile bool _running;
        private string _name = "enet";

        /// <summary>Raised on the pump thread when a player completes the ENet handshake.</summary>
        public event EventHandler<EnetSessionEventArgs> SessionOpened;

        /// <summary>Raised on the pump thread when a player goes away (or is reaped).</summary>
        public event EventHandler<EnetSessionEventArgs> SessionClosed;

        /// <summary>Creates a listener that accepts up to <paramref name="maxPeers"/> players.</summary>
        /// <param name="maxPeers">Peer slots (one per postoffice socket, so 5-10 per player).</param>
        public EnetListener(int maxPeers)
        {
            if (maxPeers < 1) maxPeers = 1;
            if (maxPeers > EnetProtocol.MaximumPeerID) maxPeers = EnetProtocol.MaximumPeerID;
            // PPSSPP connects with a single channel; the reference server listens with 1 too.
            _host = new EnetHost(maxPeers, 1, 0, 0);
        }

        /// <summary>Port the UDP socket is bound to (0 before <see cref="Start"/>).</summary>
        public int Port
        {
            get
            {
                IPEndPoint ep = _host.LocalEndPoint;
                return ep != null ? ep.Port : 0;
            }
        }

        /// <summary>True while the pump thread is alive.</summary>
        public bool IsRunning { get { return _running && _pump != null && _pump.IsAlive; } }

        /// <summary>Players currently connected over ENet.</summary>
        public int ActiveSessions
        {
            get { lock (_sync) { return _streams.Count; } }
        }

        /// <summary>
        /// Binds the UDP socket and starts pumping. Returns false (with a log line) when the
        /// port is taken or the address is unusable - the caller then just keeps TCP.
        /// </summary>
        /// <param name="bind">Address to bind, usually <see cref="IPAddress.Any"/>.</param>
        /// <param name="port">UDP port (same number as the TCP one).</param>
        /// <param name="name">Tag used in log lines, e.g. "relay" or "adhoc".</param>
        public bool Start(IPAddress bind, int port, string name)
        {
            if (_running) return true;
            _name = string.IsNullOrEmpty(name) ? "enet" : name;

            EnetLog.Sink = delegate (string message)
            {
                Log.Debug("ENET", _name + ": " + message);
            };

            try
            {
                if (!_host.Start(new IPEndPoint(bind, port)))
                {
                    Log.Warn("ENET", _name + ": cannot bind udp/" + port + " (in use?)");
                    return false;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("ENET", _name + ": cannot bind udp/" + port + ": " + ex.Message);
                return false;
            }

            _running = true;
            _pump = new Thread(PumpLoop);
            _pump.IsBackground = true;
            _pump.Name = _name + "-enet";
            _pump.Start();

            Log.Info("ENET", _name + ": UDP/ENet listening on " + bind + ":" + port +
                             " - PPSSPP players with AdhocUseUdp=Yes connect here");
            return true;
        }

        /// <summary>Stops the pump, disconnects every peer and releases the UDP socket.</summary>
        public void Stop()
        {
            if (!_running && _pump == null) return;
            _running = false;

            Thread pump = _pump;
            _pump = null;
            try { if (pump != null && pump.IsAlive) pump.Join(2000); } catch { }

            List<EnetStream> all;
            lock (_sync)
            {
                all = new List<EnetStream>(_streams.Values);
                _streams.Clear();
            }
            for (int i = 0; i < all.Count; i++)
            {
                try { all[i].MarkRemoteClosed("shutdown"); } catch { }
            }

            try { _host.Stop(); } catch { }
            Log.Info("ENET", _name + ": stopped");
        }

        /// <summary>Stops the listener and releases everything.</summary>
        public void Dispose()
        {
            Stop();
            try { _host.Dispose(); } catch { }
        }

        /// <summary>Removes a stream closed by its consumer (relay thread) from the table.</summary>
        /// <param name="stream">Stream that is going away.</param>
        internal void ForgetStream(EnetStream stream)
        {
            if (stream == null) return;
            lock (_sync)
            {
                EnetStream current;
                if (_streams.TryGetValue(stream.Peer, out current) && ReferenceEquals(current, stream))
                    _streams.Remove(stream.Peer);
            }
        }

        // ------------------------------------------------------------------ pump

        private void PumpLoop()
        {
            while (_running)
            {
                bool busy = false;
                try
                {
                    EnetEvent e;
                    int burst = 0;
                    while (_running && _host.TryPoll(out e))
                    {
                        busy = true;
                        Dispatch(e);
                        // Do not let one chatty peer starve retransmission of the others.
                        if (++burst >= 256) break;
                    }
                    if (burst > 0) _host.Flush();
                }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    Log.Debug("ENET", _name + ": pump error: " + ex.Message);
                }

                if (!busy) Thread.Sleep(1);
            }
        }

        private void Dispatch(EnetEvent e)
        {
            EnetPeer peer = e.Peer;
            if (peer == null) return;

            switch (e.Type)
            {
                case EnetEventType.Connect:
                {
                    EnetStream stream = new EnetStream(this, _host, peer, peer.Address);
                    lock (_sync) { _streams[peer] = stream; }
                    try
                    {
                        EventHandler<EnetSessionEventArgs> handler = SessionOpened;
                        if (handler != null)
                            handler(this, new EnetSessionEventArgs(peer, stream, ""));
                    }
                    catch (Exception ex)
                    {
                        Log.Debug("ENET", _name + ": session handler failed: " + ex.Message);
                        stream.Close("handler-failed");
                    }
                    break;
                }

                case EnetEventType.Receive:
                {
                    EnetStream stream;
                    lock (_sync) { _streams.TryGetValue(peer, out stream); }
                    if (stream != null && e.Packet != null)
                        stream.Push(e.Packet.Data, 0, e.Packet.Length);
                    break;
                }

                case EnetEventType.Disconnect:
                case EnetEventType.Timeout:
                {
                    EnetStream stream;
                    lock (_sync)
                    {
                        _streams.TryGetValue(peer, out stream);
                        if (stream != null) _streams.Remove(peer);
                    }
                    if (stream == null) break;

                    string reason = e.Type == EnetEventType.Timeout ? "enet-timeout" : "enet-disconnect";
                    stream.MarkRemoteClosed(reason);
                    try
                    {
                        EventHandler<EnetSessionEventArgs> handler = SessionClosed;
                        if (handler != null)
                            handler(this, new EnetSessionEventArgs(peer, stream, reason));
                    }
                    catch { }
                    break;
                }
            }
        }
    }
}
