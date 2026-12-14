using System;
using System.Collections.Generic;
using Curitor.Core.Abstractions;
using Curitor.Data;

namespace Curitor.Multiplayer
{
    /// <summary>
    /// Game-neutral server loop. It owns the transport side of a match: the version and catalog handshake, the player slots (with reconnect), the
    /// <see cref="IntentGate"/> (type, size, rate limit, sequence) in front of <see cref="IServerGame.ApplyIntent"/>, the fixed tick, snapshots
    /// per viewer against each client's last acknowledged state, and a reliable event channel. The game behind <see cref="IServerGame"/> knows no network.
    /// Drive it from a loop: <see cref="Receive"/> as often as possible and <see cref="Step"/> once per tick, or call <see cref="Update"/> with the elapsed time.
    /// After construction and the first join of a slot nothing here allocates in steady state (test <c>ServerHostTests</c>).
    /// </summary>
    public sealed class ServerHost
    {
        private enum Phase : byte { Free, Active, Away }

        private sealed class TickClock : IClock
        {
            public long Tick { get; set; }
            public double TickSeconds { get; set; }
        }

        private sealed class ClientState
        {
            public ConnectionId Connection;
            public Phase Phase;
            public bool HasAck;
            public uint Acked;
            public SnapshotBuffer[] Ring;
            public long LastHeardTick;
            public long AwayDeadline;
            public uint EventSeq;
            public bool EventsDirty;
            public bool Resumed;
        }

        private const int MaxCatchUpSteps = 4;

        private readonly ITransport _transport;
        private readonly IServerGame _game;
        private readonly ServerHostConfig _config;
        private readonly ITicketSigner _signer;
        private readonly TickClock _clock = new TickClock();
        private readonly HandshakeValidator _validator;
        private readonly IntentGate _gate;
        private readonly SequenceTracker _sequences;
        private readonly RateLimiter _limiter;
        private readonly PlayerMap _players;
        private readonly ClientState[] _clients = new ClientState[PlayerId.MaxPlayers];
        private readonly SnapshotEncoder _encoder;
        private readonly SnapshotBuffer _current;
        private readonly PacketWriter _writer = new PacketWriter();
        private readonly PacketReader _reader = new PacketReader();
        private readonly byte[] _rx;
        private readonly byte[] _tx;
        private readonly List<ContentPackInfo> _contentPacks = new List<ContentPackInfo>();
        private double _accumulator;

        public ServerHost(ITransport transport, IServerGame game, ServerHostConfig config, ITicketSigner ticketSigner = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _game = game ?? throw new ArgumentNullException(nameof(game));
            _config = config;
            _signer = ticketSigner;
            if (config.ReconnectWindowTicks > 0 && ticketSigner == null) throw new ArgumentException("A reconnect window needs an ITicketSigner (the domain ships no cryptography). Pass a signer or set ReconnectWindowTicks to 0.", nameof(ticketSigner));
            if (game.SnapshotFieldCount < 1 || game.SnapshotFieldCount > ServerWire.MaxSnapshotFields) throw new ArgumentException("SnapshotFieldCount must be 1 to " + ServerWire.MaxSnapshotFields + ".", nameof(game));
            if (game.MaxSnapshotEntities < 1 || game.MaxSnapshotEntities > ServerWire.MaxEntitiesLimit) throw new ArgumentException("MaxSnapshotEntities must be 1 to " + ServerWire.MaxEntitiesLimit + ".", nameof(game));

            _clock.TickSeconds = 1.0 / config.TickRate;
            _validator = new HandshakeValidator(game.ProductId, config.ProtocolVersion, config.MinProtocolVersion, game.CatalogHash);
            var registry = new IntentTypeRegistry();
            _sequences = new SequenceTracker(SequenceConfig.Default);
            _limiter = new RateLimiter(_clock);
            if (game.IntentTypes != null)
            {
                for (int i = 0; i < game.IntentTypes.Count; i++)
                {
                    IntentTypeSpec spec = game.IntentTypes[i];
                    Result registered = registry.Register(spec.Info);
                    if (registered.IsFailure) throw new InvalidOperationException(registered.Error.ToString());
                    Result limited = _limiter.Configure(spec.Info.Id, spec.Limit);
                    if (limited.IsFailure) throw new InvalidOperationException(limited.Error.ToString());
                }
            }
            _gate = new IntentGate(registry, _sequences, _limiter);
            _players = new PlayerMap(config.MaxClients);
            _encoder = new SnapshotEncoder(game.MaxSnapshotEntities, game.SnapshotFieldCount);
            _current = new SnapshotBuffer(game.MaxSnapshotEntities, game.SnapshotFieldCount);
            int packet = Math.Max(64, Math.Min(transport.MaxPacketBytes, 1200));
            _rx = new byte[Math.Max(packet, transport.MaxPacketBytes)];
            _tx = new byte[packet];
        }

