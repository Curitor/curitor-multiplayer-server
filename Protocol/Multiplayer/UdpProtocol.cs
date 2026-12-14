using System;

namespace Curitor.Multiplayer
{
    /// <summary>Address of a datagram peer as plain data (IPv4 or IPv6 plus port), so the protocol core needs no socket types and the address is a dictionary key without allocation.</summary>
    public readonly struct DatagramAddress : IEquatable<DatagramAddress>
    {
        public ulong High { get; }
        public ulong Low { get; }
        public ushort Port { get; }

        public DatagramAddress(ulong high, ulong low, ushort port)
        {
            High = high;
            Low = low;
            Port = port;
        }

        public bool Equals(DatagramAddress other) => High == other.High && Low == other.Low && Port == other.Port;
        public override bool Equals(object obj) => obj is DatagramAddress other && Equals(other);
        public override int GetHashCode() => unchecked((int)(High * 31 + Low * 17 + Port));
        public override string ToString() => High.ToString("x") + ":" + Low.ToString("x") + ":" + Port;
    }

    /// <summary>
    /// The datagram socket seam of <see cref="UdpTransport"/>. The real implementation is <see cref="SystemUdpSocket"/>; tests inject a lossy in-memory one.
    /// Both calls must never block.
    /// </summary>
    public interface IDatagramSocket
    {
        /// <summary>Takes the next datagram into <paramref name="buffer"/>; false when none is waiting.</summary>
        bool TryReceive(byte[] buffer, out int length, out DatagramAddress from);

        /// <summary>Sends the first <paramref name="length"/> bytes. Loss is allowed; errors are swallowed (UDP).</summary>
        void Send(DatagramAddress to, byte[] buffer, int length);
    }

    /// <summary>Timing and size data of the UDP protocol. Everything is data; the defaults suit internet play.</summary>
    public sealed class UdpConfig
    {
        /// <summary>Silence after which an empty packet keeps the link alive.</summary>
        public int KeepAliveMs { get; set; } = 1000;

        /// <summary>No packet from the peer for this long (or no handshake completed in this time) closes the connection.</summary>
        public int TimeoutMs { get; set; } = 10000;

        public int HandshakeRetryMs { get; set; } = 250;
        public int InitialRtoMs { get; set; } = 200;
        public int MinRtoMs { get; set; } = 30;
        public int MaxRtoMs { get; set; } = 2000;

        /// <summary>Peers an accepting transport holds at once.</summary>
        public int MaxPeers { get; set; } = 64;

        /// <summary>Handshakes in flight an accepting transport remembers (oldest are evicted).</summary>
        public int ChallengeCapacity { get; set; } = 128;

        public int ChallengeTtlMs { get; set; } = 5000;

        /// <summary>Datagrams one <see cref="UdpTransport.Pump"/> takes from the socket at most.</summary>
        public int ReceiveBudget { get; set; } = 4096;

        public void Validate()
        {
            if (KeepAliveMs < 1 || TimeoutMs <= KeepAliveMs) throw new ArgumentException("TimeoutMs must exceed KeepAliveMs, both positive.");
            if (HandshakeRetryMs < 1 || InitialRtoMs < 1 || MinRtoMs < 1 || MaxRtoMs < MinRtoMs) throw new ArgumentException("Retry and RTO values must be positive with MinRtoMs <= MaxRtoMs.");
            if (MaxPeers < 1 || ChallengeCapacity < 1 || ChallengeTtlMs < 1 || ReceiveBudget < 1) throw new ArgumentException("Peer, challenge and receive budgets must be positive.");
        }
    }

    /// <summary>Wire constants and little-endian helpers of the UDP protocol.</summary>
    public static class UdpWire
    {
        /// <summary>No datagram is larger (stays below a typical internet MTU after IP and UDP headers).</summary>
        public const int MaxDatagramBytes = 1200;

        public const byte Hello = 1;
        public const byte Challenge = 2;
        public const byte Connect = 3;
        public const byte Accept = 4;
        public const byte Data = 5;
        public const byte Disconnect = 6;

