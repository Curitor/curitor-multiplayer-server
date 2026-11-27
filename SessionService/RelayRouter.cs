using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;

namespace Curitor.SessionService;

/// <summary>Opaque 128-bit credential issued at join. Authorises one relay endpoint for one lobby member.</summary>
public readonly struct RelayToken : IEquatable<RelayToken>
{
    public const int Bytes = 16;
    public ulong A { get; }
    public ulong B { get; }
    public RelayToken(ulong a, ulong b) { A = a; B = b; }

    public static RelayToken Create()
    {
        Span<byte> bytes = stackalloc byte[Bytes];
        RandomNumberGenerator.Fill(bytes);
        return Read(bytes);
    }

    public static RelayToken Read(ReadOnlySpan<byte> bytes) =>
        new RelayToken(BinaryPrimitives.ReadUInt64LittleEndian(bytes), BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8)));

    public void Write(Span<byte> bytes)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, A);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.Slice(8), B);
    }

    public static bool TryParse(string hex, out RelayToken token)
    {
        token = default;
        if (hex == null || hex.Length != Bytes * 2) return false;
        Span<byte> bytes = stackalloc byte[Bytes];
        for (int i = 0; i < Bytes; i++)
            if (!byte.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bytes[i])) return false;
        token = Read(bytes);
        return true;
    }

    public override string ToString()
    {
        Span<byte> bytes = stackalloc byte[Bytes];
        Write(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public bool Equals(RelayToken other) => A == other.A && B == other.B;
    public override bool Equals(object obj) => obj is RelayToken t && Equals(t);
    public override int GetHashCode() => HashCode.Combine(A, B);
}

public interface IDatagramSender
{
    void Send(byte[] buffer, int length, SocketAddress to);
}

/// <summary>The lobby side of the relay: who may forward to whom.</summary>
public interface IRelayRegistry
{
    void AddMember(string roomId, int slot, RelayToken token);
    void RemoveMember(RelayToken token);
    void CloseRoom(string roomId);
}

public sealed class RelayLimits
{
    public int MaxPacketBytes { get; set; } = 1200;
    public double PacketsPerSecond { get; set; } = 200;
    public double BurstPackets { get; set; } = 60;
}

/// <summary>
/// Forwards datagrams between the host of a lobby (slot 0) and its clients, and nowhere else.
/// Wire format: byte 0 = kind (1 bind, 2 data, 3 bind acknowledgement), byte 1 = slot, rest = payload.
/// A member first sends Bind with its 16-byte token. After that every Data datagram from a client goes to the host
/// (slot rewritten to the sender's slot); from the host it goes to the slot in byte 1, or to all clients with slot 255.
/// The payload is never read. Handling a datagram allocates nothing once the sender is bound.
/// </summary>
public sealed class RelayRouter : IRelayRegistry
{
    public const byte KindBind = 1, KindData = 2, KindBindAck = 3;
    public const byte BroadcastSlot = 255;
    public const int HeaderBytes = 2;
    public const int BindBytes = HeaderBytes + RelayToken.Bytes;
    private const int MaxSlots = 16;

    private sealed class Member
    {
        public Room Room;
        public int Slot;
        public RelayToken Token;
        public SocketAddress Endpoint;
        public double Bucket;
        public long LastStamp;
    }

    private sealed class Room
    {
        public string Id;
        public readonly Member[] Members = new Member[MaxSlots];
    }

    private readonly object _gate = new();
    private readonly Dictionary<RelayToken, Member> _byToken = new();
    private readonly Dictionary<SocketAddress, Member> _byEndpoint = new();
    private readonly Dictionary<string, Room> _rooms = new();
    private readonly RelayLimits _limits;
    private readonly ServiceMetrics _metrics;

    public RelayRouter(RelayLimits limits, ServiceMetrics metrics)
    {
        _limits = limits;
        _metrics = metrics;
    }

    public int MemberCount { get { lock (_gate) return _byToken.Count; } }

    public void AddMember(string roomId, int slot, RelayToken token)
    {
        if (slot < 0 || slot >= MaxSlots) throw new ArgumentOutOfRangeException(nameof(slot));
        lock (_gate)
        {
            if (!_rooms.TryGetValue(roomId, out var room)) _rooms[roomId] = room = new Room { Id = roomId };
            var m = new Member { Room = room, Slot = slot, Token = token, Bucket = _limits.BurstPackets };
            room.Members[slot] = m;
            _byToken[token] = m;
        }
    }

    public void RemoveMember(RelayToken token)
    {
        lock (_gate)
        {
            if (!_byToken.Remove(token, out var m)) return;
            if (m.Endpoint != null) _byEndpoint.Remove(m.Endpoint);
            m.Room.Members[m.Slot] = null;
        }
    }

    public void CloseRoom(string roomId)
    {
        lock (_gate)
        {
            if (!_rooms.Remove(roomId, out var room)) return;
            foreach (var m in room.Members)
            {
                if (m == null) continue;
                _byToken.Remove(m.Token);
                if (m.Endpoint != null) _byEndpoint.Remove(m.Endpoint);
            }
        }
    }

    /// <summary>Handles one received datagram. <paramref name="buffer"/> is rewritten in place and may be reused by the caller afterwards.</summary>
    public void Handle(byte[] buffer, int length, SocketAddress from, long timestamp, long timestampFrequency, IDatagramSender sender)
    {
        if (length > _limits.MaxPacketBytes) { _metrics.Oversize(); return; }
        if (length < HeaderBytes) { _metrics.Malformed(); return; }
        lock (_gate)
        {
            if (_byEndpoint.TryGetValue(from, out var member))
            {
                if (!TakeToken(member, timestamp, timestampFrequency)) { _metrics.RateLimited(); return; }
                if (buffer[0] == KindData) Forward(member, buffer, length, sender);
                else if (buffer[0] == KindBind) Bind(buffer, length, from, sender);
                else _metrics.Malformed();
                return;
            }
            if (buffer[0] != KindBind || length != BindBytes) { _metrics.Unknown(); return; }
            Bind(buffer, length, from, sender);
        }
    }

    private void Bind(byte[] buffer, int length, SocketAddress from, IDatagramSender sender)
    {
        if (length != BindBytes) { _metrics.Malformed(); return; }
        var token = RelayToken.Read(new ReadOnlySpan<byte>(buffer, HeaderBytes, RelayToken.Bytes));
        if (!_byToken.TryGetValue(token, out var member)) { _metrics.Unknown(); return; }
        if (member.Endpoint == null || !member.Endpoint.Equals(from))
        {
            // First bind or a NAT rebinding: the only place that allocates, once per member endpoint.
            if (member.Endpoint != null) _byEndpoint.Remove(member.Endpoint);
            var copy = new SocketAddress(from.Family, from.Size);
            from.Buffer.CopyTo(copy.Buffer);
            member.Endpoint = copy;
            _byEndpoint[copy] = member;
            _metrics.Bound();
        }
        buffer[0] = KindBindAck;
        buffer[1] = (byte)member.Slot;
        sender.Send(buffer, HeaderBytes, member.Endpoint);
    }

    private void Forward(Member from, byte[] buffer, int length, IDatagramSender sender)
    {
        var members = from.Room.Members;
        if (from.Slot == 0)
        {
            byte target = buffer[1];
            buffer[1] = 0;
            if (target == BroadcastSlot)
            {
                for (int i = 1; i < MaxSlots; i++) if (members[i] != null) SendTo(members[i], buffer, length, sender);
            }
            else if (target > 0 && target < MaxSlots) SendTo(members[target], buffer, length, sender);
            else _metrics.Unknown();
        }
        else
        {
            buffer[1] = (byte)from.Slot;
            SendTo(members[0], buffer, length, sender);
        }
    }

    private void SendTo(Member to, byte[] buffer, int length, IDatagramSender sender)
    {
        if (to == null || to.Endpoint == null) { _metrics.Unknown(); return; }
        sender.Send(buffer, length, to.Endpoint);
        _metrics.Forwarded(length);
    }

    private bool TakeToken(Member m, long now, long frequency)
    {
        if (m.LastStamp != 0)
        {
            double refill = (now - m.LastStamp) * _limits.PacketsPerSecond / frequency;
            m.Bucket = Math.Min(_limits.BurstPackets, m.Bucket + refill);
        }
        m.LastStamp = now;
        if (m.Bucket < 1) return false;
        m.Bucket -= 1;
        return true;
    }
}
