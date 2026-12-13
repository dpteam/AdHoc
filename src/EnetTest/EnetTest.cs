// -----------------------------------------------------------------------------
//  Standalone loopback test for the C# ENet implementation.
//
//  Self contained by design: it does not need AdHocServer.exe, does not touch any
//  fixed port and drives both ends of the connection inside one process, so it can
//  run while a real server is up.
//
//  build+run: powershell -ExecutionPolicy Bypass -File tools\test-enet.ps1
// -----------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Dpt.AdHoc.Net.Enet;

namespace Dpt.AdHoc.EnetTest
{
    /// <summary>One ENet host plus the events it produced, pumped by the test loop.</summary>
    internal sealed class Node
    {
        internal readonly string Name;
        internal readonly EnetHost Host;
        internal readonly List<EnetEvent> Events = new List<EnetEvent>();
        internal readonly Dictionary<EnetEventType, int> Seen = new Dictionary<EnetEventType, int>();
        internal bool Frozen;

        internal Node(string name, int peerCount, int channelLimit)
        {
            Name = name;
            Host = new EnetHost(peerCount, channelLimit, 0, 0);
        }

        internal void Poll()
        {
            if (Frozen) return;

            for (int guard = 0; guard < 1024; guard++)
            {
                EnetEvent? e = Host.Poll();
                if (!e.HasValue) return;
                Events.Add(e.Value);

                int seen;
                Seen.TryGetValue(e.Value.Type, out seen);
                Seen[e.Value.Type] = seen + 1;
            }
        }

        /// <summary>How many events of that kind this node ever saw (never decreases).</summary>
        internal int CountSeen(EnetEventType type)
        {
            int seen;
            return Seen.TryGetValue(type, out seen) ? seen : 0;
        }

        internal string EventSummary()
        {
            if (Events.Count == 0) return "<none>";
            System.Text.StringBuilder text = new System.Text.StringBuilder();
            for (int i = 0; i < Events.Count; i++)
            {
                if (i > 0) text.Append(',');
                text.Append(Events[i].Type.ToString());
            }
            return text.ToString();
        }
    }

    internal static class Program
    {
        private static readonly List<Node> Nodes = new List<Node>();
        private static int _failures;
        private static int _checks;
        private static bool _verbose;

        private static int Main(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "-v" || args[i] == "--verbose") _verbose = true;
                if (args[i] == "-h" || args[i] == "--help")
                {
                    Console.WriteLine("EnetTest [-v]  - loopback self test of the C# ENet stack");
                    return 0;
                }
            }

            EnetLog.Verbose = _verbose;
            EnetLog.Sink = delegate(string line)
            {
                if (_verbose || line.IndexOf("WARN", StringComparison.Ordinal) >= 0 ||
                    line.IndexOf("ERROR", StringComparison.Ordinal) >= 0)
                    Console.WriteLine("    " + line);
            };

            Console.WriteLine();
            Console.WriteLine("DPT.AdHoc ENet loopback test");
            Console.WriteLine();

            Stopwatch total = Stopwatch.StartNew();

            try
            {
                Run();
            }
            catch (Exception ex)
            {
                Console.WriteLine("  [FAIL] unhandled exception: " + ex);
                _failures++;
            }
            finally
            {
                for (int i = 0; i < Nodes.Count; i++) Nodes[i].Host.Dispose();
            }

            total.Stop();
            Console.WriteLine();
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{0} checks, {1} failed ({2:0.0}s)", _checks, _failures, total.Elapsed.TotalSeconds));

            if (_failures == 0)
            {
                Console.WriteLine("All ENet checks passed.");
                return 0;
            }

