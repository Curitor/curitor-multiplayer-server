using System;
using Curitor.Core.Abstractions;

namespace Curitor.Multiplayer
{
    /// <summary>Cached errors for the hot paths. Rejecting a packet allocates nothing, so a flood of bad packets creates no garbage.</summary>
    public static class NetErrors
    {
        public static readonly Error SeqPlayer = new Error("mp.seq.player", "The packet has no valid player. The transport must map the sender to a PlayerId before sequencing.");
        public static readonly Error SeqDuplicate = new Error("mp.seq.duplicate", "This sequence number was already accepted (duplicate or replay). Drop the packet.");
        public static readonly Error SeqTooOld = new Error("mp.seq.too_old", "The sequence number is older than the out-of-order window. Raise SequenceConfig.Window if legitimate packets arrive that late.");
        public static readonly Error SeqTooFarAhead = new Error("mp.seq.too_far_ahead", "The sequence number jumps further ahead than SequenceConfig.MaxAhead. Treat the sender as faulty.");

        public static readonly Error IntentUnknown = new Error("mp.intent.unknown", "The intent type is not registered. Register it in the IntentTypeRegistry on both sides.");
        public static readonly Error IntentSchema = new Error("mp.intent.schema", "The intent schema version differs from the registered one. Client and server must run the same catalog.");
        public static readonly Error IntentTooLarge = new Error("mp.intent.too_large", "The intent payload exceeds the size limit registered for its type.");

        public static readonly Error RatePlayer = new Error("mp.rate.player", "The packet has no valid player; it cannot be rate limited.");
        public static readonly Error RateUnconfigured = new Error("mp.rate.unconfigured", "No rate limit is configured for this intent type. Call RateLimiter.Configure for every registered type.");
        public static readonly Error RateLimited = new Error("mp.rate.limited", "The player sent this intent type faster than its token bucket allows. Drop the intent; disconnect after repeated violations.");

        public static readonly Error EnvelopeMalformed = new Error("mp.envelope.malformed", "The intent envelope is truncated or declares a payload longer than the packet.");

        public static readonly Error SnapshotMalformed = new Error("mp.snapshot.malformed", "The snapshot packet is truncated, corrupt or has trailing bytes.");
        public static readonly Error SnapshotSchema = new Error("mp.snapshot.schema", "The snapshot declares a different field count than this codec was built for.");
        public static readonly Error SnapshotBaseline = new Error("mp.snapshot.baseline", "The delta snapshot refers to a baseline tick the receiver does not hold. Request a full snapshot.");
        public static readonly Error SnapshotTooMany = new Error("mp.snapshot.too_many", "The snapshot holds more entities than the buffer capacity. Raise the capacity or treat the packet as hostile.");
        public static readonly Error SnapshotRemoval = new Error("mp.snapshot.removal", "The delta removes or changes an entity the baseline does not contain.");
        public static readonly Error SnapshotLimit = new Error("mp.snapshot.limit", "The packet size limit is smaller than the snapshot header. Raise the limit.");
        public static readonly Error SnapshotCapacity = new Error("mp.snapshot.capacity", "A snapshot buffer is too small for the entities to encode. Raise the capacity.");
        public static readonly Error SnapshotArgument = new Error("mp.snapshot.argument", "The buffers do not share the field count of the codec, or the output aliases the baseline.");

        public static readonly Error HandshakeMalformed = new Error("mp.handshake.malformed", "The handshake request is truncated.");

        public static readonly Error TicketMalformed = new Error("mp.ticket.malformed", "The reconnect ticket is truncated or names an invalid player slot.");
        public static readonly Error TicketSignature = new Error("mp.ticket.signature", "The reconnect ticket signature does not verify. Reject the reconnect.");
        public static readonly Error TicketExpired = new Error("mp.ticket.expired", "The reconnect ticket has expired. The player must join as a new participant.");

        public static readonly Error TransportNotConnected = new Error("mp.transport.not_connected", "The peer is not connected. Call Connect first.");
        public static readonly Error TransportTooLarge = new Error("mp.transport.too_large", "The packet exceeds ITransport.MaxPacketBytes. Split it or lower the snapshot size limit.");
        public static readonly Error TransportEmpty = new Error("mp.transport.empty", "Empty packets are not sent.");
        public static readonly Error TransportUnknownPeer = new Error("mp.transport.unknown_peer", "The peer does not exist on this network.");
    }

    /// <summary>Writes little-endian primitives and varints into a caller-owned byte array. Never allocates and never throws on overflow: it sets <see cref="Overflow"/> instead and writes nothing more.</summary>
    public sealed class PacketWriter
    {
        private byte[] _buffer;
        private int _start;
        private int _end;
        private int _position;

        public bool Overflow { get; private set; }

        /// <summary>Bytes written since <see cref="Reset"/>.</summary>
        public int Length => _position - _start;

        /// <summary>Bytes the writer may use in total.</summary>
        public int Capacity => _end - _start;

        public byte[] Buffer => _buffer;
        public int Offset => _start;

        public void Reset(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(count), "The writer window must lie inside the buffer.");
            _buffer = buffer;
            _start = offset;
            _position = offset;
            _end = offset + count;
            Overflow = false;
        }

        private bool Reserve(int bytes)
        {
            if (Overflow || bytes > _end - _position) { Overflow = true; return false; }
            return true;
        }

        public void WriteByte(byte value)
        {
            if (!Reserve(1)) return;
            _buffer[_position++] = value;
        }

        public void WriteUInt16(ushort value)
        {
            if (!Reserve(2)) return;
            _buffer[_position++] = (byte)value;
            _buffer[_position++] = (byte)(value >> 8);
        }