        /// <summary>Hello is padded to this size so a challenge never amplifies traffic towards a spoofed address.</summary>
        public const int HelloBytes = 32;

        public const int NonceMessageBytes = 17;
        public const int DisconnectBytes = 5;

        /// <summary>type, token(4), ack(2), ackBits(4), channel, seq(2).</summary>
        public const int DataHeaderBytes = 14;

        public const int MaxPayloadBytes = MaxDatagramBytes - DataHeaderBytes;

        public const byte ChannelNone = 0;
        public const byte ChannelReliable = 1;
        public const byte ChannelUnreliable = 2;

        public static void WriteU16(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        public static void WriteU32(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
        public static void WriteU64(byte[] b, int o, ulong v) { WriteU32(b, o, (uint)v); WriteU32(b, o + 4, (uint)(v >> 32)); }
        public static ushort ReadU16(byte[] b, int o) => (ushort)(b[o] | b[o + 1] << 8);
        public static uint ReadU32(byte[] b, int o) => (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24);
        public static ulong ReadU64(byte[] b, int o) => ReadU32(b, o) | (ulong)ReadU32(b, o + 4) << 32;

        /// <summary>The per-connection token every data packet carries; derived from both handshake nonces.</summary>
        public static uint Token(ulong clientNonce, ulong serverNonce)
        {
            ulong x = clientNonce * 0x9E3779B97F4A7C15UL ^ (serverNonce + 0xC2B2AE3D27D4EB4FUL) * 0xFF51AFD7ED558CCDUL;
            x ^= x >> 29;
            uint t = (uint)(x ^ x >> 32);
            return t == 0 ? 1u : t;
        }
    }

    /// <summary>
    /// Responder side of the handshake: remembers the nonce it issued per address in a fixed table, so an address that never answers cannot hold memory.
    /// A peer is accepted only when it echoes the issued nonce, which proves it can receive at the address it claims (anti-spoof).
    /// </summary>
    public sealed class UdpChallengeTable
    {
        private struct Entry
        {
            public bool Used;
            public DatagramAddress Address;
            public ulong ClientNonce;
            public ulong ServerNonce;
            public long Expiry;
        }

        private readonly Entry[] _entries;
        private readonly Func<ulong> _nonce;
        private readonly long _ttlMs;

        public UdpChallengeTable(int capacity, long ttlMs, Func<ulong> nonce)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
            _entries = new Entry[capacity];
            _ttlMs = ttlMs;
            _nonce = nonce ?? throw new ArgumentNullException(nameof(nonce));
        }

        /// <summary>Writes the challenge packet (17 bytes) answering a hello and returns its length.</summary>
        public int WriteChallenge(DatagramAddress from, ulong clientNonce, long nowMs, byte[] buffer)
        {
            int match = -1;
            int free = -1;
            int oldest = 0;
            for (int i = 0; i < _entries.Length; i++)
            {
                ref Entry e = ref _entries[i];
                bool live = e.Used && e.Expiry > nowMs;
                if (live && e.ClientNonce == clientNonce && e.Address.Equals(from)) { match = i; break; }
                if (!live) { if (free < 0) free = i; }
                else if (e.Expiry < _entries[oldest].Expiry || !_entries[oldest].Used) oldest = i;
            }
            int slot = match >= 0 ? match : free >= 0 ? free : oldest;
            ref Entry t = ref _entries[slot];
            if (match < 0)
            {
                t.Used = true;
                t.Address = from;
                t.ClientNonce = clientNonce;
                t.ServerNonce = _nonce();
            }
            t.Expiry = nowMs + _ttlMs;
            buffer[0] = UdpWire.Challenge;
            UdpWire.WriteU64(buffer, 1, clientNonce);
            UdpWire.WriteU64(buffer, 9, t.ServerNonce);
            return UdpWire.NonceMessageBytes;
        }

        /// <summary>True (and the entry is spent) when the address echoes the nonce pair issued to it.</summary>
        public bool TryRedeem(DatagramAddress from, ulong clientNonce, ulong serverNonce, long nowMs)
        {
            for (int i = 0; i < _entries.Length; i++)
            {
                ref Entry e = ref _entries[i];
                if (!e.Used || e.Expiry <= nowMs || e.ClientNonce != clientNonce || e.ServerNonce != serverNonce || !e.Address.Equals(from)) continue;
                e.Used = false;
                return true;
            }
            return false;
        }
    }

