using System;
using Curitor.Core.Abstractions;

namespace Curitor.Multiplayer
{
    /// <summary>The game as the <see cref="ClientHost"/> sees it: a view that turns records and events into what the player sees. It knows no network.</summary>
    [ExtensionPoint]
    public interface IClientGameView
    {
        /// <summary>The server accepted the hello (also after a ticket reconnect). <paramref name="gameData"/> is what <see cref="IServerGame.WriteWelcome"/> wrote; valid during the call only.</summary>
        void OnWelcome(PlayerId self, bool resumed, ReadOnlySpan<byte> gameData);

        /// <summary>The newest decoded snapshot of this viewer. The buffer belongs to the host and is valid during the call only; older, reordered snapshots are not handed over.</summary>
        void OnSnapshot(SnapshotBuffer snapshot, long serverTick);

        /// <summary>A batch of reliable game events in the game's own framing. Each batch arrives once and in order; the span is valid during the call only.</summary>
        void OnEvents(ReadOnlySpan<byte> events);
    }

    /// <summary>Hook for client-side prediction (owner-predicted movement with server reconciliation). The host only reports; the game decides what to predict.</summary>
    [ExtensionPoint]
    public interface IClientPrediction
    {
        void OnIntentSent(IntentTypeId type, uint sequence, ReadOnlySpan<byte> payload);

        /// <summary>The same snapshot as <see cref="IClientGameView.OnSnapshot"/>, for reconciliation.</summary>
        void OnSnapshotApplied(SnapshotBuffer snapshot, long serverTick);
    }

    public enum ClientHostState : byte { Idle, Waiting, Accepted, Rejected }

    /// <summary>
    /// Client side of the <see cref="ServerHost"/>: sends the hello (product, protocol, catalog; with the stored ticket after a drop), intents with an envelope
    /// and sequence, decodes snapshots against its own ring and acknowledges them, and hands snapshots and reliable event batches to an
    /// <see cref="IClientGameView"/>. Time comes from the caller. Steady state allocates nothing.
    /// </summary>
    public sealed class ClientHost
    {
        private ITransport _transport;
        private ConnectionId _server;
        private readonly HandshakeRequest _request;
        private readonly IClientGameView _view;
        private readonly IClientPrediction _prediction;
        private readonly PacketWriter _writer = new PacketWriter();
        private readonly PacketReader _reader = new PacketReader();
        private readonly PacketReader _peek = new PacketReader();
        private byte[] _rx;
        private byte[] _tx;
        private SnapshotDecoder _decoder;
        private SnapshotBuffer[] _ring;
        private byte[] _ticket = new byte[0];
        private uint _sequence;
        private uint _latestTick;
        private bool _hasLatest;
        private bool _eventsStarted;
        private uint _expectedEvent;

        public ClientHost(ITransport transport, ConnectionId server, HandshakeRequest request, IClientGameView view, IClientPrediction prediction = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _server = server;
            _request = request;
            _view = view ?? throw new ArgumentNullException(nameof(view));
            _prediction = prediction;
            _rx = new byte[transport.MaxPacketBytes];
            _tx = new byte[Math.Max(64, Math.Min(transport.MaxPacketBytes, 1200))];
        }

        public ClientHostState State { get; private set; }
        public byte RejectCode { get; private set; }
        public int TickRate { get; private set; }
        public int SnapshotFieldCount { get; private set; }
        public int MaxSnapshotEntities { get; private set; }
        public PlayerId Player { get; private set; }

        /// <summary>Newest server tick seen in a snapshot.</summary>
        public long LastServerTick => _latestTick;

        public long SnapshotsDecoded { get; private set; }
        public long SnapshotBytes { get; private set; }
        public int DecodeFailures { get; private set; }
        public long EventBatches { get; private set; }
        public long EventBytes { get; private set; }

        /// <summary>Batches that were already delivered (dropped).</summary>
        public int DuplicateEventBatches { get; private set; }

        /// <summary>Batches skipped by a jump in the batch number (the reliable channel should never cause one).</summary>
        public int EventGaps { get; private set; }

        /// <summary>Records of the newest decoded snapshot.</summary>
        public int ViewCount => _ring == null || !_hasLatest ? 0 : _ring[_latestTick % ServerWire.Ring].Count;

        /// <summary>The reconnect ticket the server issued (empty when it issues none). Keep it to resume after a drop.</summary>
        public ReadOnlySpan<byte> Ticket => _ticket;

        public bool HasTicket => _ticket.Length > 0;

        /// <summary>Restores a ticket saved by an earlier run so the next hello asks to resume.</summary>
        public void SetTicket(ReadOnlySpan<byte> ticket) { _ticket = ticket.ToArray(); }