            Console.WriteLine(_failures + " ENet check(s) failed.");
            return 1;
        }

        // ---------------------------------------------------------------- scenarios

        private static void Run()
        {
            Node server = NewNode("server", 8, 8);
            Node client = NewNode("client", 1, 1);

            Check(server.Host.Start(new IPEndPoint(IPAddress.Loopback, 0)), "server binds a random loopback port", "");
            Check(server.Host.LocalEndPoint != null && server.Host.LocalEndPoint.Port != 0,
                  "server reports its bound port",
                  server.Host.LocalEndPoint == null ? "null" : server.Host.LocalEndPoint.ToString());

            IPEndPoint serverEndPoint = new IPEndPoint(IPAddress.Loopback, server.Host.LocalEndPoint.Port);

            // The PPSSPP postoffice client calls enet_host_create(NULL, ...) - no bind.
            Check(client.Host.Start(null), "client starts unbound like enet_host_create(NULL, ...)", "");

            // --- 1. handshake -------------------------------------------------
            EnetPeer clientPeer = client.Host.Connect(serverEndPoint, 1);
            Check(clientPeer != null, "client allocates a peer for the connect", "");
            if (clientPeer == null) return;

            EnetEvent clientConnect;
            EnetEvent serverConnect;
            bool gotClientConnect = WaitFor(client, EnetEventType.Connect, 5000, out clientConnect);
            bool gotServerConnect = WaitFor(server, EnetEventType.Connect, 5000, out serverConnect);

            Check(gotClientConnect, "client gets Connect", "events=" + client.EventSummary());
            Check(gotServerConnect, "server accepts the incoming connection", "events=" + server.EventSummary());
            if (!gotClientConnect || !gotServerConnect) return;

            EnetPeer serverPeer = serverConnect.Peer;
            Check(ReferenceEquals(clientConnect.Peer, clientPeer), "client Connect event refers to the connect peer", "");
            Check(clientPeer.State == EnetPeerState.Connected, "client peer is Connected", clientPeer.State.ToString());
            Check(serverPeer.State == EnetPeerState.Connected, "server peer is Connected", serverPeer.State.ToString());
            Check(serverPeer.Address != null && serverPeer.Address.Address.Equals(IPAddress.Loopback),
                  "server learned the client address", serverPeer.Address == null ? "null" : serverPeer.Address.ToString());
            Check(clientPeer.MtuSize == EnetProtocol.HostDefaultMtu && serverPeer.MtuSize == EnetProtocol.HostDefaultMtu,
                  "default MTU negotiated on both sides",
                  clientPeer.MtuSize + "/" + serverPeer.MtuSize);

            // --- 2. reliable, 100 x 100 bytes, both directions -----------------
            const int messageCount = 100;
            const int messageSize = 100;

            for (int i = 0; i < messageCount; i++)
            {
                byte[] payload = MakeMessage(i, messageSize);
                if (!client.Host.Send(clientPeer, payload, 0, payload.Length, 0, true))
                {
                    Check(false, "queue reliable client->server message " + i, "Send returned false");
                    return;
                }
            }

            int received = WaitForPayloads(server, serverPeer, messageCount, 8000);
            Check(received == messageCount, "server received 100 reliable messages", "got " + received);
            CheckPayloadOrder(server, "client->server", 0);

            for (int i = 0; i < messageCount; i++)
            {
                byte[] payload = MakeMessage(1000 + i, messageSize);
                if (!server.Host.Send(serverPeer, payload, 0, payload.Length, 0, true))
                {
                    Check(false, "queue reliable server->client message " + i, "Send returned false");
                    return;
                }
            }

            received = WaitForPayloads(client, clientPeer, messageCount, 8000);
            Check(received == messageCount, "client received 100 reliable messages", "got " + received);
            CheckPayloadOrder(client, "server->client", 1000);

            // --- 2b. retransmission and duplicate suppression ------------------
            // Freeze the receiver so the datagram has to be retransmitted a few
            // times; the duplicate copies must be swallowed by the sequence number.
            byte[] retransmit = MakeMessage(4242, 100);
            Check(server.Host.Send(serverPeer, retransmit, 0, retransmit.Length, 0, true),
                  "queue a reliable message that has to be retransmitted", "");

            client.Frozen = true;
            Pump(250);
            client.Frozen = false;

            int copies = WaitForCopies(client, clientPeer, 4242, 3000);
            Check(copies == 1, "retransmitted reliable payload is delivered exactly once", "copies=" + copies);
            Check(clientPeer.State == EnetPeerState.Connected, "connection survives a short stall", clientPeer.State.ToString());
            client.Events.RemoveAll(IsReceive);

            // --- 3. unsequenced ------------------------------------------------
            const int unsequencedCount = 20;
            for (int i = 0; i < unsequencedCount; i++)
            {
                byte[] payload = MakeMessage(5000 + i, 60);
                if (!client.Host.Send(clientPeer, payload, 0, payload.Length, 0, false))
                {
                    Check(false, "queue unsequenced message " + i, "Send returned false");
                    return;
                }
            }

            received = WaitForPayloads(server, serverPeer, unsequencedCount, 5000);
            Check(received == unsequencedCount, "server received 20 unsequenced messages", "got " + received);
            CheckUnsequencedContent(server, 5000, unsequencedCount);

            // --- 4. fragmentation: one 40 KB payload ---------------------------
            const int bigSize = 40 * 1024;
            byte[] big = MakePattern(bigSize);
            Check(client.Host.Send(clientPeer, big, 0, big.Length, 0, true), "queue 40 KB reliable payload", "");

            EnetEvent bigEvent;
            bool gotBig = WaitForPayload(server, serverPeer, bigSize, 10000, out bigEvent);
            Check(gotBig, "server reassembled the 40 KB payload", "events=" + server.EventSummary());
            if (gotBig)
            {
                Check(bigEvent.Packet != null && bigEvent.Packet.Length == bigSize,
                      "reassembled payload has the right length",
                      bigEvent.Packet == null ? "no packet" : bigEvent.Packet.Length.ToString(CultureInfo.InvariantCulture));
                Check(bigEvent.Packet != null && SameBytes(bigEvent.Packet.Data, big),
                      "reassembled payload is byte identical", "");
            }

            // ... and the same in the other direction, to exercise the server's splitter.
            Check(server.Host.Send(serverPeer, big, 0, big.Length, 0, true), "queue 40 KB reliable payload back", "");
            bool gotBigBack = WaitForPayload(client, clientPeer, bigSize, 10000, out bigEvent);
            Check(gotBigBack, "client reassembled the 40 KB payload", "events=" + client.EventSummary());
            if (gotBigBack)
                Check(bigEvent.Packet != null && SameBytes(bigEvent.Packet.Data, big),
                      "payload is byte identical in both directions", "");

            // --- 5. liveness: nothing for 2.5 s, pings must hold it up ---------
            int serverDisconnects = server.CountSeen(EnetEventType.Disconnect) + server.CountSeen(EnetEventType.Timeout);
            int clientDisconnects = client.CountSeen(EnetEventType.Disconnect) + client.CountSeen(EnetEventType.Timeout);

            Pump(2500);

            Check(clientPeer.State == EnetPeerState.Connected, "client stays connected over 2.5 s of silence", clientPeer.State.ToString());
            Check(serverPeer.State == EnetPeerState.Connected, "server stays connected over 2.5 s of silence", serverPeer.State.ToString());
            Check(server.CountSeen(EnetEventType.Disconnect) + server.CountSeen(EnetEventType.Timeout) == serverDisconnects,
                  "no spurious disconnect on the server", server.EventSummary());
            Check(client.CountSeen(EnetEventType.Disconnect) + client.CountSeen(EnetEventType.Timeout) == clientDisconnects,
                  "no spurious disconnect on the client", client.EventSummary());
            Check(serverPeer.RoundTripTimeMs > 0, "round trip time was measured", serverPeer.RoundTripTimeMs.ToString(CultureInfo.InvariantCulture) + " ms");

            // --- 6. graceful disconnect, initiated by the server ---------------
            server.Host.Disconnect(serverPeer, false);

            EnetEvent clientBye;
            EnetEvent serverBye;
            bool clientSawBye = WaitFor(client, EnetEventType.Disconnect, 5000, out clientBye);
            bool serverSawBye = WaitFor(server, EnetEventType.Disconnect, 5000, out serverBye);

            Check(clientSawBye, "client sees the graceful disconnect", "events=" + client.EventSummary());
            Check(serverSawBye, "server completes the disconnect only after the ACK", "events=" + server.EventSummary());
            Check(clientPeer.State == EnetPeerState.Disconnected, "client peer is back to Disconnected", clientPeer.State.ToString());
            Check(serverPeer.State == EnetPeerState.Disconnected, "server peer slot is free again", serverPeer.State.ToString());

            // --- 7. reconnect, then enet_peer_disconnect_now from the client ---
            clientPeer = client.Host.Connect(serverEndPoint, 1);
            Check(clientPeer != null, "reconnect allocates the peer slot again", "");
            if (clientPeer == null) return;

            bool againClient = WaitFor(client, EnetEventType.Connect, 5000, out clientConnect);
            bool againServer = WaitFor(server, EnetEventType.Connect, 5000, out serverConnect);
            Check(againClient && againServer, "second handshake completes",
                  "client=" + client.EventSummary() + " server=" + server.EventSummary());
            if (!againClient || !againServer) return;

            serverPeer = serverConnect.Peer;

            // one round trip first, so the disconnect lands on a live connection
            byte[] ping = MakeMessage(7777, 32);
            client.Host.Send(clientPeer, ping, 0, ping.Length, 0, true);
            EnetEvent echo;
            WaitForPayload(server, serverPeer, 32, 4000, out echo);

            int serverByesBefore = server.CountSeen(EnetEventType.Disconnect);
            client.Host.Disconnect(clientPeer, true);
            Check(clientPeer.State == EnetPeerState.Disconnected, "disconnect_now resets the client immediately", clientPeer.State.ToString());

            bool sawClientNow = WaitFor(server, EnetEventType.Disconnect, 5000, out serverBye);
            Check(sawClientNow && server.CountSeen(EnetEventType.Disconnect) > serverByesBefore,
                  "server reports the unsequenced disconnect_now", "events=" + server.EventSummary());
            Check(serverPeer.State == EnetPeerState.Disconnected, "server slot freed after disconnect_now", serverPeer.State.ToString());

            // --- 8. timeout when the peer stops answering ----------------------
            clientPeer = client.Host.Connect(serverEndPoint, 1);
            if (clientPeer == null)
            {
                Check(false, "third handshake: peer slot free on the client", "");
                return;
            }

            bool thirdClient = WaitFor(client, EnetEventType.Connect, 5000, out clientConnect);
            bool thirdServer = WaitFor(server, EnetEventType.Connect, 5000, out serverConnect);
            Check(thirdClient && thirdServer, "third handshake completes",
                  "client=" + client.EventSummary() + " server=" + server.EventSummary());
            if (!thirdClient || !thirdServer) return;

            serverPeer = serverConnect.Peer;

            // Tighten the timeouts so the test does not sit for 30 seconds.
            server.Host.SetPeerTimeout(serverPeer, 2, 1500, 3000);
            server.Host.SetPeerPingInterval(serverPeer, 100);

            int timeoutsBefore = server.CountSeen(EnetEventType.Timeout);
            client.Frozen = true;

            bool sawTimeout = WaitFor(server, EnetEventType.Timeout, 12000, out serverBye);
            Check(sawTimeout, "server times out a peer that stops answering", "events=" + server.EventSummary());
            Check(server.CountSeen(EnetEventType.Timeout) > timeoutsBefore, "the event is a Timeout, not a Disconnect", "");
            Check(serverPeer.State == EnetPeerState.Disconnected, "timed out slot is freed", serverPeer.State.ToString());

            client.Frozen = false;

            // --- 9. housekeeping ----------------------------------------------
            Check(server.Host.TotalReceivedPackets > 0 && server.Host.TotalSentPackets > 0,
                  "host counters moved",
                  "rx=" + server.Host.TotalReceivedPackets + " tx=" + server.Host.TotalSentPackets);

            server.Host.Stop();
            Check(!server.Host.IsRunning, "Stop() closes the host", "");
        }

        // ---------------------------------------------------------------- helpers

        private static Node NewNode(string name, int peerCount, int channelLimit)
        {
            Node node = new Node(name, peerCount, channelLimit);
            Nodes.Add(node);
            return node;
        }

        private static void Pump(int milliseconds)
        {
            uint start = unchecked((uint)Environment.TickCount);
            while (unchecked((uint)Environment.TickCount - start) < (uint)milliseconds)
            {
                PumpOnce();
                Thread.Sleep(1);
            }
        }

        private static void PumpOnce()
        {
            for (int i = 0; i < Nodes.Count; i++) Nodes[i].Poll();
        }

        private static bool WaitFor(Node node, EnetEventType type, int timeoutMs, out EnetEvent found)
        {
            uint start = unchecked((uint)Environment.TickCount);

            while (true)
            {
                PumpOnce();

                for (int i = 0; i < node.Events.Count; i++)
                {
                    if (node.Events[i].Type == type)
                    {
                        found = node.Events[i];
                        node.Events.RemoveAt(i);
                        return true;
                    }
                }

                if (unchecked((uint)Environment.TickCount - start) >= (uint)timeoutMs) break;
                Thread.Sleep(1);
            }

            found = default(EnetEvent);
            return false;
        }

        private static bool WaitForPayload(Node node, EnetPeer peer, int length, int timeoutMs, out EnetEvent found)
        {
            uint start = unchecked((uint)Environment.TickCount);

            while (true)
            {
                PumpOnce();

                for (int i = 0; i < node.Events.Count; i++)
                {
                    EnetEvent candidate = node.Events[i];
                    if (candidate.Type == EnetEventType.Receive &&
                        ReferenceEquals(candidate.Peer, peer) &&
                        candidate.Packet != null && candidate.Packet.Length == length)
                    {
                        found = candidate;
                        node.Events.RemoveAt(i);
                        return true;
                    }
                }

                if (unchecked((uint)Environment.TickCount - start) >= (uint)timeoutMs) break;
                Thread.Sleep(1);
            }

            found = default(EnetEvent);
            return false;
        }

        /// <summary>Counts Receive events for a peer, keeping the payloads in arrival order.</summary>
        private static int WaitForPayloads(Node node, EnetPeer peer, int expected, int timeoutMs)
        {
            uint start = unchecked((uint)Environment.TickCount);

            while (true)
            {
                PumpOnce();

                int got = CountPayloads(node, peer);
                if (got >= expected) return got;

                if (unchecked((uint)Environment.TickCount - start) >= (uint)timeoutMs) return got;
                Thread.Sleep(1);
            }
        }

        private static int CountPayloads(Node node, EnetPeer peer)
        {
            int count = 0;
            for (int i = 0; i < node.Events.Count; i++)
                if (node.Events[i].Type == EnetEventType.Receive && ReferenceEquals(node.Events[i].Peer, peer)) count++;
            return count;
        }

        /// <summary>Waits for the first copy of a marked payload, then counts any duplicates.</summary>
        private static int WaitForCopies(Node node, EnetPeer peer, int marker, int timeoutMs)
        {
            uint start = unchecked((uint)Environment.TickCount);

            while (CountCopies(node, peer, marker) == 0)
            {
                PumpOnce();
                if (unchecked((uint)Environment.TickCount - start) >= (uint)timeoutMs) return 0;
                Thread.Sleep(1);
            }

            Pump(300);
            return CountCopies(node, peer, marker);
        }

        private static int CountCopies(Node node, EnetPeer peer, int marker)
        {
            int count = 0;
            for (int i = 0; i < node.Events.Count; i++)
            {
                EnetEvent e = node.Events[i];
                if (e.Type != EnetEventType.Receive || !ReferenceEquals(e.Peer, peer)) continue;
                if (e.Packet == null || e.Packet.Length < 4) continue;
                if (BitConverter.ToInt32(e.Packet.Data, 0) == marker) count++;
            }
            return count;
        }

        private static void CheckPayloadOrder(Node node, string direction, int firstIndex)
        {
            int index = 0;
            for (int i = 0; i < node.Events.Count; i++)
            {
                EnetEvent e = node.Events[i];
                if (e.Type != EnetEventType.Receive || e.Packet == null) continue;

                byte[] expected = MakeMessage(firstIndex + index, e.Packet.Length);

                if (!SameBytes(e.Packet.Data, expected))
                {
                    Check(false, "reliable payload " + direction + " is intact and ordered",
                          "message #" + index + " (len " + e.Packet.Length + ")");
                    return;
                }

                index++;
            }

            node.Events.RemoveAll(IsReceive);
            Check(true, "reliable payloads " + direction + " are intact and ordered", "");
        }

        private static void CheckUnsequencedContent(Node node, int firstIndex, int count)
        {
            bool[] seen = new bool[count];
            for (int i = 0; i < node.Events.Count; i++)
            {
                EnetEvent e = node.Events[i];
                if (e.Type != EnetEventType.Receive || e.Packet == null || e.Packet.Length != 60) continue;

                int value = BitConverter.ToInt32(e.Packet.Data, 0);
                int slot = value - firstIndex;
                if (slot >= 0 && slot < count)
                {
                    seen[slot] = seen[slot] || SameBytes(e.Packet.Data, MakeMessage(value, 60));
                }
            }

            int found = 0;
            for (int i = 0; i < count; i++) if (seen[i]) found++;

            node.Events.RemoveAll(IsReceive);
            Check(found == count, "every unsequenced payload arrived intact", "intact " + found + "/" + count);
        }

        private static bool IsReceive(EnetEvent e)
        {
            return e.Type == EnetEventType.Receive;
        }

        private static byte[] MakeMessage(int index, int length)
        {
            byte[] buffer = new byte[length];
            byte[] head = BitConverter.GetBytes(index);
            Buffer.BlockCopy(head, 0, buffer, 0, Math.Min(4, length));
            for (int i = 4; i < length; i++) buffer[i] = (byte)((index * 7 + i) & 0xFF);
            return buffer;
        }

        private static byte[] MakePattern(int length)
        {
            byte[] buffer = new byte[length];
            for (int i = 0; i < length; i++) buffer[i] = (byte)((i * 31 + (i >> 8)) & 0xFF);
            return buffer;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        private static void Check(bool condition, string name, string detail)
        {
            _checks++;
            if (condition)
            {
                Console.WriteLine("  [ok]   " + name);
            }
            else
            {
                _failures++;
                Console.WriteLine("  [FAIL] " + name + (detail.Length > 0 ? "  " + detail : ""));
            }
        }
    }
}
