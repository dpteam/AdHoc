using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Dpt.AdHoc.Net.Enet;

namespace Dpt.AdHoc.Net
{
    /// <summary>
    /// One ENet peer presented as a byte stream.
    ///
    /// PPSSPP 2.0 can carry the aemu_postoffice relay (and adhocctl) over ENet/UDP when
    /// "AdhocUseUdp" is on. The client reassembles ENet packets into a stream (client/enet.c,
    /// _recv_enet: it concatenates packets per channel and even splits a packet across reads),
    /// so from the server side a peer is just a pipe of bytes - the exact same pipe a TCP
    /// connection gives us. This class turns an ENet peer into a Stream so RelayServer and
    /// AdhocServer can reuse their existing session code without a second protocol parser.
    ///
    /// Reads block for up to <see cref="ReadWaitMs"/> and then throw an IOException whose inner
    /// SocketException is <see cref="SocketError.TimedOut"/> - the same shape a NetworkStream
    /// with ReceiveTimeout produces, which the callers already recognise as "keep waiting".
    /// Reads return 0 only when the peer is gone (EOF), again like a TCP socket.
    /// </summary>
    public sealed class EnetStream : Stream
    {
        /// <summary>How long a single Read waits before reporting a timeout.</summary>
        public const int ReadWaitMs = 1000;

        /// <summary>
        /// Safety valve: if the relay thread stops draining a peer we close it instead of
        /// growing the process without bound. A healthy client drains continuously.
        /// </summary>
        private const int MaxQueuedBytes = 4 * 1024 * 1024;

        private readonly EnetListener _owner;
        private readonly EnetHost _host;
        private readonly EnetPeer _peer;
        private readonly IPEndPoint _remote;
        private readonly object _sync = new object();
        private readonly Queue<byte[]> _chunks = new Queue<byte[]>();

        private int _headOffset;
        private long _queuedBytes;
        private bool _closed;
        private bool _disposed;
        private string _closeReason = "";

        internal EnetStream(EnetListener owner, EnetHost host, EnetPeer peer, IPEndPoint remote)
        {
            _owner = owner;
            _host = host;
            _peer = peer;
            _remote = remote;
        }

        /// <summary>ENet peer behind this stream (reference becomes stale after disconnect).</summary>
        public EnetPeer Peer { get { return _peer; } }

        /// <summary>Remote UDP endpoint of the player.</summary>
        public IPEndPoint RemoteEndPoint { get { return _remote; } }

        /// <summary>Short reason the stream was closed, for logs.</summary>
        public string CloseReason { get { lock (_sync) { return _closeReason; } } }

        /// <summary>True once the peer is gone or the stream was closed locally.</summary>
        public bool IsClosed { get { lock (_sync) { return _closed; } } }

        /// <summary>Bytes received from the peer and not yet read by the consumer.</summary>
        public int QueuedBytes { get { lock (_sync) { return (int)_queuedBytes; } } }

        // ---------------------------------------------------------------- producer

        /// <summary>Called by the pump thread for every received ENet packet.</summary>
        internal void Push(byte[] data, int offset, int count)
        {
            if (data == null || count <= 0) return;

            byte[] copy = new byte[count];
            Buffer.BlockCopy(data, offset, copy, 0, count);

            bool overflow = false;
            lock (_sync)
            {
                if (_closed) return;
                _chunks.Enqueue(copy);
                _queuedBytes += count;
                if (_queuedBytes > MaxQueuedBytes) overflow = true;
                Monitor.PulseAll(_sync);
            }

            if (overflow) Close("rx-overflow");
        }

        /// <summary>Called by the pump thread when ENet reports Disconnect/Timeout.</summary>
        internal void MarkRemoteClosed(string reason)
        {
            lock (_sync)
            {
                if (_closed) return;
                _closed = true;
                _closeReason = reason ?? "";
                Monitor.PulseAll(_sync);
            }
        }

        // ------------------------------------------------------------------- stream