        public IServerGame Game => _game;
        public long CurrentTick => _clock.Tick;

        /// <summary>Players with a live connection.</summary>
        public int ClientCount { get; private set; }

        /// <summary>Players whose connection dropped and whose slot is held for a ticket reconnect.</summary>
        public int AwayCount { get; private set; }

        /// <summary>When false (default) the game is not stepped while no player holds a slot; the tick still counts.</summary>
        public bool StepWhenEmpty { get; set; }

        public int HandshakesAccepted { get; private set; }
        public int HandshakesRejected { get; private set; }
        public int Resumes { get; private set; }
        public int IntentsApplied { get; private set; }
        public int IntentsRejected { get; private set; }
        public int IntentsFromStrangers { get; private set; }
        public int Kicks { get; private set; }
        public long SnapshotsSent { get; private set; }
        public long SnapshotBytes { get; private set; }
        public int SnapshotSendFailures { get; private set; }
        public long EventPacketsSent { get; private set; }
        public long EventBytes { get; private set; }
        public int EventFailures { get; private set; }

        /// <summary>Code of the most recent rejected intent, e.g. <c>mp.rate.limited</c>; empty when none.</summary>
        public string LastRejection { get; private set; } = string.Empty;

        public ulong StateHash => _game.StateHash();

        public bool TryGetPlayer(ConnectionId connection, out PlayerId player)
        {
            if (TryFindClient(connection, out player, out _)) return true;
            player = PlayerId.None;
            return false;
        }

        /// <summary>Disconnects the player and frees the slot at once (no reconnect). False when the player holds no slot.</summary>
        public bool Kick(PlayerId player)
        {
            if (player.IsNone || player.Slot >= _clients.Length) return false;
            ClientState c = _clients[player.Slot];
            if (c == null || c.Phase == Phase.Free) return false;
            if (c.Phase == Phase.Active) _transport.Disconnect(c.Connection);
            Kicks++;
            FreeSlot(player.Slot, c);
            return true;
        }

        /// <summary>Receives, then runs as many whole ticks as <paramref name="deltaSeconds"/> adds up to (at most four catch-up ticks per call). Returns the ticks run.</summary>
        public int Update(double deltaSeconds)
        {
            Receive();
            _accumulator += deltaSeconds;
            double step = _clock.TickSeconds;
            int steps = 0;
            while (_accumulator >= step && steps < MaxCatchUpSteps)
            {
                Step();
                _accumulator -= step;
                steps++;
            }
            if (steps == MaxCatchUpSteps) _accumulator = 0;   // too far behind: skip ahead instead of spiralling
            return steps;
        }

        /// <summary>Takes every waiting packet from the transport, then sends the events that applied intents produced.</summary>
        public void Receive()
        {
            while (_transport.TryReceive(_rx, out TransportMessage message))
            {
                if (message.Length < 1) continue;
                switch (_rx[0])
                {
                    case ServerWire.KindHello: OnHello(message); break;
                    case ServerWire.KindIntent: OnIntent(message); break;
                    case ServerWire.KindAck: OnAck(message); break;
                    case ServerAvailabilityProbe.RequestKind: OnAvailabilityProbe(message); break;
                }
            }
            for (int slot = 0; slot < _clients.Length; slot++)
            {
                ClientState c = _clients[slot];
                if (c == null || !c.EventsDirty) continue;
                c.EventsDirty = false;
                if (c.Phase == Phase.Active) FlushEvents(PlayerId.FromSlot(slot), c);
            }
        }