    public enum UdpConnectionState : byte
    {
        /// <summary>Initiator: hello sent, waiting for the challenge.</summary>
        Hello,
        /// <summary>Initiator: nonce echoed, waiting for the accept (or the first data packet).</summary>
        Connect,
        Established,
        Closed
    }

    public enum UdpCloseReason : byte { None, Local, Remote, Timeout }

    /// <summary>
    /// Protocol state of ONE peer: handshake (initiator or responder side), reliable channel (sequence numbers, ack plus bitfield, RTT based resend,
    /// in-order exactly-once delivery), unreliable channel (never duplicated, stale dropped), keepalive and timeout. No sockets, no clock: the caller
    /// passes the time in milliseconds. Buffers are allocated once and reused, so steady state allocates nothing.
    /// Wire: every packet is one datagram of at most <see cref="UdpWire.MaxDatagramBytes"/>.
    /// </summary>
    public sealed class UdpConnection
    {
        private const int SendRing = 256;
        private const int Window = 32;
        private const int OutUnreliableRing = 32;
        private const int InUnreliableRing = 64;
        private const int DeliveryRing = 256;

        private readonly UdpConfig _cfg;
        private readonly bool _initiator;
        private readonly ulong _clientNonce;
        private ulong _serverNonce;
        private uint _token;
        private UdpConnectionState _state;
        private long _createdMs;
        private long _lastRecvMs;
        private long _lastSendMs;
        private long _lastHandshakeMs;
        private bool _handshakeSent;
        private bool _acceptPending;
        private bool _ackDirty;

        // reliable send: ring of SendRing slots, in flight = [_sendBase, _nextSeq)
        private readonly byte[][] _sData = new byte[SendRing][];
        private readonly int[] _sLen = new int[SendRing];
        private readonly long[] _sLastMs = new long[SendRing];
        private readonly byte[] _sCount = new byte[SendRing];
        private readonly bool[] _sAcked = new bool[SendRing];
        private ushort _sendBase;
        private ushort _nextSeq;
        private double _srtt = -1;
        private double _rttVar;

        // reliable receive: slot of seq is seq % Window, window starts at _expected (next message the app takes)
        private readonly byte[][] _rData = new byte[Window][];
        private readonly int[] _rLen = new int[Window];
        private readonly bool[] _rHas = new bool[Window];
        private ushort _expected;

        // in-order delivery queue: messages leave the reorder window as soon as they are next in line, so the window keeps moving while the app is busy
        private readonly byte[][] _dData = new byte[DeliveryRing][];
        private readonly int[] _dLen = new int[DeliveryRing];
        private int _dHead;
        private int _dCount;

        // unreliable
        private readonly byte[][] _oData = new byte[OutUnreliableRing][];
        private readonly int[] _oLen = new int[OutUnreliableRing];
        private int _oHead;
        private int _oCount;
        private ushort _oSeq;
        private readonly byte[][] _uData = new byte[InUnreliableRing][];
        private readonly int[] _uLen = new int[InUnreliableRing];
        private int _uHead;
        private int _uCount;
        private ushort _uLastSeq;
        private bool _uHasSeq;

        private UdpConnection(UdpConfig cfg, bool initiator, ulong clientNonce, ulong serverNonce, UdpConnectionState state, long nowMs)
        {
            cfg.Validate();
            _cfg = cfg;
            _initiator = initiator;
            _clientNonce = clientNonce;
            _serverNonce = serverNonce;
            _state = state;
            _createdMs = _lastRecvMs = _lastSendMs = nowMs;
            if (state == UdpConnectionState.Established) _token = UdpWire.Token(clientNonce, serverNonce);
            _acceptPending = !initiator;
        }

