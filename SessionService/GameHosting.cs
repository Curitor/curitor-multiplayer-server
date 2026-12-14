using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Curitor.Core.Abstractions;
using Curitor.Multiplayer;

namespace Curitor.SessionService;

/// <summary>
/// A game that the service hosts itself, in this process, next to lobbies, relay, saves, boards and chat (section "games" of server-config.json).
/// The service knows no game: your game project implements this interface (and <see cref="IServerGame"/>, the engine-free game of the multiplayer module) and the
/// operator lists the dll in <c>games.assemblies</c>. One plugin describes one product; every room (one per allocated lobby) gets its own game instance from
/// <see cref="Create"/>. All members run on the room loop thread and must not block.
/// A type qualifies when it is public, not abstract, implements this interface and has either a public static <c>Create()</c> returning one or a public parameterless constructor.
/// </summary>
[ExtensionPoint]
public interface IGamePlugin
{
    /// <summary>Product id as in server-config.json (hashed with <see cref="ProductIds.Hash"/>); the game's <see cref="IServerGame.ProductId"/> must be that hash.</summary>
    string ProductId { get; }

    /// <summary>Hash over the content catalog; the game's <see cref="IServerGame.CatalogHash"/> must be equal. Clients with another catalog are refused.</summary>
    ulong CatalogHash { get; }

    /// <summary>Simulation ticks per second, 1 to 240.</summary>
    int TickRate { get; }

    /// <summary>Players per room, 1 to <see cref="PlayerId.MaxPlayers"/>.</summary>
    int MaxClients { get; }

    /// <summary>A snapshot is written every N ticks per client, 1 to 30.</summary>
    int SnapshotEveryTicks => 1;

    /// <summary>Ticks without any packet after which a client is dropped. 0 = never.</summary>
    int IdleTimeoutTicks => 0;

    /// <summary>
    /// Further catalog hashes a lobby of this product may carry besides the configured <c>catalogHash</c> and <see cref="CatalogHash"/> (for example one per content pack combination
    /// that the plugin's game handles). Default: none, a plugin built against an older interface behaves as before (default interface member, binary compatible).
    /// </summary>
    IReadOnlyCollection<ulong> AcceptedCatalogHashes => Array.Empty<ulong>();

    /// <summary>
    /// Ticks a dropped player's seat is held so the same client can resume with its reconnect ticket (see <see cref="ServerHostConfig.ReconnectWindowTicks"/>). 0 = no ticket, a drop frees the seat at once.
    /// Default interface member: a plugin built against an older interface keeps 0. The service signs the tickets of each room with its own random key; the game must keep a seat's state while the player is away (<see cref="IServerGame.OnPlayerAway"/>).
    /// </summary>
    int ReconnectWindowTicks => 0;

    /// <summary>Starts the game of one room. <paramref name="request"/> carries the session id of the lobby.</summary>
    IServerGame Create(AllocationRequest request);
}

/// <summary>Loads and checks <see cref="IGamePlugin"/>s from the <c>plugins</c> folder (listed in <c>games.assemblies</c>), with the same rules as <see cref="VerifierPlugins"/>.</summary>
public static class GamePlugins
{
    public const string ErrorCode = "games.plugin.invalid";

    public static Result<List<IGamePlugin>> Load(IEnumerable<string> files, string baseFolder, ServiceConfig config, Action<string> log = null)
    {
        var loaded = PluginLoader.Load<IGamePlugin>(files, baseFolder, "games.assemblies", "game", ErrorCode, p => p.ProductId, log);
        if (loaded.IsFailure) return loaded;
        var check = Validate(loaded.Value, config);
        return check.IsFailure ? Result<List<IGamePlugin>>.Failure(check.Error.Code, check.Error.Message) : loaded;
    }