        /// <summary>One simulation tick: drop vanished clients, step the game, send each client its snapshot (every N ticks) and its events.</summary>
        public void Step()
        {
            _clock.Tick++;
            long tick = _clock.Tick;
            DropAndExpire(tick);
            if (_players.Count == 0 && !StepWhenEmpty) return;

            _game.Step(tick);

            bool snapshotTick = tick % _config.SnapshotEveryTicks == 0;
            for (int slot = 0; slot < _clients.Length; slot++)
            {
                ClientState c = _clients[slot];
                if (c == null || c.Phase != Phase.Active) continue;
                PlayerId player = PlayerId.FromSlot(slot);
                if (snapshotTick) SendSnapshot(player, c);
                FlushEvents(player, c);
            }
        }

        private void DropAndExpire(long tick)
        {
            for (int slot = 0; slot < _clients.Length; slot++)
            {
                ClientState c = _clients[slot];
                if (c == null) continue;
                if (c.Phase == Phase.Active)
                {
                    bool connected = _transport.IsConnected(c.Connection);
                    bool idle = connected && _config.IdleTimeoutTicks > 0 && tick - c.LastHeardTick > _config.IdleTimeoutTicks;
                    if (connected && !idle) continue;
                    if (idle) _transport.Disconnect(c.Connection);
                    if (_config.ReconnectWindowTicks > 0 && _signer != null)
                    {
                        c.Phase = Phase.Away;
                        c.AwayDeadline = tick + _config.ReconnectWindowTicks;
                        c.HasAck = false;
                        ClientCount--;
                        AwayCount++;
                        _game.OnPlayerAway(PlayerId.FromSlot(slot));
                    }
                    else FreeSlot(slot, c);
                }
                else if (c.Phase == Phase.Away && tick > c.AwayDeadline) FreeSlot(slot, c);
            }
        }

        private void FreeSlot(int slot, ClientState c)
        {
            PlayerId player = PlayerId.FromSlot(slot);
            if (c.Phase == Phase.Active) ClientCount--;
            else if (c.Phase == Phase.Away) AwayCount--;
            c.Phase = Phase.Free;
            c.HasAck = false;
            c.EventsDirty = false;
            _players.TryGetSender(player, out SenderId sender);
            if (!sender.IsNone) _players.Release(sender);
            _sequences.Reset(player);
            _limiter.ResetPlayer(player);
            _game.OnPlayerLeft(player);
        }

        private bool TryFindClient(ConnectionId from, out PlayerId player, out ClientState state)
        {
            if (_players.TryGetPlayer(new SenderId((int)from.Value), out player))
            {
                state = _clients[player.Slot];
                return state != null && state.Phase == Phase.Active;
            }
            state = null;
            return false;
        }