        /// <summary>The side that calls Connect: sends hello, echoes the challenge.</summary>
        public static UdpConnection CreateInitiator(UdpConfig cfg, ulong clientNonce, long nowMs) =>
            new UdpConnection(cfg, true, clientNonce, 0, UdpConnectionState.Hello, nowMs);

        /// <summary>The side that accepted a verified connect (see <see cref="UdpChallengeTable.TryRedeem"/>): established at once, answers with an accept.</summary>
        public static UdpConnection CreateResponder(UdpConfig cfg, ulong clientNonce, ulong serverNonce, long nowMs) =>
            new UdpConnection(cfg, false, clientNonce, serverNonce, UdpConnectionState.Established, nowMs);

        public UdpConnectionState State => _state;
        public UdpCloseReason CloseReason { get; private set; }
        public bool IsOpen => _state != UdpConnectionState.Closed;
        public bool IsEstablished => _state == UdpConnectionState.Established;

        /// <summary>Smoothed round-trip time in milliseconds, -1 before the first sample.</summary>
        public double SmoothedRttMs => _srtt;

        public int RetransmitCount { get; private set; }
        public int DuplicateCount { get; private set; }
        public int StaleCount { get; private set; }
        public int InFlightCount => (ushort)(_nextSeq - _sendBase);

        public void Close(UdpCloseReason reason = UdpCloseReason.Local)
        {
            if (_state == UdpConnectionState.Closed) return;
            _state = UdpConnectionState.Closed;
            CloseReason = reason;
        }

        /// <summary>Writes the disconnect packet (5 bytes). The sender repeats it; it carries the token, so a stranger cannot close the link. Empty before the handshake knows the token.</summary>
        public int WriteDisconnect(byte[] buffer)
        {
            if (_token == 0) return 0;
            buffer[0] = UdpWire.Disconnect;
            UdpWire.WriteU32(buffer, 1, _token);
            return UdpWire.DisconnectBytes;
        }

        /// <summary>True when a connect packet repeats the nonce pair this connection was created from (the accept was lost).</summary>
        public bool MatchesConnect(ulong clientNonce, ulong serverNonce) => !_initiator && clientNonce == _clientNonce && serverNonce == _serverNonce;

        // ---- sending ----

        /// <summary>Queues a reliable message. False when the send ring (256 messages) is full or the payload is empty or too large.</summary>
        public bool QueueReliable(byte[] data, int offset, int length)
        {
            if (_state == UdpConnectionState.Closed || length < 1 || length > UdpWire.MaxPayloadBytes) return false;
            if ((ushort)(_nextSeq - _sendBase) >= SendRing) return false;
            int slot = _nextSeq & (SendRing - 1);
            byte[] buf = _sData[slot] ?? (_sData[slot] = new byte[UdpWire.MaxPayloadBytes]);
            Buffer.BlockCopy(data, offset, buf, 0, length);
            _sLen[slot] = length;
            _sCount[slot] = 0;
            _sAcked[slot] = false;
            _nextSeq++;
            return true;
        }

        /// <summary>Queues an unreliable message; when 32 are waiting the oldest is dropped. Ignored until the connection is established.</summary>
        public void QueueUnreliable(byte[] data, int offset, int length)
        {
            if (_state != UdpConnectionState.Established || length < 1 || length > UdpWire.MaxPayloadBytes) return;
            if (_oCount == OutUnreliableRing) { _oHead = (_oHead + 1) % OutUnreliableRing; _oCount--; }
            int slot = (_oHead + _oCount) % OutUnreliableRing;
            byte[] buf = _oData[slot] ?? (_oData[slot] = new byte[UdpWire.MaxPayloadBytes]);
            Buffer.BlockCopy(data, offset, buf, 0, length);
            _oLen[slot] = length;
            _oCount++;
        }