        /// <summary>Drops the ticket, for example after <see cref="ServerWire.RejectTicket"/>: the next hello joins as a new player.</summary>
        public void ClearTicket() { _ticket = new byte[0]; }

        /// <summary>Back to idle for a reconnect on a fresh transport connection. Keeps the ticket; clears the baselines. Call <see cref="SendHello"/> next.</summary>
        public void BeginReconnect()
        {
            State = ClientHostState.Idle;
            RejectCode = 0;
            _hasLatest = false;
            _latestTick = 0;
            if (_ring != null) for (int i = 0; i < ServerWire.Ring; i++) { _ring[i].Clear(); _ring[i].Tick = 0; }
        }

        /// <summary>
        /// Moves this host (view, prediction, ticket, ring) onto a new transport connection, for a reconnect after the old link broke. Call <see cref="BeginReconnect"/> and <see cref="SendHello"/> next.
        /// The old transport is not touched; the caller closes it.
        /// </summary>
        public void Rebind(ITransport transport, ConnectionId server)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _server = server;
            if (_rx.Length < transport.MaxPacketBytes) _rx = new byte[transport.MaxPacketBytes];
            int tx = Math.Max(64, Math.Min(transport.MaxPacketBytes, 1200));
            if (_tx.Length < tx) _tx = new byte[tx];
        }

        public Result SendHello()
        {
            _writer.Reset(_tx, 0, _tx.Length);
            _writer.WriteByte(ServerWire.KindHello);
            HandshakeCodec.WriteRequest(_writer, _request);
            if (_ticket.Length > 0) _writer.WriteBytes(_ticket);
            if (_writer.Overflow) return Result.Failure("mp.client.hello_size", "The hello with the reconnect ticket does not fit in one packet.");
            Result sent = _transport.Send(_server, TransportChannel.Reliable, new ArraySegment<byte>(_tx, 0, _writer.Length));
            if (sent.IsSuccess && State == ClientHostState.Idle) State = ClientHostState.Waiting;
            return sent;
        }

        /// <summary>Sends an intent on the reliable channel with the next sequence number. The sender is never part of the packet.</summary>
        public Result SendIntent(IntentTypeId type, ushort schemaVersion, ReadOnlySpan<byte> payload) => SendIntent(type, schemaVersion, payload, TransportChannel.Reliable);

        /// <summary>
        /// Sends an intent on the chosen channel. <see cref="TransportChannel.Unreliable"/> suits continuous input that repeats the newest ticks anyway
        /// (<see cref="RedundantInputCodec"/>): a lost packet costs nothing and nothing waits behind it. The server accepts both channels; sequence numbers are checked in a window, so reordering is tolerated.
        /// </summary>
        public Result SendIntent(IntentTypeId type, ushort schemaVersion, ReadOnlySpan<byte> payload, TransportChannel channel)
        {
            if (State != ClientHostState.Accepted) return Result.Failure("mp.client.not_accepted", "The server has not accepted the handshake yet. Call SendHello and Poll until State is Accepted.");
            _sequence++;
            _writer.Reset(_tx, 0, _tx.Length);
            _writer.WriteByte(ServerWire.KindIntent);
            EnvelopeCodec.Write(_writer, new EnvelopeHeader(type, schemaVersion, _sequence, _latestTick, payload.Length), payload);
            if (_writer.Overflow) { _sequence--; return Result.Failure("mp.client.intent_size", "The intent does not fit in one packet. Intent payloads must stay below the transport packet size."); }
            Result sent = _transport.Send(_server, channel, new ArraySegment<byte>(_tx, 0, _writer.Length));
            if (sent.IsSuccess) _prediction?.OnIntentSent(type, _sequence, payload);
            return sent;
        }

        /// <summary>Takes every waiting packet: hello reply, snapshots (acknowledged at once), event batches.</summary>
        public void Poll()
        {
            while (_transport.TryReceive(_rx, out TransportMessage message))
            {
                if (message.Length < 1 || message.From != _server) continue;
                switch (_rx[0])
                {
                    case ServerWire.KindHelloReply: OnHelloReply(message); break;
                    case ServerWire.KindSnapshot: OnSnapshot(message); break;
                    case ServerWire.KindEvent: OnEvent(message); break;
                }
            }
        }

