using System;
using System.Collections.Generic;
using Curitor.Core.Abstractions;

namespace Curitor.Multiplayer
{
    /// <summary>Opaque id of a peer on a transport. The transport assigns it and maps it to a sender; game code never trusts a peer-supplied id.</summary>
    public readonly struct ConnectionId : IEquatable<ConnectionId>
    {
        public uint Value { get; }

        public ConnectionId(uint value) { Value = value; }

        public bool Equals(ConnectionId other) => Value == other.Value;
        public override bool Equals(object obj) => obj is ConnectionId other && Equals(other);
        public override int GetHashCode() => unchecked((int)Value);
        public override string ToString() => "Conn#" + Value;
        public static bool operator ==(ConnectionId a, ConnectionId b) => a.Value == b.Value;
        public static bool operator !=(ConnectionId a, ConnectionId b) => a.Value != b.Value;
    }

    public enum TransportChannel : byte
    {
        /// <summary>Delivered, in order, exactly once while connected. For intents, lobby and handshake.</summary>
        Reliable,
        /// <summary>May be lost or arrive out of order, never duplicated. For snapshots.</summary>
        Unreliable
    }

    public readonly struct TransportMessage
    {
        public ConnectionId From { get; }
        public TransportChannel Channel { get; }
        public int Length { get; }

        public TransportMessage(ConnectionId from, TransportChannel channel, int length)
        {
            From = from;
            Channel = channel;
            Length = length;
        }
    }

    /// <summary>
    /// Byte transport between peers. Adapters (UGS relay, LAN, NGO, tests) implement it; everything above works on byte segments
    /// and knows nothing of the network library. Contract suite: <c>TransportContract</c> in the test assembly.
    /// </summary>
    [ExtensionPoint]
    public interface ITransport
    {
        ConnectionId LocalId { get; }

        /// <summary>Largest packet <see cref="Send"/> accepts (MTU-safe).</summary>
        int MaxPacketBytes { get; }

        Result Connect(ConnectionId peer);

        void Disconnect(ConnectionId peer);

        bool IsConnected(ConnectionId peer);

        /// <summary>Queues a copy of the segment for the peer; the caller may reuse its buffer at once.</summary>
        Result Send(ConnectionId to, TransportChannel channel, ArraySegment<byte> data);

        /// <summary>
        /// Takes the next delivered packet into <paramref name="destination"/>. Returns false when nothing is ready, or when the next packet
        /// is larger than the destination (that packet is dropped).
        /// </summary>
        bool TryReceive(byte[] destination, out TransportMessage message);
    }

    /// <summary>Latency, loss and the random seed of a <see cref="FakeNetwork"/>. All values are data.</summary>
    public readonly struct FakeNetworkConfig
    {
        public ulong Seed { get; }
        public int MinLatencyTicks { get; }
        public int MaxLatencyTicks { get; }

        /// <summary>Loss of unreliable packets in parts per thousand.</summary>
        public int LossPermille { get; }

        public FakeNetworkConfig(ulong seed, int minLatencyTicks, int maxLatencyTicks, int lossPermille)
        {
            if (minLatencyTicks < 0 || maxLatencyTicks < minLatencyTicks) throw new ArgumentOutOfRangeException(nameof(maxLatencyTicks), "Latency must satisfy 0 <= min <= max.");
            if (lossPermille < 0 || lossPermille > 1000) throw new ArgumentOutOfRangeException(nameof(lossPermille), "Loss is 0 to 1000 per mille.");
            Seed = seed;
            MinLatencyTicks = minLatencyTicks;
            MaxLatencyTicks = maxLatencyTicks;
            LossPermille = lossPermille;
        }
    }

    /// <summary>In-memory network for tests and offline demos: seeded latency and loss, driven by an <see cref="IClock"/>, fully deterministic.</summary>
    public sealed class FakeNetwork
    {
        internal const int Mtu = 1200;

        private readonly IClock _clock;
        private readonly FakeNetworkConfig _config;
        private readonly Pcg32Random _random;
        private readonly Dictionary<uint, FakeTransport> _endpoints = new Dictionary<uint, FakeTransport>();
        private long _sequence;

        public FakeNetwork(IClock clock, FakeNetworkConfig config)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _config = config;
            _random = new Pcg32Random(config.Seed);
        }

        internal IClock Clock => _clock;

        public FakeTransport CreateEndpoint(ConnectionId id)
        {
            if (_endpoints.ContainsKey(id.Value)) throw new ArgumentException(id + " already exists on this network.", nameof(id));
            var endpoint = new FakeTransport(this, id);
            _endpoints.Add(id.Value, endpoint);
            return endpoint;
        }