    /// <summary>Checks settings, product id and catalog hash of every plugin and starts one throw-away game of each, so a wrong plugin fails at start instead of at the first match.</summary>
    public static Result Validate(IReadOnlyList<IGamePlugin> plugins, ServiceConfig config)
    {
        var seen = new HashSet<uint>();
        foreach (var plugin in plugins)
        {
            string name = "Game plugin '" + plugin.ProductId + "' (" + plugin.GetType().FullName + ")";
            if (string.IsNullOrWhiteSpace(plugin.ProductId)) return Result.Failure(ErrorCode, "A game plugin (" + plugin.GetType().FullName + ") has an empty ProductId.");
            uint hash = ProductIds.Hash(plugin.ProductId);
            if (!seen.Add(hash)) return Result.Failure(ErrorCode, "Two game plugins claim the product '" + plugin.ProductId + "'. Keep one.");
            try { HostConfig(plugin, config, 0); }
            catch (ArgumentOutOfRangeException e) { return Result.Failure(ErrorCode, name + " has unusable settings: " + e.Message); }
            try
            {
                var game = plugin.Create(new AllocationRequest("probe", hash, config.RegionLabel));
                if (game == null) return Result.Failure(ErrorCode, name + " returned no game from Create().");
                if (game.ProductId != hash) return Result.Failure(ErrorCode, name + " creates a game with ProductId " + game.ProductId + " but the plugin's ProductId hashes to " + hash + ". Return the same product id from both.");
                if (game.CatalogHash != plugin.CatalogHash) return Result.Failure(ErrorCode, name + " creates a game with another CatalogHash than the plugin reports. Return the same hash from both.");
                if (game.SnapshotFieldCount < 1 || game.SnapshotFieldCount > ServerWire.MaxSnapshotFields) return Result.Failure(ErrorCode, name + ": SnapshotFieldCount must be 1 to " + ServerWire.MaxSnapshotFields + ".");
                if (game.MaxSnapshotEntities < 1 || game.MaxSnapshotEntities > ServerWire.MaxEntitiesLimit) return Result.Failure(ErrorCode, name + ": MaxSnapshotEntities must be 1 to " + ServerWire.MaxEntitiesLimit + ".");
                (game as IDisposable)?.Dispose();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return Result.Failure(ErrorCode, name + " failed to create its game: " + e.Message);
            }
        }
        return Result.Success();
    }

    internal static ServerHostConfig HostConfig(IGamePlugin plugin, ServiceConfig config, ulong sessionNumber) =>
        new ServerHostConfig((ushort)config.Service.ProtocolVersion, (ushort)config.Service.MinProtocolVersion, plugin.TickRate, plugin.MaxClients,
            plugin.SnapshotEveryTicks, plugin.IdleTimeoutTicks, plugin.ReconnectWindowTicks, sessionId: sessionNumber);
}

/// <summary>Reconnect ticket signer of one game room: HMAC-SHA256 truncated to 16 bytes, random key per room. A ticket only works in the room that issued it and ends with it.</summary>
internal sealed class RoomTicketSigner : ITicketSigner, IDisposable
{
    public const int Length = 16;
    private readonly System.Security.Cryptography.HMACSHA256 _hmac;
    private readonly byte[] _hash = new byte[32];

    public RoomTicketSigner() => _hmac = new System.Security.Cryptography.HMACSHA256(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    public int SignatureLength => Length;

    public void Sign(ReadOnlySpan<byte> payload, Span<byte> signature)
    {
        _hmac.TryComputeHash(payload, _hash, out _);
        _hash.AsSpan(0, Length).CopyTo(signature);
    }

    public bool Verify(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != Length) return false;
        Span<byte> expected = stackalloc byte[Length];
        Sign(payload, expected);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected, signature);
    }

    public void Dispose() => _hmac.Dispose();
}

/// <summary>
/// Runs the games of <see cref="IGamePlugin"/>s inside the service: an allocation starts a room (its own UDP socket on a port from <c>games.portFirst</c>..<c>portLast</c>,
/// a <see cref="UdpTransport"/> in server mode, a <see cref="ServerHost"/> and the plugin's game); releasing it stops the room and frees the port.
/// One thread ticks all rooms, so a game must not block. The service does not scale across machines; for that use the dedicated pool (<see cref="StaticPoolAllocator"/>).
/// </summary>
public sealed class InProcessGameAllocator : IGameServerAllocator, IDisposable
{
    public const string RoomsFull = "svc.alloc.rooms_full";
    public const string NoPort = "svc.alloc.no_port";
    public const string GameFailed = "svc.alloc.game_failed";

    private sealed class Room
    {
        public string Id;
        public int Port;
        public SystemUdpSocket Socket;
        public ServerHost Host;
        public IServerGame Game;
        public RoomTicketSigner Signer;
        public long LastTimestamp;
        /// <summary>Stopwatch timestamp of the next tick on the room's grid (anchored at its creation).</summary>
        public long NextDue;
        /// <summary>Stopwatch ticks per game tick.</summary>
        public long Step;
        public bool Faulted;
    }

    private readonly object _gate = new();
    private readonly Dictionary<uint, IGamePlugin> _plugins = new();
    private readonly Dictionary<string, Room> _rooms = new();
    private readonly ServiceConfig _config;
    private readonly GamesSection _games;
    private readonly IPAddress _bind;
    private readonly Action<string> _log;
    private readonly ManualResetEventSlim _hasRooms = new(false);
    private Thread _thread;
    private volatile bool _stop;
    private int _nextSession;

