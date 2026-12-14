using System;
using System.Collections.Generic;
using Curitor.Core.Abstractions;

namespace Curitor.Multiplayer
{
    /// <summary>Wire format shared by <see cref="ServerHost"/> and <see cref="ClientHost"/>. Every packet starts with a kind byte; intent and snapshot parts are the module's own codecs.</summary>
    public static class ServerWire
    {
        public const byte KindHello = 1;       // client to server: HandshakeCodec request, optionally followed by a reconnect ticket
        public const byte KindHelloReply = 2;  // server to client: accepted, reject, tick rate, snapshot layout, player slot, resumed flag, ticket, game welcome bytes
        public const byte KindIntent = 3;      // client to server: EnvelopeCodec header and payload
        public const byte KindSnapshot = 4;    // server to client: SnapshotEncoder packet (per viewer)
        public const byte KindAck = 5;         // client to server: acknowledged snapshot tick and a "need a full snapshot" flag
        public const byte KindEvent = 7;       // server to client, reliable: u32 batch number, then the game's event bytes

        /// <summary>Hello refused because every slot is taken (after <see cref="HandshakeReject"/> values 1 to 4).</summary>
        public const byte RejectFull = 5;

        /// <summary>Hello refused because every slot is taken and at least one of them is only held for a player who is reconnecting; a slot may be free in a few seconds.</summary>
        public const byte RejectReconnecting = 7;

        /// <summary>Hello refused because the reconnect ticket is invalid, expired, or its slot is no longer waiting. Join again without a ticket.</summary>
        public const byte RejectTicket = 6;

        /// <summary>Snapshot states kept as delta baselines, indexed by tick modulo this value.</summary>
        public const int Ring = 64;

        public const int MaxSnapshotFields = 8;
        public const int MaxEntitiesLimit = 4096;
    }

    /// <summary>One intent type a game accepts: wire registration and its token bucket. Both are data of the game, the host owns the gate.</summary>
    public readonly struct IntentTypeSpec
    {
        public IntentTypeInfo Info { get; }
        public RateLimit Limit { get; }

        public IntentTypeSpec(IntentTypeInfo info, RateLimit limit)
        {
            Info = info;
            Limit = limit;
        }
    }

    /// <summary>
    /// The game as the <see cref="ServerHost"/> sees it. It knows no network: bytes in (already admitted intents), records and event bytes out.
    /// Product adapters (for example a tower defense referee or a survival match) implement it in their own package; the module has no game code.
    /// All members run on the host's thread and must not allocate in steady state.
    /// </summary>
    [ExtensionPoint]
    public interface IServerGame
    {
        /// <summary>Stable id of the product (see <see cref="ProductIds.Hash"/>). Clients of another product are refused at the handshake.</summary>
        uint ProductId { get; }

        /// <summary>Hash over the content catalog; clients with another catalog are refused.</summary>
        ulong CatalogHash { get; }

        /// <summary>Fields per snapshot record, 1 to 8. Fixed per game.</summary>
        int SnapshotFieldCount { get; }

        /// <summary>Largest number of records in one snapshot, at most <see cref="ServerWire.MaxEntitiesLimit"/>.</summary>
        int MaxSnapshotEntities { get; }

        /// <summary>The intent types this game accepts. Read once at construction; ids must be unique.</summary>
        IReadOnlyList<IntentTypeSpec> IntentTypes { get; }

        /// <summary>A player took a slot. <paramref name="resumed"/> is true when a dropped player came back with a ticket: re-send pending offers and events.</summary>
        void OnPlayerJoined(PlayerId player, bool resumed);

        /// <summary>The connection of the player is gone but the slot is held for a reconnect (only with a ticket signer and a reconnect window).</summary>
        void OnPlayerAway(PlayerId player);

        /// <summary>The slot is free for good: left, kicked, timed out, or the reconnect window ran out.</summary>
        void OnPlayerLeft(PlayerId player);

        /// <summary>
        /// Validate and apply one intent that passed the gate (registered type, size, rate, sequence). The player comes from the transport, never from the
        /// packet. A failure is counted and logged by the host; the game owns the meaning of the error.
        /// </summary>
        Result ApplyIntent(PlayerId player, IntentTypeId type, ReadOnlySpan<byte> payload);

        /// <summary>One simulation tick. Called once per host tick before snapshots are written.</summary>
        void Step(long tick);

        /// <summary>Fills <paramref name="target"/> with the records this viewer may see (own state full, others reduced or hidden). Called per viewer and snapshot; the host cleared it and set its tick.</summary>
        Result WriteSnapshot(PlayerId viewer, SnapshotBuffer target);