        internal bool TryGetEndpoint(ConnectionId id, out FakeTransport endpoint) => _endpoints.TryGetValue(id.Value, out endpoint);

        internal void Route(FakeTransport from, FakeTransport to, TransportChannel channel, ArraySegment<byte> data)
        {
            if (channel == TransportChannel.Unreliable && _config.LossPermille > 0 && _random.NextInt(0, 1000) < _config.LossPermille) return;
            int latency = _config.MinLatencyTicks == _config.MaxLatencyTicks ? _config.MinLatencyTicks : _random.NextInt(_config.MinLatencyTicks, _config.MaxLatencyTicks + 1);
            long deliver = _clock.Tick + latency;
            if (channel == TransportChannel.Reliable) deliver = from.OrderReliable(to.LocalId, deliver);
            var copy = new byte[data.Count];
            Buffer.BlockCopy(data.Array, data.Offset, copy, 0, data.Count);
            to.Enqueue(new FakeTransport.Pending(deliver, _sequence++, from.LocalId, channel, copy));
        }
    }

    public sealed class FakeTransport : ITransport
    {
        internal readonly struct Pending
        {
            public readonly long DeliverTick;
            public readonly long Order;
            public readonly ConnectionId From;
            public readonly TransportChannel Channel;
            public readonly byte[] Data;

            public Pending(long deliverTick, long order, ConnectionId from, TransportChannel channel, byte[] data)
            {
                DeliverTick = deliverTick;
                Order = order;
                From = from;
                Channel = channel;
                Data = data;
            }
        }

        private readonly FakeNetwork _network;
        private readonly HashSet<uint> _connected = new HashSet<uint>();
        private readonly Dictionary<uint, long> _lastReliable = new Dictionary<uint, long>();
        private readonly List<Pending> _inbox = new List<Pending>();

        internal FakeTransport(FakeNetwork network, ConnectionId id)
        {
            _network = network;
            LocalId = id;
        }

        public ConnectionId LocalId { get; }

        public int MaxPacketBytes => FakeNetwork.Mtu;

        public Result Connect(ConnectionId peer)
        {
            if (peer == LocalId || !_network.TryGetEndpoint(peer, out FakeTransport other)) return Result.Failure(NetErrors.TransportUnknownPeer);
            _connected.Add(peer.Value);
            other._connected.Add(LocalId.Value);
            return Result.Success();
        }

        public void Disconnect(ConnectionId peer)
        {
            _connected.Remove(peer.Value);
            if (_network.TryGetEndpoint(peer, out FakeTransport other)) other._connected.Remove(LocalId.Value);
        }

        public bool IsConnected(ConnectionId peer) => _connected.Contains(peer.Value);

        public Result Send(ConnectionId to, TransportChannel channel, ArraySegment<byte> data)
        {
            if (!_connected.Contains(to.Value) || !_network.TryGetEndpoint(to, out FakeTransport target)) return Result.Failure(NetErrors.TransportNotConnected);
            if (data.Count == 0) return Result.Failure(NetErrors.TransportEmpty);
            if (data.Count > MaxPacketBytes) return Result.Failure(NetErrors.TransportTooLarge);
            _network.Route(this, target, channel, data);
            return Result.Success();
        }

        public bool TryReceive(byte[] destination, out TransportMessage message)
        {
            long now = _network.Clock.Tick;
            int best = -1;
            for (int i = 0; i < _inbox.Count; i++)
            {
                Pending p = _inbox[i];
                if (p.DeliverTick > now) continue;
                if (best < 0 || p.DeliverTick < _inbox[best].DeliverTick || (p.DeliverTick == _inbox[best].DeliverTick && p.Order < _inbox[best].Order)) best = i;
            }
            if (best < 0) { message = default; return false; }
            Pending next = _inbox[best];
            _inbox.RemoveAt(best);
            if (next.Data.Length > destination.Length) { message = default; return false; }
            Buffer.BlockCopy(next.Data, 0, destination, 0, next.Data.Length);
            message = new TransportMessage(next.From, next.Channel, next.Data.Length);
            return true;
        }

        internal void Enqueue(Pending pending) => _inbox.Add(pending);

        /// <summary>Reliable packets never overtake each other: a later send is delivered at the same tick or later than the previous one.</summary>
        internal long OrderReliable(ConnectionId to, long deliverTick)
        {
            if (_lastReliable.TryGetValue(to.Value, out long last) && last > deliverTick) deliverTick = last;
            _lastReliable[to.Value] = deliverTick;
            return deliverTick;
        }
    }
}