    public InProcessGameAllocator(IEnumerable<IGamePlugin> plugins, ServiceConfig config, Action<string> log = null)
    {
        foreach (var p in plugins ?? Array.Empty<IGamePlugin>()) _plugins[ProductIds.Hash(p.ProductId)] = p;
        _config = config;
        _games = config.Games;
        _bind = IPAddress.TryParse(_games.BindAddress, out var ip) ? ip : IPAddress.Any;
        _log = log;
    }

    public bool Handles(uint productId) => _plugins.ContainsKey(productId);

    public bool Owns(string allocationId) { lock (_gate) return _rooms.ContainsKey(allocationId); }

    public int Active { get { lock (_gate) return _rooms.Count; } }

    public Task<Result<GameServerAllocation>> AllocateAsync(AllocationRequest request, CancellationToken cancellation)
    {
        if (!_plugins.TryGetValue(request.ProductId, out var plugin))
            return Task.FromResult(Result<GameServerAllocation>.Failure("svc.alloc.no_game", "No game plugin is loaded for this product. List its dll in games.assemblies."));
        lock (_gate)
        {
            if (_stop) return Task.FromResult(Result<GameServerAllocation>.Failure(GameFailed, "The service is stopping."));
            if (_rooms.Count >= _games.MaxRooms)
                return Task.FromResult(Result<GameServerAllocation>.Failure(RoomsFull, "All " + _games.MaxRooms + " game rooms of this service are in use. Raise games.maxRooms or wait for a session to end."));
            IServerGame game;
            ServerHost host;
            SystemUdpSocket socket = null;
            RoomTicketSigner signer = null;
            try
            {
                var bound = Bind();
                if (bound.IsFailure) return Task.FromResult(Result<GameServerAllocation>.Failure(bound.Error.Code, bound.Error.Message));
                socket = bound.Value;
                game = plugin.Create(request);
                var transport = new UdpTransport(socket, new ConnectionId(0));
                transport.AcceptUnregisteredPeers(1);
                if (plugin.ReconnectWindowTicks > 0) signer = new RoomTicketSigner();
                host = new ServerHost(transport, game, GamePlugins.HostConfig(plugin, _config, (ulong)++_nextSession), signer);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                socket?.Dispose();
                signer?.Dispose();
                _log?.Invoke("Game room for '" + plugin.ProductId + "' failed to start: " + e.Message);
                return Task.FromResult(Result<GameServerAllocation>.Failure(GameFailed, "The game '" + plugin.ProductId + "' could not start a room: " + e.Message));
            }
            string id = "room-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            long created = Stopwatch.GetTimestamp();
            long step = Math.Max(1, Stopwatch.Frequency / Math.Max(1, plugin.TickRate));
            _rooms[id] = new Room { Id = id, Port = socket.Port, Socket = socket, Host = host, Game = game, Signer = signer, LastTimestamp = created, Step = step, NextDue = created + step };
            RaiseTimerResolution();
            EnsureThread();
            _hasRooms.Set();
            _log?.Invoke("Game room " + id + " for '" + plugin.ProductId + "' (session " + request.SessionId + ") on UDP " + socket.Port + ".");
            return Task.FromResult(Result<GameServerAllocation>.Success(new GameServerAllocation(id, _games.PublicHost, socket.Port)));
        }
    }

    public Task<Result> ReleaseAsync(string allocationId, CancellationToken cancellation)
    {
        lock (_gate)
        {
            if (!_rooms.Remove(allocationId, out var room))
                return Task.FromResult(Result.Failure("svc.alloc.unknown", "The allocation id is unknown or already released."));
            Close(room);
            if (_rooms.Count == 0) { _hasRooms.Reset(); LowerTimerResolution(); }
            _log?.Invoke("Game room " + allocationId + " closed, UDP " + room.Port + " is free.");
        }
        return Task.FromResult(Result.Success());
    }

    public void Dispose()
    {
        Thread thread;
        lock (_gate)
        {
            _stop = true;
            thread = _thread;
            foreach (var room in _rooms.Values) Close(room);
            _rooms.Clear();
            LowerTimerResolution();
        }
        _hasRooms.Set();
        thread?.Join(2000);
        _hasRooms.Dispose();
    }

    // Windows rounds Sleep(1) up to the 15.6 ms system timer by default, which makes a 60 Hz room tick late by up to a timer period. While rooms exist the resolution is raised to 1 ms
    // (winmm timeBeginPeriod, process wide, released with the last room). Other systems and a failing call keep the default; the loop then spins for the last part of a wait.
    private bool _timerRaised;