        /// <summary>Writes the next datagram that is due (handshake, accept, new or resent reliable, unreliable, ack, keepalive). Call until it returns false.</summary>
        public bool TryWrite(long nowMs, byte[] buffer, out int length)
        {
            length = 0;
            if (_state == UdpConnectionState.Closed) return false;
            if (CheckTimeout(nowMs)) return false;

            switch (_state)
            {
                case UdpConnectionState.Hello:
                    if (_handshakeSent && nowMs - _lastHandshakeMs < _cfg.HandshakeRetryMs) return false;
                    _handshakeSent = true;
                    _lastHandshakeMs = _lastSendMs = nowMs;
                    Array.Clear(buffer, 0, UdpWire.HelloBytes);
                    buffer[0] = UdpWire.Hello;
                    UdpWire.WriteU64(buffer, 1, _clientNonce);
                    length = UdpWire.HelloBytes;
                    return true;
                case UdpConnectionState.Connect:
                    if (_handshakeSent && nowMs - _lastHandshakeMs < _cfg.HandshakeRetryMs) return false;
                    _handshakeSent = true;
                    _lastHandshakeMs = _lastSendMs = nowMs;
                    WriteNonces(buffer, UdpWire.Connect);
                    length = UdpWire.NonceMessageBytes;
                    return true;
            }

            if (_acceptPending)
            {
                _acceptPending = false;
                _lastSendMs = nowMs;
                WriteNonces(buffer, UdpWire.Accept);
                length = UdpWire.NonceMessageBytes;
                return true;
            }

            ushort end = (ushort)(_sendBase + Math.Min((int)(ushort)(_nextSeq - _sendBase), Window));
            for (ushort seq = _sendBase; seq != end; seq++)
            {
                int slot = seq & (SendRing - 1);
                if (_sAcked[slot]) continue;
                if (_sCount[slot] > 0 && nowMs - _sLastMs[slot] < Rto(_sCount[slot])) continue;
                if (_sCount[slot] > 0) RetransmitCount++;
                if (_sCount[slot] < byte.MaxValue) _sCount[slot]++;
                _sLastMs[slot] = nowMs;
                WriteHeader(buffer, UdpWire.ChannelReliable, seq, nowMs);
                Buffer.BlockCopy(_sData[slot], 0, buffer, UdpWire.DataHeaderBytes, _sLen[slot]);
                length = UdpWire.DataHeaderBytes + _sLen[slot];
                return true;
            }

            if (_oCount > 0)
            {
                int slot = _oHead;
                _oHead = (_oHead + 1) % OutUnreliableRing;
                _oCount--;
                WriteHeader(buffer, UdpWire.ChannelUnreliable, _oSeq++, nowMs);
                Buffer.BlockCopy(_oData[slot], 0, buffer, UdpWire.DataHeaderBytes, _oLen[slot]);
                length = UdpWire.DataHeaderBytes + _oLen[slot];
                return true;
            }

            if (_ackDirty || nowMs - _lastSendMs >= _cfg.KeepAliveMs)
            {
                WriteHeader(buffer, UdpWire.ChannelNone, 0, nowMs);
                length = UdpWire.DataHeaderBytes;
                return true;
            }
            return false;
        }

        private int Rto(int sendCount)
        {
            double rto = _srtt < 0 ? _cfg.InitialRtoMs : _srtt + Math.Max(10.0, 4 * _rttVar);
            if (rto < _cfg.MinRtoMs) rto = _cfg.MinRtoMs;
            int shift = Math.Min(sendCount - 1, 6);
            rto *= 1 << shift;
            return rto > _cfg.MaxRtoMs ? _cfg.MaxRtoMs : (int)rto;
        }

        private void WriteNonces(byte[] buffer, byte type)
        {
            buffer[0] = type;
            UdpWire.WriteU64(buffer, 1, _clientNonce);
            UdpWire.WriteU64(buffer, 9, _serverNonce);
        }

        private void WriteHeader(byte[] buffer, byte channel, ushort seq, long nowMs)
        {
            uint bits = 0;
            for (int i = 0; i < Window; i++)
                if (_rHas[(ushort)(_expected + i) & (Window - 1)]) bits |= 1u << i;
            buffer[0] = UdpWire.Data;
            UdpWire.WriteU32(buffer, 1, _token);
            UdpWire.WriteU16(buffer, 5, (ushort)(_expected - 1));
            UdpWire.WriteU32(buffer, 7, bits);
            buffer[11] = channel;
            UdpWire.WriteU16(buffer, 12, seq);
            _ackDirty = false;
            _lastSendMs = nowMs;
        }

