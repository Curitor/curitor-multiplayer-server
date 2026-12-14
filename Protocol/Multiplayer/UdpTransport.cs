using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using Curitor.Core.Abstractions;

namespace Curitor.Multiplayer
{
    /// <summary>
    /// <see cref="ITransport"/> over UDP for clients and for a server that hosts games itself: one socket, many peers told apart by their address.
    /// The protocol lives in <see cref="UdpConnection"/> (handshake with an echoed nonce, keepalive and timeout, reliable in-order exactly-once and
    /// unreliable never-duplicated channels, packets of at most 1200 bytes); this class maps addresses to <see cref="ConnectionId"/>s, owns the socket
    /// seam <see cref="IDatagramSocket"/> and moves packets. Datagrams from unknown or unverified addresses are ignored.
    /// <para>
    /// Who is who: a peer is known in advance (<see cref="RegisterPeer"/>) or accepted on the fly (<see cref="AcceptUnregisteredPeers"/>, server mode, ids are
    /// assigned by this side, never taken from the peer). Whoever calls <see cref="Connect"/> initiates the handshake; both sides should not connect to each other at the same time.
    /// </para>
    /// <para>
    /// Time: the transport reads the clock it was given and works inside <see cref="TryReceive"/>, <see cref="Send"/> and <see cref="Pump"/>. Call
    /// <c>TryReceive</c> (or <c>Pump</c>) at least every few frames so timers, resends and acks run. Not thread safe: use it from one thread.
    /// </para>
    /// </summary>
    public sealed class UdpTransport : ITransport
    {
        private static readonly Error QueueFull = new Error("mp.transport.queue_full", "The reliable send queue of this peer is full (256 messages): the peer is not acknowledging. Send less, or disconnect the peer.");

        private sealed class Peer
        {
            public ConnectionId Id;
            public DatagramAddress Address;
            public bool Auto;
            public UdpConnection Connection;
        }

        private readonly IDatagramSocket _socket;
        private readonly UdpConfig _cfg;
        private readonly Func<long> _nowMs;
        private readonly Func<ulong> _nonce;
        private readonly UdpChallengeTable _challenges;
        private readonly Dictionary<DatagramAddress, Peer> _byAddress = new Dictionary<DatagramAddress, Peer>();
        private readonly Dictionary<uint, Peer> _byId = new Dictionary<uint, Peer>();
        private readonly List<Peer> _peers = new List<Peer>();
        private readonly byte[] _rx = new byte[2048];
        private readonly byte[] _tx = new byte[UdpWire.MaxDatagramBytes];
        private bool _acceptUnknown;
        private uint _nextAutoId;
        private int _roundRobin;

        public UdpTransport(IDatagramSocket socket, ConnectionId localId, UdpConfig config = null, Func<long> nowMs = null, Func<ulong> nonce = null)
        {
            _socket = socket ?? throw new ArgumentNullException(nameof(socket));
            LocalId = localId;
            _cfg = config ?? new UdpConfig();
            _cfg.Validate();
            if (nowMs == null)
            {
                var watch = Stopwatch.StartNew();
                nowMs = () => watch.ElapsedMilliseconds;
            }
            _nowMs = nowMs;
            _nonce = nonce ?? CreateCryptoNonce();
            _challenges = new UdpChallengeTable(_cfg.ChallengeCapacity, _cfg.ChallengeTtlMs, _nonce);
        }

        public ConnectionId LocalId { get; }

        /// <summary>Largest payload <see cref="Send"/> takes: a 1200 byte datagram minus the 14 byte header.</summary>
        public int MaxPacketBytes => UdpWire.MaxPayloadBytes;

        public long DatagramsSent { get; private set; }
        public long DatagramsReceived { get; private set; }
        public long DatagramsIgnored { get; private set; }

        public int PeerCount => _peers.Count;

        /// <summary>Round-trip time to a peer in milliseconds, -1 when unknown.</summary>
        public double GetRttMs(ConnectionId peer) => _byId.TryGetValue(peer.Value, out Peer p) && p.Connection != null ? p.Connection.SmoothedRttMs : -1;