    private void RaiseTimerResolution()
    {
        if (_timerRaised || !OperatingSystem.IsWindows()) return;
        try { _timerRaised = WinMm.timeBeginPeriod(1) == 0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { _log?.Invoke("The 1 ms timer resolution is not available; room ticks may be up to 16 ms late."); }
    }

    private void LowerTimerResolution()
    {
        if (!_timerRaised) return;
        _timerRaised = false;
        try { WinMm.timeEndPeriod(1); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    private static class WinMm
    {
        [System.Runtime.InteropServices.DllImport("winmm.dll")] internal static extern uint timeBeginPeriod(uint period);
        [System.Runtime.InteropServices.DllImport("winmm.dll")] internal static extern uint timeEndPeriod(uint period);
    }

    private static void Close(Room room)
    {
        room.Faulted = true;
        room.Socket.Dispose();
        (room.Game as IDisposable)?.Dispose();
        room.Signer?.Dispose();
    }

    private Result<SystemUdpSocket> Bind()
    {
        try
        {
            if (_games.PortFirst == 0) return Result<SystemUdpSocket>.Success(new SystemUdpSocket(0, _bind));
        }
        catch (SocketException e) { return Result<SystemUdpSocket>.Failure(NoPort, "No UDP port could be opened: " + e.Message); }
        var used = new HashSet<int>(_rooms.Values.Select(r => r.Port));
        for (int port = _games.PortFirst; port <= _games.PortLast; port++)
        {
            if (used.Contains(port)) continue;
            try { return Result<SystemUdpSocket>.Success(new SystemUdpSocket(port, _bind)); }
            catch (SocketException) { /* taken by another program: try the next one */ }
        }
        return Result<SystemUdpSocket>.Failure(NoPort, "No free UDP port between games.portFirst " + _games.PortFirst + " and games.portLast " + _games.PortLast + ". Widen the range or lower games.maxRooms.");
    }

    private void EnsureThread()
    {
        if (_thread != null) return;
        _thread = new Thread(Loop) { IsBackground = true, Name = "curitor-game-rooms" };
        _thread.Start();
    }

    private void Loop()
    {
        while (!_stop)
        {
            if (!_hasRooms.Wait(250)) continue;   // no rooms: the thread sleeps, nothing spins
            long earliest = long.MaxValue;
            lock (_gate)
            {
                long now = Stopwatch.GetTimestamp();
                foreach (var room in _rooms.Values)
                {
                    if (room.Faulted) continue;
                    if (now >= room.NextDue)
                    {
                        // one call per grid point of the room: the host gets exactly the time of the ticks that are due (a late loop adds the missed points, at most a quarter second)
                        long points = 1 + (now - room.NextDue) / room.Step;
                        double delta = Math.Min(points * room.Step / (double)Stopwatch.Frequency, 0.25);
                        room.NextDue += points * room.Step;
                        room.LastTimestamp = now;
                        try { room.Host.Update(delta); }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            _log?.Invoke("Game room " + room.Id + " stopped after an error in the game: " + e.Message);
                            Close(room);
                            continue;
                        }
                    }
                    if (room.NextDue < earliest) earliest = room.NextDue;
                }
            }
            WaitUntil(earliest);
        }
    }

    // Sleep for most of the wait (the timer resolution is 1 ms while rooms exist, see RaiseTimerResolution), then yield until the tick is due, so a tick is late by microseconds instead of a timer period.
    private void WaitUntil(long due)
    {
        if (due == long.MaxValue) { Thread.Sleep(1); return; }
        const double SleepMarginMs = 2.0;
        double remainingMs = (due - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
        if (remainingMs > SleepMarginMs) Thread.Sleep((int)(remainingMs - SleepMarginMs));
        while (!_stop && Stopwatch.GetTimestamp() < due) Thread.Yield();
    }
}

/// <summary>Sends allocations of products with a game plugin to the in-process rooms and everything else to the fallback (the dedicated pool).</summary>
public sealed class GameAllocatorChain : IGameServerAllocator
{
    private readonly InProcessGameAllocator _games;
    private readonly IGameServerAllocator _fallback;

    public GameAllocatorChain(InProcessGameAllocator games, IGameServerAllocator fallback)
    {
        _games = games;
        _fallback = fallback;
    }

    public Task<Result<GameServerAllocation>> AllocateAsync(AllocationRequest request, CancellationToken cancellation) =>
        _games.Handles(request.ProductId) ? _games.AllocateAsync(request, cancellation) : _fallback.AllocateAsync(request, cancellation);

    public Task<Result> ReleaseAsync(string allocationId, CancellationToken cancellation) =>
        _games.Owns(allocationId) ? _games.ReleaseAsync(allocationId, cancellation) : _fallback.ReleaseAsync(allocationId, cancellation);
}