        /// <summary>Always true: the relay reads game bytes from here.</summary>
        public override bool CanRead { get { return true; } }

        /// <summary>Always true: the relay writes forwarded bytes here.</summary>
        public override bool CanWrite { get { return true; } }

        /// <summary>Seeking is meaningless for a live network pipe.</summary>
        public override bool CanSeek { get { return false; } }

        /// <summary>Not supported.</summary>
        public override long Length { get { throw new NotSupportedException(); } }

        /// <summary>Not supported.</summary>
        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }

        /// <summary>Not supported.</summary>
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }

        /// <summary>Not supported.</summary>
        public override void SetLength(long value) { throw new NotSupportedException(); }

        /// <summary>
        /// Sends the buffer as one reliable ENet message on channel 0. ENet splits it into
        /// fragments when it is larger than the MTU, and the client reassembles it back into
        /// the stream, so callers can write arbitrary sizes.
        /// </summary>
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException("buffer");
            if (offset < 0 || count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException("count");
            if (count == 0) return;

            lock (_sync) { if (_closed) throw new IOException("ENet session is closed"); }

            if (!_host.Send(_peer, buffer, offset, count, 0, true))
                throw new IOException("ENet send failed");
        }

        /// <summary>
        /// Reads whatever is queued, waiting up to <see cref="ReadWaitMs"/>. Throws an
        /// IOException carrying SocketError.TimedOut when nothing arrives in time (callers
        /// treat that as "still alive, keep waiting") and returns 0 once the peer is gone.
        /// </summary>
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException("buffer");
            if (offset < 0 || count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException("count");
            if (count == 0) return 0;

            lock (_sync)
            {
                while (_chunks.Count == 0 && !_closed)
                {
                    if (!Monitor.Wait(_sync, ReadWaitMs) && _chunks.Count == 0 && !_closed)
                        throw TimedOut();
                }

                if (_chunks.Count == 0) return 0;

                int copied = 0;
                while (copied < count && _chunks.Count > 0)
                {
                    byte[] head = _chunks.Peek();
                    int available = head.Length - _headOffset;
                    int take = Math.Min(available, count - copied);
                    Buffer.BlockCopy(head, _headOffset, buffer, offset + copied, take);
                    copied += take;
                    _headOffset += take;
                    _queuedBytes -= take;
                    if (_headOffset >= head.Length)
                    {
                        _chunks.Dequeue();
                        _headOffset = 0;
                    }
                }
                return copied;
            }
        }

        /// <summary>
        /// Data is transmitted by the listener's pump thread, so there is nothing to flush
        /// synchronously. Kept as a no-op instead of forcing a send under the caller's lock.
        /// </summary>
        public override void Flush()
        {
        }

        /// <summary>
        /// Closes the session: tells the client we are going away (ENet DISCONNECT) and wakes
        /// any thread blocked in <see cref="Read"/>.
        /// </summary>
        public override void Close()
        {
            Close("closed");
        }

        /// <summary>Closes the session with a reason that ends up in the relay log.</summary>
        /// <param name="reason">Short machine-readable reason.</param>
        public void Close(string reason)
        {
            lock (_sync)
            {
                if (_closed)
                {
                    Monitor.PulseAll(_sync);
                    return;
                }
                _closed = true;
                _closeReason = reason ?? "";
                Monitor.PulseAll(_sync);
            }

            try { _host.Disconnect(_peer, true); } catch { }
            if (_owner != null) _owner.ForgetStream(this);
        }

        /// <summary>Releases the stream; disposal closes the peer like a TCP close would.</summary>
        /// <param name="disposing">True when called from <see cref="Dispose(bool)"/>.</param>
        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing) Close("disposed");
            }
            base.Dispose(disposing);
        }

        private static IOException TimedOut()
        {
            return new IOException("ENet read timed out",
                                    new SocketException((int)SocketError.TimedOut));
        }
    }
}