        /// <summary>Retransmissions so far to a peer (diagnostics).</summary>
        public int GetRetransmits(ConnectionId peer) => _byId.TryGetValue(peer.Value, out Peer p) && p.Connection != null ? p.Connection.RetransmitCount : 0;

        /// <summary>Tells the transport the address of a peer. Needed to <see cref="Connect"/> to it and to accept its connection in a server that does not accept strangers.</summary>
        public void RegisterPeer(ConnectionId id, DatagramAddress address)
        {
            if (id == LocalId) throw new ArgumentException("A peer cannot have the local id.", nameof(id));
            if (_byId.ContainsKey(id.Value)) throw new ArgumentException(id + " is already registered.", nameof(id));
            if (_byAddress.ContainsKey(address)) throw new ArgumentException("This address is already registered.", nameof(address));
            AddPeer(id, address, false);
        }

        /// <summary>Server mode: accepts any address that completes the handshake, giving it the next free id from <paramref name="firstId"/> on.</summary>
        public void AcceptUnregisteredPeers(uint firstId)
        {
            _acceptUnknown = true;
            _nextAutoId = firstId;
        }

        /// <summary>The address a peer was registered or accepted with.</summary>
        public bool TryGetPeerAddress(ConnectionId peer, out DatagramAddress address)
        {
            if (_byId.TryGetValue(peer.Value, out Peer p)) { address = p.Address; return true; }
            address = default;
            return false;
        }

        public Result Connect(ConnectionId peer)
        {
            if (!_byId.TryGetValue(peer.Value, out Peer p)) return Result.Failure(NetErrors.TransportUnknownPeer);
            if (p.Connection != null && p.Connection.IsOpen) return Result.Success();
            long now = _nowMs();
            p.Connection = UdpConnection.CreateInitiator(_cfg, _nonce(), now);
            Flush(p, now);
            return Result.Success();
        }

        public void Disconnect(ConnectionId peer)
        {
            if (!_byId.TryGetValue(peer.Value, out Peer p) || p.Connection == null) return;
            int length = p.Connection.WriteDisconnect(_tx);
            if (length > 0)
                for (int i = 0; i < 3; i++) { _socket.Send(p.Address, _tx, length); DatagramsSent++; }   // repeated: there is no ack for it
            p.Connection.Close(UdpCloseReason.Local);
            Release(p);
        }

        public bool IsConnected(ConnectionId peer) => _byId.TryGetValue(peer.Value, out Peer p) && p.Connection != null && p.Connection.IsOpen;

        public Result Send(ConnectionId to, TransportChannel channel, ArraySegment<byte> data)
        {
            if (!_byId.TryGetValue(to.Value, out Peer p) || p.Connection == null || !p.Connection.IsOpen) return Result.Failure(NetErrors.TransportNotConnected);
            if (data.Count == 0) return Result.Failure(NetErrors.TransportEmpty);
            if (data.Count > MaxPacketBytes) return Result.Failure(NetErrors.TransportTooLarge);
            if (channel == TransportChannel.Reliable)
            {
                if (!p.Connection.QueueReliable(data.Array, data.Offset, data.Count)) return Result.Failure(QueueFull);
            }
            else p.Connection.QueueUnreliable(data.Array, data.Offset, data.Count);
            Flush(p, _nowMs());
            return Result.Success();
        }

        public bool TryReceive(byte[] destination, out TransportMessage message)
        {
            if (TryTake(destination, out message, out bool dropped)) return true;
            if (dropped) return false;
            Pump();
            TryTake(destination, out message, out _);
            return message.Length > 0;
        }

        private bool TryTake(byte[] destination, out TransportMessage message, out bool dropped)
        {
            dropped = false;
            int count = _peers.Count;
            for (int i = 0; i < count; i++)
            {
                int index = (_roundRobin + i) % count;
                Peer p = _peers[index];
                if (p.Connection == null) continue;
                int length = p.Connection.TakeNext(destination, out TransportChannel channel);
                if (length == -1) continue;
                _roundRobin = (index + 1) % count;
                if (length == -2) { dropped = true; message = default; return false; }
                message = new TransportMessage(p.Id, channel, length);
                return true;
            }
            message = default;
            return false;
        }