        private bool CheckTimeout(long nowMs)
        {
            long since = _state == UdpConnectionState.Established ? _lastRecvMs : _createdMs;
            if (_state != UdpConnectionState.Established && _lastRecvMs > _createdMs) since = _lastRecvMs;
            if (nowMs - since < _cfg.TimeoutMs) return false;
            Close(UdpCloseReason.Timeout);
            return true;
        }

        // ---- receiving ----

        /// <summary>Feeds one datagram that arrived from this peer's address.</summary>
        public void Receive(long nowMs, byte[] buffer, int length)
        {
            if (_state == UdpConnectionState.Closed || length < 1) return;
            switch (buffer[0])
            {
                case UdpWire.Challenge:
                    if (_state != UdpConnectionState.Hello || length != UdpWire.NonceMessageBytes || UdpWire.ReadU64(buffer, 1) != _clientNonce) return;
                    _serverNonce = UdpWire.ReadU64(buffer, 9);
                    _token = UdpWire.Token(_clientNonce, _serverNonce);
                    _state = UdpConnectionState.Connect;
                    _handshakeSent = false;
                    _lastRecvMs = nowMs;
                    return;
                case UdpWire.Accept:
                    if (_state != UdpConnectionState.Connect || length != UdpWire.NonceMessageBytes) return;
                    if (UdpWire.ReadU64(buffer, 1) != _clientNonce || UdpWire.ReadU64(buffer, 9) != _serverNonce) return;
                    _state = UdpConnectionState.Established;
                    _lastRecvMs = nowMs;
                    return;
                case UdpWire.Connect:
                    if (_state != UdpConnectionState.Established || length != UdpWire.NonceMessageBytes) return;
                    if (!MatchesConnect(UdpWire.ReadU64(buffer, 1), UdpWire.ReadU64(buffer, 9))) return;
                    _acceptPending = true;
                    _lastRecvMs = nowMs;
                    return;
                case UdpWire.Disconnect:
                    if (length != UdpWire.DisconnectBytes || _token == 0 || UdpWire.ReadU32(buffer, 1) != _token) return;
                    Close(UdpCloseReason.Remote);
                    return;
                case UdpWire.Data:
                    if (length < UdpWire.DataHeaderBytes || _token == 0 || UdpWire.ReadU32(buffer, 1) != _token) return;
                    if (_state == UdpConnectionState.Connect) _state = UdpConnectionState.Established;
                    if (_state != UdpConnectionState.Established) return;
                    _lastRecvMs = nowMs;
                    ProcessAck(nowMs, UdpWire.ReadU16(buffer, 5), UdpWire.ReadU32(buffer, 7));
                    ProcessPayload(buffer, length);
                    return;
            }
        }

        private void ProcessAck(long nowMs, ushort ack, uint bits)
        {
            ushort inFlight = (ushort)(_nextSeq - _sendBase);
            if (inFlight == 0) return;
            ushort upTo = (ushort)(ack - _sendBase);
            if (upTo < inFlight)
                for (ushort seq = _sendBase, last = (ushort)(ack + 1); seq != last; seq++) MarkAcked(nowMs, seq);
            for (int i = 0; i < Window; i++)
            {
                if ((bits & 1u << i) == 0) continue;
                ushort seq = (ushort)(ack + 1 + i);
                if ((ushort)(seq - _sendBase) < inFlight) MarkAcked(nowMs, seq);
            }
            while (_sendBase != _nextSeq && _sAcked[_sendBase & (SendRing - 1)]) _sendBase++;
        }

        private void MarkAcked(long nowMs, ushort seq)
        {
            int slot = seq & (SendRing - 1);
            if (_sAcked[slot]) return;
            _sAcked[slot] = true;
            if (_sCount[slot] != 1) return;   // resent packets give no clean sample (Karn)
            double sample = Math.Max(1L, nowMs - _sLastMs[slot]);
            if (_srtt < 0) { _srtt = sample; _rttVar = sample / 2; }
            else
            {
                _rttVar = 0.75 * _rttVar + 0.25 * Math.Abs(_srtt - sample);
                _srtt = 0.875 * _srtt + 0.125 * sample;
            }
        }