        public void WriteUInt32(uint value)
        {
            if (!Reserve(4)) return;
            for (int i = 0; i < 4; i++) _buffer[_position++] = (byte)(value >> (8 * i));
        }

        public void WriteUInt64(ulong value)
        {
            if (!Reserve(8)) return;
            for (int i = 0; i < 8; i++) _buffer[_position++] = (byte)(value >> (8 * i));
        }

        public void WriteInt64(long value) => WriteUInt64(unchecked((ulong)value));

        public void WriteBytes(ReadOnlySpan<byte> data)
        {
            if (!Reserve(data.Length)) return;
            data.CopyTo(new Span<byte>(_buffer, _position, data.Length));
            _position += data.Length;
        }

        public void WriteVarUInt(ulong value)
        {
            if (!Reserve(VarUIntSize(value))) return;
            while (value >= 0x80)
            {
                _buffer[_position++] = (byte)(value | 0x80);
                value >>= 7;
            }
            _buffer[_position++] = (byte)value;
        }

        /// <summary>Signed varint with zig-zag mapping, so small magnitudes of either sign stay short.</summary>
        public void WriteVarInt(long value) => WriteVarUInt(ZigZag(value));

        public static int VarUIntSize(ulong value)
        {
            int size = 1;
            while (value >= 0x80) { value >>= 7; size++; }
            return size;
        }

        public static ulong ZigZag(long value) => unchecked((ulong)((value << 1) ^ (value >> 63)));

        public static long UnZigZag(ulong value) => unchecked((long)(value >> 1) ^ -(long)(value & 1));
    }

    /// <summary>Reads what <see cref="PacketWriter"/> wrote. Corrupt or truncated input sets <see cref="Failed"/> and yields zeros; it never throws and never reads outside its window.</summary>
    public sealed class PacketReader
    {
        private byte[] _buffer;
        private int _position;
        private int _end;

        public bool Failed { get; private set; }

        public int Remaining => _end - _position;

        /// <summary>Absolute index into the buffer.</summary>
        public int Position => _position;

        public void Reset(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(count), "The reader window must lie inside the buffer.");
            _buffer = buffer;
            _position = offset;
            _end = offset + count;
            Failed = false;
        }

        private bool Take(int bytes)
        {
            if (Failed || bytes < 0 || bytes > _end - _position) { Failed = true; return false; }
            return true;
        }

        public byte ReadByte()
        {
            if (!Take(1)) return 0;
            return _buffer[_position++];
        }

        public ushort ReadUInt16()
        {
            if (!Take(2)) return 0;
            ushort v = (ushort)(_buffer[_position] | _buffer[_position + 1] << 8);
            _position += 2;
            return v;
        }

        public uint ReadUInt32()
        {
            if (!Take(4)) return 0;
            uint v = 0;
            for (int i = 0; i < 4; i++) v |= (uint)_buffer[_position + i] << (8 * i);
            _position += 4;
            return v;
        }

        public ulong ReadUInt64()
        {
            if (!Take(8)) return 0;
            ulong v = 0;
            for (int i = 0; i < 8; i++) v |= (ulong)_buffer[_position + i] << (8 * i);
            _position += 8;
            return v;
        }

        public long ReadInt64() => unchecked((long)ReadUInt64());

        public ReadOnlySpan<byte> ReadSpan(int count)
        {
            if (!Take(count)) return ReadOnlySpan<byte>.Empty;
            var span = new ReadOnlySpan<byte>(_buffer, _position, count);
            _position += count;
            return span;
        }

        public ulong ReadVarUInt()
        {
            if (Failed) return 0;
            ulong result = 0;
            for (int shift = 0; shift < 70; shift += 7)
            {
                if (_position >= _end) { Failed = true; return 0; }
                byte b = _buffer[_position++];
                if (shift == 63 && b > 1) { Failed = true; return 0; }    // would overflow 64 bits
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
            }
            Failed = true;   // more than 10 continuation bytes
            return 0;
        }

        public long ReadVarInt() => PacketWriter.UnZigZag(ReadVarUInt());
    }

    /// <summary>Maps integer milli-unit positions to a fixed number of bits and back. Step size is 2^stepShift milli; the error after a round trip is at most half a step.</summary>
    public readonly struct Quantizer
    {
        public int MinMilli { get; }
        public int MaxMilli { get; }
        public int StepShift { get; }

        /// <summary>Largest quantized value.</summary>
        public int MaxValue { get; }

        /// <summary>Bits needed for <see cref="MaxValue"/>.</summary>
        public int Bits { get; }

        public Quantizer(int minMilli, int maxMilli, int stepShift)
        {
            if (maxMilli <= minMilli) throw new ArgumentOutOfRangeException(nameof(maxMilli), "The range must not be empty.");
            if (stepShift < 0 || stepShift > 30) throw new ArgumentOutOfRangeException(nameof(stepShift), "Step shift must be between 0 and 30.");
            MinMilli = minMilli;
            MaxMilli = maxMilli;
            StepShift = stepShift;
            long span = ((long)maxMilli - minMilli) >> stepShift;
            MaxValue = (int)Math.Min(span, int.MaxValue);
            int bits = 0;
            while (bits < 31 && (1L << bits) <= MaxValue) bits++;
            Bits = bits;
        }

        public int Quantize(int milli)
        {
            long clamped = Math.Min(Math.Max((long)milli, MinMilli), MaxMilli);
            return (int)Math.Min((clamped - MinMilli) >> StepShift, MaxValue);
        }

        public int Dequantize(int quantized)
        {
            long q = Math.Min(Math.Max(quantized, 0), MaxValue);
            long half = StepShift > 0 ? 1L << (StepShift - 1) : 0;
            return (int)Math.Min((long)MinMilli + (q << StepShift) + half, MaxMilli);
        }
    }
}
