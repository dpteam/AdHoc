using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Dpt.AdHoc.Net.Enet;

namespace Dpt.AdHoc.EnetE2E
{
    /// <summary>
    /// End to end check of the UDP/ENet transport against a real AdHocServer instance.
    ///
    /// The standalone EnetTest suite only proves that our ENet talks to itself. This program
    /// plays the part of PPSSPP 2.0 with "AdhocUseUdp=Yes": it logs in over ENet on the control
    /// port, then opens relay sessions over ENet and checks that PDP frames and PTP blocks are
    /// forwarded exactly like they are over TCP - including a TCP client talking to a UDP one
    /// in the same relay table.
    ///
    /// usage: EnetE2E.exe &lt;adhocPort&gt; &lt;relayPort&gt;
    /// exit code 0 = every check passed.
    /// </summary>
    internal static class Program
    {
        private static int _checks;
        private static int _failed;

        private static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("usage: EnetE2E.exe <adhocPort> <relayPort>");
                return 2;
            }

            int adhocPort = int.Parse(args[0], CultureInfo.InvariantCulture);
            int relayPort = int.Parse(args[1], CultureInfo.InvariantCulture);

            Console.WriteLine("ENet end-to-end against 127.0.0.1 adhoc=" + adhocPort + " relay=" + relayPort);

            try
            {
                ControlLogin(adhocPort);
                RelayPdp(relayPort);
                RelayPtp(relayPort);
                MixedTcpUdp(relayPort);
            }
            catch (Exception ex)
            {
                Fail("suite crashed", ex.Message);
                Console.WriteLine(ex);
            }