        private void ProcessPayload(byte[] buffer, int length)
        {
            byte channel = buffer[11];
            ushort seq = UdpWire.ReadU16(buffer, 12);
            int payload = length - UdpWire.DataHeaderBytes;
            if (channel == UdpWire.ChannelReliable)
            {
                if (payload < 1) return;
                ushort offset = (ushort)(seq - _expected);
                if (offset >= Window)
                {
                    if (offset >= 0x8000) { DuplicateCount++; _ackDirty = true; }   // already delivered: acknowledge again, the ack was lost
                    return;                                                          // too far ahead: the sender stays inside the window, so this is faulty
                }
                int slot = seq & (Window - 1);
                if (_rHas[slot]) { DuplicateCount++; _ackDirty = true; return; }
                byte[] buf = _rData[slot] ?? (_rData[slot] = new byte[UdpWire.MaxPayloadBytes]);
                Buffer.BlockCopy(buffer, UdpWire.DataHeaderBytes, buf, 0, payload);
                _rLen[slot] = payload;
                _rHas[slot] = true;
                _ackDirty = true;
                MoveInOrder();
            }
            else if (channel == UdpWire.ChannelUnreliable)
            {
                if (payload < 1) return;
                if (_uHasSeq)
                {
                    ushort d = (ushort)(seq - _uLastSeq);
                    if (d == 0 || d >= 0x8000) { StaleCount++; return; }   // duplicate or older than the newest seen
                }
                _uHasSeq = true;
                _uLastSeq = seq;
                if (_uCount == InUnreliableRing) { _uHead = (_uHead + 1) % InUnreliableRing; _uCount--; }
                int slot = (_uHead + _uCount) % InUnreliableRing;
                byte[] buf = _uData[slot] ?? (_uData[slot] = new byte[UdpWire.MaxPayloadBytes]);
                Buffer.BlockCopy(buffer, UdpWire.DataHeaderBytes, buf, 0, payload);
                _uLen[slot] = payload;
                _uCount++;
            }
        }

        /// <summary>Moves messages that are next in line from the reorder window into the delivery queue (swapping buffers, no copy). Stops when the queue is full: the sender then waits for the acks.</summary>
        private void MoveInOrder()
        {
            while (_dCount < DeliveryRing)
            {
                int rs = _expected & (Window - 1);
                if (!_rHas[rs]) return;
                int ds = (_dHead + _dCount) % DeliveryRing;
                byte[] tmp = _dData[ds];
                _dData[ds] = _rData[rs];
                _rData[rs] = tmp;
                _dLen[ds] = _rLen[rs];
                _rHas[rs] = false;
                _dCount++;
                _expected++;
                _ackDirty = true;
            }
        }

        /// <summary>
        /// Takes the next delivered message (reliable first, in order). Returns its length, -1 when nothing is ready, -2 when it did not fit
        /// <paramref name="destination"/> (the message is dropped).
        /// </summary>
        public int TakeNext(byte[] destination, out TransportChannel channel)
        {
            if (_dCount > 0)
            {
                channel = TransportChannel.Reliable;
                int ds = _dHead;
                int len = _dLen[ds];
                _dHead = (_dHead + 1) % DeliveryRing;
                _dCount--;
                bool fits = len <= destination.Length;
                if (fits) Buffer.BlockCopy(_dData[ds], 0, destination, 0, len);   // before MoveInOrder, which may reuse this slot
                MoveInOrder();
                return fits ? len : -2;
            }
            if (_uCount > 0)
            {
                channel = TransportChannel.Unreliable;
                int slot = _uHead;
                int len = _uLen[slot];
                _uHead = (_uHead + 1) % InUnreliableRing;
                _uCount--;
                if (len > destination.Length) return -2;
                Buffer.BlockCopy(_uData[slot], 0, destination, 0, len);
                return len;
            }
            channel = TransportChannel.Reliable;
            return -1;
        }
    }
}