        private void OnHelloReply(in TransportMessage message)
        {
            _reader.Reset(_rx, 1, message.Length - 1);
            byte accepted = _reader.ReadByte();
            byte reject = _reader.ReadByte();
            if (_reader.Failed) return;
            if (accepted == 0) { State = ClientHostState.Rejected; RejectCode = reject; return; }
            int tickRate = _reader.ReadUInt16();
            int fields = _reader.ReadByte();
            uint entities = _reader.ReadUInt32();
            int slot = _reader.ReadByte();
            bool resumed = _reader.ReadByte() != 0;
            int ticketLength = _reader.ReadByte();
            if (_reader.Failed || ticketLength > _reader.Remaining) return;
            ReadOnlySpan<byte> ticket = _reader.ReadSpan(ticketLength);
            if (_reader.Failed) return;
            if (fields < 1 || fields > ServerWire.MaxSnapshotFields || entities < 1 || entities > ServerWire.MaxEntitiesLimit || !PlayerId.TryFromSlot(slot, out PlayerId self))
            {
                State = ClientHostState.Rejected;
                RejectCode = 0xFF;
                return;
            }
            if (State == ClientHostState.Accepted) return;   // a repeated reply
            if (!resumed) _eventsStarted = false;           // a fresh join restarts the server's batch numbers

            ReadOnlySpan<byte> welcome = _reader.ReadSpan(_reader.Remaining);
            TickRate = tickRate;
            Player = self;
            if (ticketLength > 0) _ticket = ticket.ToArray();
            if (_ring == null || SnapshotFieldCount != fields || MaxSnapshotEntities != (int)entities)
            {
                SnapshotFieldCount = fields;
                MaxSnapshotEntities = (int)entities;
                _decoder = new SnapshotDecoder(MaxSnapshotEntities, SnapshotFieldCount);
                _ring = new SnapshotBuffer[ServerWire.Ring];
                for (int i = 0; i < ServerWire.Ring; i++) _ring[i] = new SnapshotBuffer(MaxSnapshotEntities, SnapshotFieldCount);
            }
            State = ClientHostState.Accepted;
            _view.OnWelcome(self, resumed, welcome);
        }

        private void OnSnapshot(in TransportMessage message)
        {
            if (State != ClientHostState.Accepted) return;
            SnapshotBytes += message.Length;
            // peek at magic, kind, field count, tick, baseline tick to find the matching ring entries
            _peek.Reset(_rx, 1, message.Length - 1);
            _peek.ReadByte();
            byte kind = _peek.ReadByte();
            _peek.ReadByte();
            ulong tick = _peek.ReadVarUInt();
            SnapshotBuffer baseline = null;
            if (kind == SnapshotWire.KindDelta)
            {
                ulong baseTick = _peek.ReadVarUInt();
                if (!_peek.Failed) baseline = _ring[baseTick % ServerWire.Ring];
                if (baseline != null && baseline.Tick != baseTick) baseline = null;
            }
            if (_peek.Failed || tick > uint.MaxValue || (kind == SnapshotWire.KindDelta && baseline == null))
            {
                DecodeFailures++;
                SendAck(0, true);
                return;
            }

            SnapshotBuffer output = _ring[tick % ServerWire.Ring];
            _reader.Reset(_rx, 1, message.Length - 1);
            Result decoded = _decoder.Decode(_reader, baseline, output);
            if (decoded.IsFailure) { DecodeFailures++; SendAck(0, true); return; }
            SnapshotsDecoded++;
            SendAck((uint)tick, false);
            if (!_hasLatest || tick >= _latestTick)
            {
                _hasLatest = true;
                _latestTick = (uint)tick;
                _view.OnSnapshot(output, (long)tick);
                _prediction?.OnSnapshotApplied(output, (long)tick);
            }
        }

        private void OnEvent(in TransportMessage message)
        {
            if (State != ClientHostState.Accepted) return;
            _reader.Reset(_rx, 1, message.Length - 1);
            uint seq = _reader.ReadUInt32();
            if (_reader.Failed) return;
            if (_eventsStarted)
            {
                if (seq < _expectedEvent) { DuplicateEventBatches++; return; }
                if (seq > _expectedEvent) EventGaps++;
            }
            _eventsStarted = true;
            _expectedEvent = seq + 1;
            EventBatches++;
            EventBytes += message.Length;
            _view.OnEvents(_reader.ReadSpan(_reader.Remaining));
        }

        private void SendAck(uint tick, bool needFull)
        {
            _writer.Reset(_tx, 0, _tx.Length);
            _writer.WriteByte(ServerWire.KindAck);
            _writer.WriteUInt32(tick);
            _writer.WriteByte(needFull ? (byte)1 : (byte)0);
            _transport.Send(_server, TransportChannel.Unreliable, new ArraySegment<byte>(_tx, 0, _writer.Length));
        }
    }
}