        private void OnHello(in TransportMessage message)
        {
            _reader.Reset(_rx, 1, message.Length - 1);
            Result read = HandshakeCodec.TryReadRequest(_reader, out HandshakeRequest request);
            if (read.IsFailure) { HandshakesRejected++; return; }
            bool hasTicket = _reader.Remaining > 0;

            if (TryFindClient(message.From, out PlayerId existing, out ClientState known))
            {
                known.LastHeardTick = _clock.Tick;
                SendHelloReply(message.From, existing, known);   // a repeated hello is answered again
                return;
            }

            HandshakeReject reject = _validator.Evaluate(request);
            if (reject != HandshakeReject.None) { Refuse(message.From, (byte)reject); return; }

            var sender = new SenderId((int)message.From.Value);
            if (hasTicket)
            {
                if (_signer == null) { Refuse(message.From, ServerWire.RejectTicket); return; }
                Result<ReconnectTicket> ticket = TicketCodec.TryRead(_reader, _signer, _clock.Tick);
                if (ticket.IsFailure || _reader.Remaining != 0 || ticket.Value.SessionId != _config.SessionId) { Refuse(message.From, ServerWire.RejectTicket); return; }
                PlayerId owner = ticket.Value.Player;
                ClientState away = owner.Slot < _clients.Length ? _clients[owner.Slot] : null;
                if (away == null || away.Phase != Phase.Away) { Refuse(message.From, ServerWire.RejectTicket); return; }
                Resume(owner, away, message.From, sender);
                return;
            }

            // a plain hello from a connection whose slot is only held for a reconnect: that player starts over
            if (_players.TryGetPlayer(sender, out PlayerId stale) && _clients[stale.Slot] != null && _clients[stale.Slot].Phase == Phase.Away) FreeSlot(stale.Slot, _clients[stale.Slot]);

            Result<PlayerId> assigned = _players.Assign(sender);
            if (assigned.IsFailure) { Refuse(message.From, AwayCount > 0 ? ServerWire.RejectReconnecting : ServerWire.RejectFull); return; }

            PlayerId player = assigned.Value;
            ClientState c = EnsureClient(player.Slot);
            c.Connection = message.From;
            c.Phase = Phase.Active;
            c.Resumed = false;
            c.EventSeq = 0;
            ResetBaselines(c);
            c.LastHeardTick = _clock.Tick;
            ClientCount++;
            _sequences.Reset(player);
            _limiter.ResetPlayer(player);
            HandshakesAccepted++;
            _game.OnPlayerJoined(player, false);
            SendHelloReply(message.From, player, c);
        }

        private void Resume(PlayerId player, ClientState c, ConnectionId connection, SenderId sender)
        {
            _players.TryGetSender(player, out SenderId old);
            bool sameSender = !old.IsNone && old.Value == sender.Value;
            if (!sameSender)
            {
                // the new connection must not already hold another slot
                if (_players.TryGetPlayer(sender, out PlayerId other) && _clients[other.Slot] != null && _clients[other.Slot].Phase == Phase.Away) FreeSlot(other.Slot, _clients[other.Slot]);
                if (!old.IsNone) _players.Release(old);
                Result bound = _players.AssignTo(sender, player);
                if (bound.IsFailure)
                {
                    // could not bind (the connection holds another live slot): the slot stays away until its window ends
                    if (!old.IsNone) _players.AssignTo(old, player);
                    Refuse(connection, ServerWire.RejectTicket);
                    return;
                }
            }
            AwayCount--;
            ClientCount++;
            c.Connection = connection;
            c.Phase = Phase.Active;
            c.Resumed = true;
            ResetBaselines(c);
            c.LastHeardTick = _clock.Tick;
            _sequences.Reset(player);
            Resumes++;
            HandshakesAccepted++;
            _game.OnPlayerJoined(player, true);
            SendHelloReply(connection, player, c);
        }

        private ClientState EnsureClient(int slot)
        {
            ClientState c = _clients[slot];
            if (c != null) return c;
            c = new ClientState { Ring = new SnapshotBuffer[ServerWire.Ring] };
            for (int i = 0; i < ServerWire.Ring; i++) c.Ring[i] = new SnapshotBuffer(_game.MaxSnapshotEntities, _game.SnapshotFieldCount);
            _clients[slot] = c;
            return c;
        }

        private static void ResetBaselines(ClientState c)
        {
            for (int i = 0; i < ServerWire.Ring; i++) { c.Ring[i].Clear(); c.Ring[i].Tick = 0; }
            c.HasAck = false;
        }

        private void OnAvailabilityProbe(in TransportMessage message)
        {
            _reader.Reset(_rx, 1, message.Length - 1);
            uint nonce = _reader.ReadUInt32();
            Result read = HandshakeCodec.TryReadRequest(_reader, out HandshakeRequest request);
            if (read.IsFailure || _reader.Failed || _reader.Remaining != 0) return;
            byte reject = (byte)_validator.Evaluate(request);
            if (reject == 0 && _players.Count >= _config.MaxClients) reject = AwayCount > 0 ? ServerWire.RejectReconnecting : ServerWire.RejectFull;
            if (reject == (byte)HandshakeReject.CatalogMismatch && _contentPacks.Count > 0) SendPackList(message.From, nonce);
            _writer.Reset(_tx, 0, _tx.Length);
            _writer.WriteByte(ServerAvailabilityProbe.ReplyKind);
            _writer.WriteUInt32(nonce);
            _writer.WriteByte(reject);
            _transport.Send(message.From, TransportChannel.Reliable, new ArraySegment<byte>(_tx, 0, _writer.Length));
        }