        /// <summary>
        /// Writes pending reliable events of the player (offers, banners, victory) into the writer, in the game's own framing, as many as fit. Returns true when more
        /// remain. Events are removed from the game's queue when written; the host sends them on the reliable channel with a batch number.
        /// </summary>
        bool DrainEvents(PlayerId player, PacketWriter writer);

        /// <summary>Optional bytes for the hello reply (lane, seed, settings). Written once per join and resume.</summary>
        void WriteWelcome(PlayerId player, PacketWriter writer);

        /// <summary>Hash of the simulation state, for determinism checks and desync detection.</summary>
        ulong StateHash();
    }

    /// <summary>Everything the host needs besides the game, all data (server-config.json and the multiplayer profile feed it).</summary>
    public readonly struct ServerHostConfig
    {
        public ushort ProtocolVersion { get; }
        public ushort MinProtocolVersion { get; }
        public int TickRate { get; }
        public int MaxClients { get; }

        /// <summary>A snapshot is written every N ticks per client (1 = every tick).</summary>
        public int SnapshotEveryTicks { get; }

        /// <summary>Ticks without any packet after which a client is dropped although the transport still reports it connected. 0 = never.</summary>
        public int IdleTimeoutTicks { get; }

        /// <summary>Ticks a dropped player keeps the slot for a ticket reconnect. 0 = the slot is freed at once. Needs a ticket signer.</summary>
        public int ReconnectWindowTicks { get; }

        /// <summary>Rate-limit violations after which a player is kicked. 0 = never.</summary>
        public int MaxViolations { get; }

        /// <summary>Reliable event packets per client and tick at most.</summary>
        public int MaxEventPacketsPerTick { get; }

        /// <summary>Id of this server session, part of reconnect tickets.</summary>
        public ulong SessionId { get; }

        /// <summary>
        /// True when a player hosts: the server runs inside that player's process and serves a local loopback client next to the remote ones
        /// (see <see cref="ListenServer"/>). The game must then never write to online accounts (economy, ranking, progression of the online profile):
        /// a listen server is not authoritative for them (AGENTS.md section 4). The host loop itself writes nothing; the flag is for the game behind <see cref="IServerGame"/>.
        /// </summary>
        public bool IsListenServer { get; }

        public ServerHostConfig(ushort protocolVersion, ushort minProtocolVersion, int tickRate, int maxClients, int snapshotEveryTicks = 1, int idleTimeoutTicks = 0,
            int reconnectWindowTicks = 0, int maxViolations = 100, int maxEventPacketsPerTick = 4, ulong sessionId = 0, bool isListenServer = false)
        {
            if (minProtocolVersion > protocolVersion) throw new ArgumentOutOfRangeException(nameof(minProtocolVersion), "The minimum protocol version cannot exceed the current one.");
            if (tickRate < 1 || tickRate > 240) throw new ArgumentOutOfRangeException(nameof(tickRate), "The tick rate must be 1 to 240.");
            if (maxClients < 1 || maxClients > PlayerId.MaxPlayers) throw new ArgumentOutOfRangeException(nameof(maxClients), "Clients must be 1 to " + PlayerId.MaxPlayers + ".");
            if (snapshotEveryTicks < 1 || snapshotEveryTicks > 30) throw new ArgumentOutOfRangeException(nameof(snapshotEveryTicks), "A snapshot is written every 1 to 30 ticks.");
            if (idleTimeoutTicks < 0 || reconnectWindowTicks < 0 || maxViolations < 0) throw new ArgumentOutOfRangeException(nameof(idleTimeoutTicks), "Timeouts and thresholds cannot be negative.");
            if (maxEventPacketsPerTick < 1 || maxEventPacketsPerTick > 32) throw new ArgumentOutOfRangeException(nameof(maxEventPacketsPerTick), "Event packets per tick must be 1 to 32.");
            ProtocolVersion = protocolVersion;
            MinProtocolVersion = minProtocolVersion;
            TickRate = tickRate;
            MaxClients = maxClients;
            SnapshotEveryTicks = snapshotEveryTicks;
            IdleTimeoutTicks = idleTimeoutTicks;
            ReconnectWindowTicks = reconnectWindowTicks;
            MaxViolations = maxViolations;
            MaxEventPacketsPerTick = maxEventPacketsPerTick;
            SessionId = sessionId;
            IsListenServer = isListenServer;
        }

        /// <summary>The same configuration with <see cref="IsListenServer"/> set.</summary>
        public ServerHostConfig AsListenServer()
            => new ServerHostConfig(ProtocolVersion, MinProtocolVersion, TickRate, MaxClients, SnapshotEveryTicks, IdleTimeoutTicks, ReconnectWindowTicks, MaxViolations, MaxEventPacketsPerTick, SessionId, isListenServer: true);
    }
}