            Console.WriteLine();
            Console.WriteLine(_checks + " checks, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }

        // ------------------------------------------------------------------ checks

        private static void Check(bool ok, string name, string detail)
        {
            _checks++;
            if (ok)
            {
                Console.WriteLine("  [ok]   " + name);
            }
            else
            {
                _failed++;
                Console.WriteLine("  [FAIL] " + name + (string.IsNullOrEmpty(detail) ? "" : "  " + detail));
            }
        }

        private static void Fail(string name, string detail)
        {
            Check(false, name, detail);
        }

        // ------------------------------------------------------------------ tests

        /// <summary>PPSSPP logs in over ENet when AdhocUseUdp is on: the 144-byte LOGIN must work.</summary>
        private static void ControlLogin(int port)
        {
            Console.WriteLine();
            Console.WriteLine("control protocol over ENet (adhocctl)");

            Sock s = Sock.Open(IPAddress.Loopback, port, "control");
            if (s == null)
            {
                Fail("ENet handshake with the control port", "no Connect event");
                return;
            }
            Check(true, "control port accepts an ENet connection", "");

            byte[] mac = Mac(0x02, 0xAA, 0x00, 0x00, 0x00, 0x11);
            byte[] login = new byte[144];
            login[0] = 0x01;                                  // OPCODE_LOGIN
            Buffer.BlockCopy(mac, 0, login, 1, 6);            // MAC
            byte[] nick = Encoding.ASCII.GetBytes("EnetProbe");
            Buffer.BlockCopy(nick, 0, login, 7, nick.Length); // nickname[128]
            byte[] game = Encoding.ASCII.GetBytes("ULUS10084");
            Buffer.BlockCopy(game, 0, login, 135, 9);         // product code[9]

            // LOGIN has no reply by design (PPSSPP does not wait for one), so the round trip
            // that proves the session is alive is the group CONNECT below.
            Check(s.Send(login), "LOGIN packet queued over ENet", "");

            byte[] connect = new byte[9];
            connect[0] = 0x02;                                // OPCODE_CONNECT
            byte[] group = Encoding.ASCII.GetBytes("ENETTEST");
            Buffer.BlockCopy(group, 0, connect, 1, 8);        // group[8]
            Check(s.Send(connect), "CONNECT packet queued over ENet", "");

            byte[] reply = s.ReadExactly(7, 6000);            // CONNECT_BSSID
            Check(reply != null, "server answers CONNECT over ENet (CONNECT_BSSID)",
                  reply == null ? "nothing arrived" : "");
            Check(reply != null && reply[0] == 0x06, "reply opcode is CONNECT_BSSID (0x06)",
                  reply == null ? "" : "0x" + reply[0].ToString("X2", CultureInfo.InvariantCulture));
            Check(reply != null && MacText(reply, 1) == "02:AA:00:00:00:11",
                  "CONNECT_BSSID points at the founder", reply == null ? "" : MacText(reply, 1));

            s.Close();
        }

        /// <summary>Two PDP sockets over ENet: a frame must reach the peer with the sender rewritten.</summary>
        private static void RelayPdp(int port)
        {
            Console.WriteLine();
            Console.WriteLine("relay PDP over ENet");

            byte[] macA = Mac(0x02, 0xAA, 0x00, 0x00, 0x00, 0x21);
            byte[] macB = Mac(0x02, 0xAA, 0x00, 0x00, 0x00, 0x22);

            Sock a = Sock.Open(IPAddress.Loopback, port, "pdpA");
            Sock b = Sock.Open(IPAddress.Loopback, port, "pdpB");
            if (a == null || b == null)
            {
                Fail("both PDP sessions connect over ENet", "handshake failed");
                if (a != null) a.Close();
                if (b != null) b.Close();
                return;
            }
            Check(true, "both PDP sessions connect over ENet", "");

            Check(a.Send(Init(0, macA, 3021, Zero, 0)), "PDP INIT (A) accepted", "");
            Check(b.Send(Init(0, macB, 3022, Zero, 0)), "PDP INIT (B) accepted", "");
            Thread.Sleep(250); // let the sessions register

            byte[] payload = Encoding.ASCII.GetBytes("hello over enet");
            Check(a.Send(PdpFrame(macB, 3022, payload)), "PDP frame A->B queued", "");

            byte[] header = b.ReadExactly(14, 5000);
            if (header == null)
            {
                Fail("B receives the PDP header", "nothing arrived");
                a.Close(); b.Close();
                return;
            }

            uint size = BitConverter.ToUInt32(header, 10);
            byte[] body = size > 0 ? b.ReadExactly((int)size, 5000) : new byte[0];

            Check(size == payload.Length, "B sees the right payload size",
                  size.ToString(CultureInfo.InvariantCulture));
            Check(body != null && Encoding.ASCII.GetString(body) == "hello over enet",
                  "B receives the payload intact", body == null ? "missing" : "");
            Check(MacText(header) == "02:AA:00:00:00:21", "B sees A as the sender",
                  MacText(header));
            Check(BitConverter.ToUInt16(header, 8) == 3021, "B sees A's source port",
                  BitConverter.ToUInt16(header, 8).ToString(CultureInfo.InvariantCulture));

            // and the other direction, to prove the session is bidirectional
            byte[] back = Encoding.ASCII.GetBytes("reply");
            Check(b.Send(PdpFrame(macA, 3021, back)), "PDP frame B->A queued", "");
            byte[] header2 = a.ReadExactly(14, 5000);
            Check(header2 != null && BitConverter.ToUInt32(header2, 10) == (uint)back.Length,
                  "A receives B's frame", header2 == null ? "nothing" : "");

            a.Close();
            b.Close();
        }

        /// <summary>PTP listen/connect/accept over ENet, then raw blocks in both directions.</summary>
        private static void RelayPtp(int port)
        {
            Console.WriteLine();
            Console.WriteLine("relay PTP over ENet");

            byte[] macA = Mac(0x02, 0xAA, 0x00, 0x00, 0x00, 0x31); // connects
            byte[] macB = Mac(0x02, 0xAA, 0x00, 0x00, 0x00, 0x32); // listens / accepts

            Sock listen = Sock.Open(IPAddress.Loopback, port, "ptpListen");
            Sock connect = Sock.Open(IPAddress.Loopback, port, "ptpConnect");
            Sock accept = Sock.Open(IPAddress.Loopback, port, "ptpAccept");
            if (listen == null || connect == null || accept == null)
            {
                Fail("three PTP sockets connect over ENet", "handshake failed");
                if (listen != null) listen.Close();
                if (connect != null) connect.Close();
                if (accept != null) accept.Close();
                return;
            }
            Check(true, "three PTP sockets connect over ENet", "");

            Check(listen.Send(Init(1, macB, 4020, Zero, 0)), "PTP_LISTEN accepted", "");
            Thread.Sleep(150);
            Check(connect.Send(Init(2, macA, 4021, macB, 4020)), "PTP_CONNECT accepted", "");

            byte[] notice = listen.ReadExactly(10, 5000);
            Check(notice != null && MacText(notice) == "02:AA:00:00:00:31",
                  "listener gets a connect notice over ENet", notice == null ? "nothing" : MacText(notice));
            Check(notice != null && BitConverter.ToUInt16(notice, 8) == 4021,
                  "notice carries the connector port", notice == null ? "" : "");

            Check(accept.Send(Init(3, macB, 4020, macA, 4021)), "PTP_ACCEPT accepted", "");
            byte[] ackConnect = connect.ReadExactly(10, 5000);
            byte[] ackAccept = accept.ReadExactly(10, 5000);
            Check(ackConnect != null && BitConverter.ToUInt16(ackConnect, 8) == 4020,
                  "connector learns the acceptor port", ackConnect == null ? "nothing" : "");
            Check(ackAccept != null && BitConverter.ToUInt16(ackAccept, 8) == 4021,
                  "acceptor learns the connector port", ackAccept == null ? "nothing" : "");

            // PTP blocks are length prefixed and relayed verbatim.
            byte[] block = Encoding.ASCII.GetBytes("ptp-block-over-enet");
            Check(connect.Send(Block(block)), "connector sends a PTP block", "");
            byte[] got = accept.ReadExactly(4 + block.Length, 5000);
            Check(got != null && Encoding.ASCII.GetString(got, 4, block.Length) == "ptp-block-over-enet",
                  "acceptor receives the block intact", got == null ? "nothing" : "");

            byte[] reply = Encoding.ASCII.GetBytes("answer");
            Check(accept.Send(Block(reply)), "acceptor sends a PTP block back", "");
            byte[] got2 = connect.ReadExactly(4 + reply.Length, 5000);
            Check(got2 != null && Encoding.ASCII.GetString(got2, 4, reply.Length) == "answer",
                  "connector receives the reply intact", got2 == null ? "nothing" : "");

            listen.Close();
            connect.Close();
            accept.Close();
        }

        /// <summary>
        /// A TCP player and a UDP/ENet player must meet in the same relay table: PPSSPP 2.0 and
        /// older builds are mixed in real groups all the time.
        /// </summary>
        private static void MixedTcpUdp(int port)
        {
            Console.WriteLine();
            Console.WriteLine("TCP <-> UDP interop in one relay table");

            byte[] macTcp = Mac(0x02, 0xAA, 0x00, 0x00, 0x00, 0x41);
            byte[] macUdp = Mac(0x02, 0xAA, 0x00, 0x00, 0x00, 0x42);

            TcpClient tcp = null;
            try
            {
                tcp = new TcpClient();
                tcp.Connect(IPAddress.Loopback, port);
                tcp.NoDelay = true;
                tcp.ReceiveTimeout = 5000;
                tcp.GetStream().Write(Init(0, macTcp, 5021, Zero, 0), 0, 24);
                tcp.GetStream().Flush();
            }
            catch (Exception ex)
            {
                Fail("TCP PDP session opens", ex.Message);
                if (tcp != null) tcp.Close();
                return;
            }
            Check(true, "TCP PDP session opens", "");

            Sock udp = Sock.Open(IPAddress.Loopback, port, "mixedUdp");
            if (udp == null)
            {
                Fail("UDP PDP session opens", "handshake failed");
                tcp.Close();
                return;
            }
            Check(udp.Send(Init(0, macUdp, 5022, Zero, 0)), "UDP PDP session opens", "");
            Thread.Sleep(250);

            // UDP -> TCP
            byte[] fromUdp = Encoding.ASCII.GetBytes("udp to tcp");
            Check(udp.Send(PdpFrame(macTcp, 5021, fromUdp)), "UDP frame queued for the TCP player", "");
            byte[] header = ReadExactTcp(tcp, 14, 5000);
            if (header == null)
            {
                Fail("TCP player receives the UDP frame", "nothing arrived");
            }
            else
            {
                uint size = BitConverter.ToUInt32(header, 10);
                byte[] body = size > 0 ? ReadExactTcp(tcp, (int)size, 5000) : new byte[0];
                Check(size == fromUdp.Length && body != null &&
                      Encoding.ASCII.GetString(body) == "udp to tcp",
                      "TCP player receives the UDP frame", "");
                Check(MacText(header) == "02:AA:00:00:00:42", "TCP player sees the UDP sender",
                      MacText(header));
            }

            // TCP -> UDP
            byte[] fromTcp = Encoding.ASCII.GetBytes("tcp to udp");
            try
            {
                tcp.GetStream().Write(PdpFrame(macUdp, 5022, fromTcp), 0, 14 + fromTcp.Length);
                tcp.GetStream().Flush();
            }
            catch (Exception ex)
            {
                Fail("TCP player can send", ex.Message);
            }

            byte[] header2 = udp.ReadExactly(14, 5000);
            if (header2 == null)
            {
                Fail("UDP player receives the TCP frame", "nothing arrived");
            }
            else
            {
                uint size2 = BitConverter.ToUInt32(header2, 10);
                byte[] body2 = size2 > 0 ? udp.ReadExactly((int)size2, 5000) : new byte[0];
                Check(size2 == fromTcp.Length && body2 != null &&
                      Encoding.ASCII.GetString(body2) == "tcp to udp",
                      "UDP player receives the TCP frame", "");
            }

            udp.Close();
            tcp.Close();
        }

        // ------------------------------------------------------------------ packets

        private static readonly byte[] Zero = new byte[8];

        private static byte[] Mac(int a, int b, int c, int d, int e, int f)
        {
            return new byte[] { (byte)a, (byte)b, (byte)c, (byte)d, (byte)e, (byte)f };
        }

        private static string MacText(byte[] buffer)
        {
            return MacText(buffer, 0);
        }

        private static string MacText(byte[] buffer, int offset)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 6; i++)
            {
                if (i > 0) sb.Append(':');
                sb.Append(buffer[offset + i].ToString("X2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private static byte[] Init(int type, byte[] src, int sport, byte[] dst, int dport)
        {
            byte[] b = new byte[24];
            Buffer.BlockCopy(BitConverter.GetBytes(type), 0, b, 0, 4);
            Buffer.BlockCopy(src, 0, b, 4, 6);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)sport), 0, b, 12, 2);
            Buffer.BlockCopy(dst, 0, b, 14, 6);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)dport), 0, b, 22, 2);
            return b;
        }

        private static byte[] PdpFrame(byte[] dstMac, int dport, byte[] payload)
        {
            byte[] frame = new byte[14 + payload.Length];
            Buffer.BlockCopy(dstMac, 0, frame, 0, 6);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)dport), 0, frame, 8, 2);
            Buffer.BlockCopy(BitConverter.GetBytes((uint)payload.Length), 0, frame, 10, 4);
            Buffer.BlockCopy(payload, 0, frame, 14, payload.Length);
            return frame;
        }

        private static byte[] Block(byte[] payload)
        {
            byte[] block = new byte[4 + payload.Length];
            Buffer.BlockCopy(BitConverter.GetBytes((uint)payload.Length), 0, block, 0, 4);
            Buffer.BlockCopy(payload, 0, block, 4, payload.Length);
            return block;
        }

        private static byte[] ReadExactTcp(TcpClient client, int count, int timeoutMs)
        {
            byte[] buffer = new byte[count];
            int got = 0;
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            try
            {
                NetworkStream stream = client.GetStream();
                while (got < count && DateTime.UtcNow < deadline)
                {
                    int n = stream.Read(buffer, got, count - got);
                    if (n <= 0) return null;
                    got += n;
                }
            }
            catch { return null; }
            return got == count ? buffer : null;
        }

        // ------------------------------------------------------------------ socket

        /// <summary>
        /// One ENet "postoffice socket" - exactly what PPSSPP opens per PDP/PTP socket.
        /// PPSSPP drives ENet from its own pump thread, which is what makes the ACK and the
        /// first payload leave in the same datagram; the test does the same.
        /// </summary>
        private sealed class Sock
        {
            private readonly EnetHost _host;
            private readonly EnetPeer _peer;
            private readonly List<byte> _inbox = new List<byte>();
            private readonly object _sync = new object();
            private readonly string _name;
            private Thread _pump;
            private volatile bool _stop;
            private bool _peerLost;

            private Sock(EnetHost host, EnetPeer peer, string name)
            {
                _host = host;
                _peer = peer;
                _name = name;
            }

            public static Sock Open(IPAddress address, int port, string name)
            {
                EnetHost host = new EnetHost(1, 1, 0, 0);
                if (!host.Start(new IPEndPoint(IPAddress.Loopback, 0)))
                {
                    Console.WriteLine("    (" + name + ": cannot bind a local UDP port)");
                    return null;
                }

                EnetPeer peer = host.Connect(new IPEndPoint(address, port), 1);
                if (peer == null)
                {
                    host.Stop();
                    return null;
                }

                Sock sock = new Sock(host, peer, name);
                if (!sock.WaitConnected(6000))
                {
                    host.Stop();
                    return null;
                }

                sock._pump = new Thread(sock.Pump);
                sock._pump.IsBackground = true;
                sock._pump.Name = "enet-" + name;
                sock._pump.Start();
                return sock;
            }

            private bool WaitConnected(int timeoutMs)
            {
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (DateTime.UtcNow < deadline)
                {
                    EnetEvent e;
                    while (_host.TryPoll(out e))
                    {
                        if (e.Type == EnetEventType.Connect && ReferenceEquals(e.Peer, _peer)) return true;
                        if (e.Type == EnetEventType.Receive && e.Packet != null) Append(e.Packet);
                        if ((e.Type == EnetEventType.Disconnect || e.Type == EnetEventType.Timeout) &&
                            ReferenceEquals(e.Peer, _peer))
                            return false;
                    }
                    Thread.Sleep(1);
                }
                return false;
            }

            private void Pump()
            {
                while (!_stop)
                {
                    bool any = false;
                    EnetEvent e;
                    while (_host.TryPoll(out e))
                    {
                        any = true;
                        switch (e.Type)
                        {
                            case EnetEventType.Receive:
                                if (e.Packet != null) Append(e.Packet);
                                break;
                            case EnetEventType.Disconnect:
                            case EnetEventType.Timeout:
                                lock (_sync) { _peerLost = true; Monitor.PulseAll(_sync); }
                                break;
                        }
                    }
                    if (!any) Thread.Sleep(1);
                }
            }

            private void Append(EnetPacket packet)
            {
                lock (_sync)
                {
                    for (int i = 0; i < packet.Length; i++) _inbox.Add(packet.Data[i]);
                    Monitor.PulseAll(_sync);
                }
            }

            public bool Send(byte[] data)
            {
                if (_stop) return false;
                if (!_host.Send(_peer, data, 0, data.Length, 0, true)) return false;
                // PPSSPP would let the pump send on the next tick; flushing here keeps the
                // test deterministic without changing the protocol.
                _host.Flush();
                return true;
            }

            public byte[] ReadExactly(int count, int timeoutMs)
            {
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                lock (_sync)
                {
                    while (_inbox.Count < count && !_peerLost && DateTime.UtcNow < deadline)
                        Monitor.Wait(_sync, 100);

                    if (_inbox.Count < count)
                    {
                        Console.WriteLine("    (" + _name + ": wanted " + count + " bytes, got " +
                                          _inbox.Count + ")");
                        return null;
                    }

                    byte[] result = new byte[count];
                    _inbox.CopyTo(0, result, 0, count);
                    _inbox.RemoveRange(0, count);
                    return result;
                }
            }

            public void Close()
            {
                if (_stop) return;
                _stop = true;
                try { _host.Disconnect(_peer, true); } catch { }
                try { _host.Stop(); } catch { }
                try { if (_pump != null && _pump.IsAlive) _pump.Join(500); } catch { }
            }
        }
    }
}
