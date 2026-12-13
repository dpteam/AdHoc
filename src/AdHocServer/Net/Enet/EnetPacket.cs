using System;

namespace Dpt.AdHoc.Net.Enet
{
    /// <summary>Flags describing how a packet must be delivered (see ENET_PACKET_FLAG_*).</summary>
    [Flags]
    public enum EnetPacketFlags
    {
        /// <summary>Plain sequenced packet; may be fragmented unreliably.</summary>
        None = 0,
        /// <summary>Packet must be delivered and is retransmitted until acknowledged.</summary>
        Reliable = 1 << 0,
        /// <summary>Packet is not sequenced against the reliable stream.</summary>
        Unsequenced = 1 << 1,
        /// <summary>Packet data is supplied by the caller and must not be copied.</summary>
        NoAllocate = 1 << 2,
        /// <summary>Packet is fragmented with unreliable fragments instead of reliable ones.</summary>
        UnreliableFragment = 1 << 3,
        /// <summary>Packet left every queue it was entered into.</summary>
        Sent = 1 << 8
    }

    /// <summary>
    /// A chunk of application payload, either queued for sending or freshly received.
    ///
    /// The layout mirrors ENet's <c>ENetPacket</c>: the buffer is never shared between
    /// two logical packets, fragments reference the same packet through
    /// <see cref="ReferenceCount"/>.
    /// </summary>
    public sealed class EnetPacket
    {
        private readonly byte[] _data;
        private readonly int _length;
        private readonly EnetPacketFlags _flags;
        private int _referenceCount;

        /// <summary>Creates a packet that owns its payload.</summary>
        /// <param name="data">Source buffer; may be null when <paramref name="length"/> is 0.</param>
        /// <param name="offset">Offset of the payload inside <paramref name="data"/>.</param>
        /// <param name="length">Payload length in bytes.</param>
        /// <param name="flags">Delivery flags.</param>
        public EnetPacket(byte[] data, int offset, int length, EnetPacketFlags flags)
        {
            if (length < 0) throw new ArgumentOutOfRangeException("length");
            _flags = flags;
            _length = length;
            if (length == 0)
            {
                _data = new byte[0];
                return;
            }
            _data = new byte[length];
            if (data != null) Buffer.BlockCopy(data, offset, _data, 0, length);
        }

        /// <summary>Creates an empty payload buffer of the given size (used by fragment reassembly).</summary>
        /// <param name="length">Number of bytes to reserve.</param>
        /// <param name="flags">Delivery flags.</param>
        public EnetPacket(int length, EnetPacketFlags flags)
        {
            if (length < 0) throw new ArgumentOutOfRangeException("length");
            _flags = flags;
            _length = length;
            _data = length == 0 ? new byte[0] : new byte[length];
        }

        /// <summary>Payload buffer. Only the first <see cref="Length"/> bytes are meaningful.</summary>
        public byte[] Data { get { return _data; } }

        /// <summary>Payload length in bytes.</summary>
        public int Length { get { return _length; } }

        /// <summary>Delivery flags the packet was created with.</summary>
        public EnetPacketFlags Flags { get { return _flags; } }

        /// <summary>True when the packet must be delivered reliably.</summary>
        public bool IsReliable { get { return (_flags & EnetPacketFlags.Reliable) != 0; } }

        /// <summary>True when the packet is exempt from sequencing.</summary>
        public bool IsUnsequenced { get { return (_flags & EnetPacketFlags.Unsequenced) != 0; } }

        /// <summary>True when the packet is fragmented with unreliable fragments.</summary>
        public bool IsUnreliableFragment
        {
            get { return (_flags & (EnetPacketFlags.Reliable | EnetPacketFlags.UnreliableFragment)) == EnetPacketFlags.UnreliableFragment; }
        }

        /// <summary>Number of queues currently holding the packet.</summary>
        public int ReferenceCount
        {
            get { return _referenceCount; }
            internal set { _referenceCount = value; }
        }

        /// <summary>Copy of the payload, handy for logging and tests.</summary>
        /// <returns>A new array with the packet content.</returns>
        public byte[] ToArray()
        {
            byte[] copy = new byte[_length];
            Buffer.BlockCopy(_data, 0, copy, 0, _length);
            return copy;
        }
    }
}