        /// <summary>Takes everything waiting on the socket, runs timers and resends, writes what is due. <see cref="TryReceive"/> calls it when nothing is ready.</summary>
        public void Pump()
        {
            long now = _nowMs();
            for (int budget = _cfg.ReceiveBudget; budget > 0 && _socket.TryReceive(_rx, out int length, out DatagramAddress from); budget--)
            {
                DatagramsReceived++;
                if (length < 1 || length > UdpWire.MaxDatagramBytes) { DatagramsIgnored++; continue; }
                Handle(now, from, length);
            }
            for (int i = _peers.Count - 1; i >= 0; i--)
            {
                Peer p = _peers[i];
                if (p.Connection == null) continue;
                Flush(p, now);
                if (!p.Connection.IsOpen) Release(p);
            }
        }

        private void Handle(long now, DatagramAddress from, int length)
        {
            _byAddress.TryGetValue(from, out Peer p);
            switch (_rx[0])
            {
                case UdpWire.Hello:
                    if (length < UdpWire.HelloBytes || !CanAccept(p)) { DatagramsIgnored++; return; }
                    if (p != null && p.Connection != null && p.Connection.IsOpen) { DatagramsIgnored++; return; }
                    int n = _challenges.WriteChallenge(from, UdpWire.ReadU64(_rx, 1), now, _tx);
                    _socket.Send(from, _tx, n);
                    DatagramsSent++;
                    return;
                case UdpWire.Connect:
                    if (length != UdpWire.NonceMessageBytes) { DatagramsIgnored++; return; }
                    ulong cn = UdpWire.ReadU64(_rx, 1);
                    ulong sn = UdpWire.ReadU64(_rx, 9);
                    if (p != null && p.Connection != null && p.Connection.IsOpen)
                    {
                        if (p.Connection.MatchesConnect(cn, sn)) p.Connection.Receive(now, _rx, length);   // the accept was lost: answer again
                        else DatagramsIgnored++;
                        return;
                    }
                    if (!CanAccept(p) || !_challenges.TryRedeem(from, cn, sn, now)) { DatagramsIgnored++; return; }
                    if (p == null) p = AddAutoPeer(from);
                    p.Connection = UdpConnection.CreateResponder(_cfg, cn, sn, now);
                    Flush(p, now);
                    return;
                default:
                    if (p == null || p.Connection == null) { DatagramsIgnored++; return; }   // unknown address: spoofed or stale, never answered
                    p.Connection.Receive(now, _rx, length);
                    return;
            }
        }

        /// <summary>An address may start a connection when it is registered, or when strangers are accepted and there is room.</summary>
        private bool CanAccept(Peer existing) => existing != null || (_acceptUnknown && _peers.Count < _cfg.MaxPeers);

        private Peer AddAutoPeer(DatagramAddress address)
        {
            while (_nextAutoId == LocalId.Value || _byId.ContainsKey(_nextAutoId)) _nextAutoId++;
            return AddPeer(new ConnectionId(_nextAutoId++), address, true);
        }

        private Peer AddPeer(ConnectionId id, DatagramAddress address, bool auto)
        {
            var p = new Peer { Id = id, Address = address, Auto = auto };
            _byId.Add(id.Value, p);
            _byAddress.Add(address, p);
            _peers.Add(p);
            return p;
        }

        /// <summary>Forgets a closed connection; a peer that was accepted on the fly is removed entirely (its address may come back as a new peer).</summary>
        private void Release(Peer p)
        {
            p.Connection = null;
            if (!p.Auto) return;
            _byId.Remove(p.Id.Value);
            _byAddress.Remove(p.Address);
            _peers.Remove(p);
        }

        private void Flush(Peer p, long now)
        {
            for (int guard = 0; guard < 512 && p.Connection.TryWrite(now, _tx, out int length); guard++)
            {
                _socket.Send(p.Address, _tx, length);
                DatagramsSent++;
            }
        }

        private static Func<ulong> CreateCryptoNonce()
        {
            RandomNumberGenerator rng = RandomNumberGenerator.Create();
            var bytes = new byte[8];
            return () =>
            {
                ulong v;
                do { rng.GetBytes(bytes); v = UdpWire.ReadU64(bytes, 0); } while (v == 0);
                return v;
            };
        }
    }
}