        /// <summary>The server's content packs (ADR-0026), named to a probe whose catalog hash did not match. Empty by default: no list is sent.</summary>
        public void SetContentPacks(IReadOnlyList<ContentPackInfo> packs)
        {
            _contentPacks.Clear();
            if (packs != null) for (int i = 0; i < packs.Count && _contentPacks.Count < ServerAvailabilityProbe.MaxPacks; i++) _contentPacks.Add(packs[i]);
        }

        // Probe path only (not a tick): may allocate. Packs beyond the packet size are left out.
        private void SendPackList(ConnectionId to, uint nonce)
        {
            int used = 6, count = 0;
            for (int i = 0; i < _contentPacks.Count; i++)
            {
                int size = ServerAvailabilityProbe.TextSize(_contentPacks[i].Id, ServerAvailabilityProbe.MaxIdChars) + ServerAvailabilityProbe.TextSize(_contentPacks[i].Version, ServerAvailabilityProbe.MaxVersionChars) + 9;
                if (used + size > _tx.Length) break;
                used += size; count++;
            }
            if (count == 0) return;
            _writer.Reset(_tx, 0, _tx.Length);
            _writer.WriteByte(ServerAvailabilityProbe.PackListKind);
            _writer.WriteUInt32(nonce);
            _writer.WriteByte((byte)count);
            for (int i = 0; i < count; i++)
            {
                ContentPackInfo pack = _contentPacks[i];
                ServerAvailabilityProbe.WriteText(_writer, pack.Id, ServerAvailabilityProbe.MaxIdChars);
                ServerAvailabilityProbe.WriteText(_writer, pack.Version, ServerAvailabilityProbe.MaxVersionChars);
                _writer.WriteByte((byte)pack.Kind);
                _writer.WriteUInt64(pack.Fingerprint);
            }
            _transport.Send(to, TransportChannel.Reliable, new ArraySegment<byte>(_tx, 0, _writer.Length));
        }

        private void Refuse(ConnectionId to, byte reject)
        {
            HandshakesRejected++;
            _writer.Reset(_tx, 0, _tx.Length);
            _writer.WriteByte(ServerWire.KindHelloReply);
            _writer.WriteByte(0);
            _writer.WriteByte(reject);
            _transport.Send(to, TransportChannel.Reliable, new ArraySegment<byte>(_tx, 0, _writer.Length));
        }

        private void SendHelloReply(ConnectionId to, PlayerId player, ClientState c)
        {
            _writer.Reset(_tx, 0, _tx.Length);
            _writer.WriteByte(ServerWire.KindHelloReply);
            _writer.WriteByte(1);
            _writer.WriteByte(0);
            _writer.WriteUInt16((ushort)_config.TickRate);
            _writer.WriteByte((byte)_game.SnapshotFieldCount);
            _writer.WriteUInt32((uint)_game.MaxSnapshotEntities);
            _writer.WriteByte((byte)player.Slot);
            _writer.WriteByte(c.Resumed ? (byte)1 : (byte)0);
            bool ticket = _signer != null && _config.ReconnectWindowTicks > 0;
            if (ticket)
            {
                _writer.WriteByte((byte)(TicketCodec.PayloadBytes + _signer.SignatureLength));
                TicketCodec.Write(_writer, new ReconnectTicket(player, _config.SessionId, long.MaxValue), _signer);
            }
            else _writer.WriteByte(0);
            _game.WriteWelcome(player, _writer);
            if (_writer.Overflow) { EventFailures++; Refuse(to, ServerWire.RejectFull); return; }
            _transport.Send(to, TransportChannel.Reliable, new ArraySegment<byte>(_tx, 0, _writer.Length));
        }

        // Intent -> Validate -> Apply. The sender is the transport's connection, never a field of the packet.
        private void OnIntent(in TransportMessage message)
        {
            if (!TryFindClient(message.From, out PlayerId player, out ClientState c)) { IntentsFromStrangers++; return; }
            c.LastHeardTick = _clock.Tick;
            _reader.Reset(_rx, 1, message.Length - 1);
            Result parsed = EnvelopeCodec.TryRead(_reader, out EnvelopeHeader header, out ReadOnlySpan<byte> payload);
            if (parsed.IsFailure) { Reject(parsed.Error.Code); return; }
            Result admitted = _gate.Admit(player, header);
            if (admitted.IsFailure)
            {
                Reject(admitted.Error.Code);
                if (_config.MaxViolations > 0 && _limiter.ViolationCount(player) >= _config.MaxViolations) Kick(player);
                return;
            }
            Result applied = _game.ApplyIntent(player, header.Type, payload);
            if (applied.IsFailure) { Reject(applied.Error.Code); return; }
            IntentsApplied++;
            c.EventsDirty = true;
        }

        private void Reject(string code)
        {
            IntentsRejected++;
            LastRejection = code;
        }

        private void OnAck(in TransportMessage message)
        {
            if (message.Length < 6 || !TryFindClient(message.From, out _, out ClientState c)) return;
            c.LastHeardTick = _clock.Tick;
            _reader.Reset(_rx, 1, message.Length - 1);
            uint tick = _reader.ReadUInt32();
            byte needFull = _reader.ReadByte();
            if (_reader.Failed) return;
            if (needFull != 0) { c.HasAck = false; return; }
            if (tick <= _clock.Tick && (!c.HasAck || tick > c.Acked)) { c.Acked = tick; c.HasAck = true; }
        }

        private void SendSnapshot(PlayerId player, ClientState c)
        {
            _current.Clear();
            _current.Tick = (uint)_clock.Tick;
            Result written = _game.WriteSnapshot(player, _current);
            if (written.IsFailure) { SnapshotSendFailures++; return; }

            SnapshotBuffer baseline = null;
            if (c.HasAck)
            {
                SnapshotBuffer candidate = c.Ring[c.Acked % ServerWire.Ring];
                if (candidate.Tick == c.Acked && _current.Tick - c.Acked < ServerWire.Ring - 2) baseline = candidate;
            }
            SnapshotBuffer view = c.Ring[_current.Tick % ServerWire.Ring];
            _tx[0] = ServerWire.KindSnapshot;
            _writer.Reset(_tx, 1, _tx.Length - 1);
            Result encoded = _encoder.Encode(_current, baseline, player, null, _tx.Length - 1, _writer, view, out _);
            if (encoded.IsFailure) { SnapshotSendFailures++; return; }
            Result sent = _transport.Send(c.Connection, TransportChannel.Unreliable, new ArraySegment<byte>(_tx, 0, _writer.Length + 1));
            if (sent.IsFailure) { SnapshotSendFailures++; return; }
            SnapshotsSent++;
            SnapshotBytes += _writer.Length + 1;
        }

        private void FlushEvents(PlayerId player, ClientState c)
        {
            for (int n = 0; n < _config.MaxEventPacketsPerTick; n++)
            {
                _tx[0] = ServerWire.KindEvent;
                _writer.Reset(_tx, 1, _tx.Length - 1);
                _writer.WriteUInt32(c.EventSeq);
                bool more = _game.DrainEvents(player, _writer);
                if (_writer.Overflow) { EventFailures++; return; }
                if (_writer.Length == 4) return;
                Result sent = _transport.Send(c.Connection, TransportChannel.Reliable, new ArraySegment<byte>(_tx, 0, _writer.Length + 1));
                if (sent.IsFailure) { EventFailures++; return; }
                c.EventSeq++;
                EventPacketsSent++;
                EventBytes += _writer.Length + 1;
                if (!more) return;
            }
        }
    }
}
