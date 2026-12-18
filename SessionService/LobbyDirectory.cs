using Curitor.Core.Abstractions;
using Curitor.Multiplayer;

namespace Curitor.SessionService;

public sealed record LobbyTicket(string SessionId, string JoinCode, int Slot, string RelayToken, long ExpiresAtUnix);

public sealed record LobbyPlayer(int Slot, string Name);

public sealed record LobbyMemberState(string SessionId, int Slot, int PlayerCount, int MaxPlayers, IReadOnlyList<LobbyPlayer> Players);

public sealed record LobbySummary(string SessionId, string Name, string JoinCode, int PlayerCount, int MaxPlayers, uint ProductId);

/// <summary>
/// Lobbies, join codes and relay credentials. The lobby rules (capacity, slots, state) are the module's own <see cref="Lobby"/>;
/// the handshake is the module's own <see cref="HandshakeValidator"/>. The host of a lobby is the listen server: when it leaves, the lobby closes.
/// </summary>
public sealed class LobbyDirectory
{
    private sealed class Entry
    {
        public string SessionId;
        public string Code;
        public string Name;
        public bool Private;
        public Lobby Lobby;
        public HandshakeValidator Validator;
        public readonly Dictionary<RelayToken, int> Members = new();
        public readonly Dictionary<int, string> Names = new();
        public long LastActivity;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _byId = new();
    private readonly Dictionary<string, Entry> _byCode = new();
    private readonly ServiceConfig _config;
    private readonly TimeProvider _time;
    private readonly IRelayRegistry _relay;
    private readonly Func<string> _codeGenerator;

    /// <summary>Raised (outside the lock) when a lobby ends, with its session id.</summary>
    public event Action<string> LobbyClosed;

    private readonly Func<uint, IEnumerable<ulong>> _extraHashes;

    /// <param name="extraCatalogHashes">Optional: catalog hashes, besides the configured one, that a lobby of the given product id may use (reported by game plugins). Null = only the configured hash.</param>
    public LobbyDirectory(ServiceConfig config, TimeProvider time, IRelayRegistry relay, Func<string> codeGenerator = null, Func<uint, IEnumerable<ulong>> extraCatalogHashes = null)
    {
        _extraHashes = extraCatalogHashes;
        _config = config;
        _time = time;
        _relay = relay;
        _codeGenerator = codeGenerator ?? (() => JoinCodes.Generate(config.Service.JoinCodeLength));
    }

    public int LobbyCount { get { lock (_gate) return _byId.Count; } }

    public int PlayerCount { get { lock (_gate) return _byId.Values.Sum(e => e.Lobby.PlayerCount); } }

    public Result<LobbyTicket> Create(string name, int maxPlayers, bool isPrivate, in HandshakeRequest handshake, string displayName = null)
    {
        var closed = new List<string>();
        try
        {
            lock (_gate)
            {
                Sweep(closed);
                var s = _config.Service;
                if (!_config.TryParseCatalogHash(out var catalog)) return Fail<LobbyTicket>("svc.config.catalog", "The server catalogHash is not a hexadecimal number. Fix server-config.json.");
                var configValidator = new HandshakeValidator(_config.ProductHash, (ushort)s.ProtocolVersion, (ushort)s.MinProtocolVersion, catalog);
                var check = configValidator.Check(handshake);
                if (check.IsFailure && check.Error.Code == "mp.handshake.catalog_mismatch" && IsExtraHash(handshake))
                {
                    // a game plugin of this product reports the hash as accepted (IGamePlugin.AcceptedCatalogHashes): the lobby (and its joiners) use exactly this hash
                    catalog = handshake.CatalogHash;
                    check = new HandshakeValidator(_config.ProductHash, (ushort)s.ProtocolVersion, (ushort)s.MinProtocolVersion, catalog).Check(handshake);
                }
                if (check.IsFailure) return Result<LobbyTicket>.Failure(check.Error);
                if (maxPlayers < 1 || maxPlayers > _config.MaxPlayers)
                    return Fail<LobbyTicket>("svc.lobby.max_players", "maxPlayers must be between 1 and " + _config.MaxPlayers + " (the product's player limit).");
                if (_byId.Count >= s.MaxLobbies)
                    return Fail<LobbyTicket>("svc.lobby.limit", "The service holds the maximum of " + s.MaxLobbies + " lobbies. Try again later or raise service.maxLobbies.");

                string code = null;
                for (int attempt = 0; attempt < 100 && code == null; attempt++)
                {
                    string candidate = JoinCodes.Normalize(_codeGenerator());
                    if (!_byCode.ContainsKey(candidate)) code = candidate;
                }
                if (code == null) return Fail<LobbyTicket>("svc.lobby.code_space", "No free join code was found. Raise service.joinCodeLength.");

                var entry = new Entry
                {
                    SessionId = Guid.NewGuid().ToString("N"),
                    Code = code,
                    Name = name ?? string.Empty,
                    Private = isPrivate,
                    Lobby = new Lobby(new LobbyConfig(maxPlayers, 1, 0)),
                    Validator = new HandshakeValidator(_config.ProductHash, handshake.ProtocolVersion, (ushort)Math.Min(s.MinProtocolVersion, handshake.ProtocolVersion), catalog)
                };
                _byId[entry.SessionId] = entry;
                _byCode[code] = entry;
                return AddMember(entry, displayName);
            }
        }
        finally { Raise(closed); }
    }

    public Result<LobbyTicket> Join(string joinCode, in HandshakeRequest handshake, string displayName = null)
    {
        var closed = new List<string>();
        try
        {
            lock (_gate)
            {
                Sweep(closed);
                if (!_byCode.TryGetValue(JoinCodes.Normalize(joinCode), out var entry))
                    return Fail<LobbyTicket>("svc.lobby.code_unknown", "The join code is unknown or has expired. Ask the host for a fresh code.");
                var check = entry.Validator.Check(handshake);
                if (check.IsFailure) return Result<LobbyTicket>.Failure(check.Error);
                return AddMember(entry, displayName);
            }
        }
        finally { Raise(closed); }
    }

    public Result Leave(string sessionId, string relayToken)
    {
        var closed = new List<string>();
        try
        {
            lock (_gate)
            {
                Sweep(closed);
                if (!_byId.TryGetValue(sessionId ?? string.Empty, out var entry) || !RelayToken.TryParse(relayToken, out var token) || !entry.Members.TryGetValue(token, out int slot))
                    return Result.Failure("svc.lobby.not_member", "The session or relay token is unknown. The lobby may have expired.");
                Touch(entry);
                if (slot == 0) { Close(entry, closed); return Result.Success(); }
                entry.Lobby.Execute(LobbyCommand.Leave(PlayerId.FromSlot(slot)), 0);
                entry.Members.Remove(token);
                entry.Names.Remove(slot);
                _relay.RemoveMember(token);
                return Result.Success();
            }
        }
        finally { Raise(closed); }
    }

    /// <summary>
    /// What a member of a live lobby may know: its own slot and how many players the lobby holds. Counts as activity, so a lobby whose members still ask for its state does not expire.
    /// Fails with <c>svc.lobby.not_member</c> for an unknown lobby or token (the lobby closed or expired).
    /// </summary>
    public Result<LobbyMemberState> GetState(string sessionId, string relayToken)
    {
        var closed = new List<string>();
        try
        {
            lock (_gate)
            {
                Sweep(closed);
                if (!_byId.TryGetValue(sessionId ?? string.Empty, out var entry) || !RelayToken.TryParse(relayToken, out var token) || !entry.Members.TryGetValue(token, out int slot))
                    return Result<LobbyMemberState>.Failure("svc.lobby.not_member", "The session or relay token is unknown. The lobby may have closed or expired.");
                Touch(entry);
                return Result<LobbyMemberState>.Success(new LobbyMemberState(entry.SessionId, slot, entry.Lobby.PlayerCount, entry.Lobby.Config.MaxPlayers,
                    entry.Members.Values.OrderBy(s => s).Select(s => new LobbyPlayer(s, entry.Names.TryGetValue(s, out var n) ? n : DefaultName(s))).ToList()));
            }
        }
        finally { Raise(closed); }
    }

    public bool IsHost(string sessionId, string relayToken)
    {
        lock (_gate)
            return _byId.TryGetValue(sessionId ?? string.Empty, out var entry) && RelayToken.TryParse(relayToken, out var token)
                   && entry.Members.TryGetValue(token, out int slot) && slot == 0;
    }

    /// <summary>Resolves a relay token to the member's slot in a live lobby (used by the chat service). False for an unknown lobby or token.</summary>
    public bool TryGetMemberSlot(string sessionId, string relayToken, out int slot)
    {
        slot = -1;
        lock (_gate)
            return _byId.TryGetValue(sessionId ?? string.Empty, out var entry) && RelayToken.TryParse(relayToken, out var token)
                   && entry.Members.TryGetValue(token, out slot);
    }

    public List<LobbySummary> List(uint? productId)
    {
        var closed = new List<string>();
        try
        {
            lock (_gate)
            {
                Sweep(closed);
                bool showCodes = _config.JoinCodePolicy == "open";
                return _byId.Values
                    .Where(e => !e.Private && (productId == null || productId == _config.ProductHash))
                    .Select(e => new LobbySummary(e.SessionId, e.Name, showCodes ? e.Code : null, e.Lobby.PlayerCount, e.Lobby.Config.MaxPlayers, _config.ProductHash))
                    .ToList();
            }
        }
        finally { Raise(closed); }
    }

    /// <summary>Removes expired lobbies. Called on every request and by a timer.</summary>
    public void SweepExpired()
    {
        var closed = new List<string>();
        lock (_gate) Sweep(closed);
        Raise(closed);
    }

    public const int MaxNameLength = 24;

    /// <summary>Trims, removes control characters and cuts to <see cref="MaxNameLength"/>; empty or missing becomes "Player n" (n = slot + 1).</summary>
    public static string SanitizeName(string name, int slot)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in name ?? string.Empty)
            if (!char.IsControl(c)) sb.Append(c);
        string s = sb.ToString().Trim();
        if (s.Length > MaxNameLength) s = s.Substring(0, MaxNameLength).TrimEnd();
        return s.Length == 0 ? DefaultName(slot) : s;
    }

    private static string DefaultName(int slot) => "Player " + (slot + 1);

    private Result<LobbyTicket> AddMember(Entry entry, string displayName = null)
    {
        int slot = -1;
        for (int i = 0; i < _config.MaxPlayers && i < PlayerId.MaxPlayers; i++)
            if (!entry.Lobby.IsMember(PlayerId.FromSlot(i))) { slot = i; break; }
        var join = slot < 0 ? Result.Failure("mp.lobby.full", "The lobby is full.") : entry.Lobby.Execute(LobbyCommand.Join(PlayerId.FromSlot(slot)), 0);
        if (join.IsFailure)
        {
            if (entry.Lobby.PlayerCount == 0) { _byId.Remove(entry.SessionId); _byCode.Remove(entry.Code); }
            return Result<LobbyTicket>.Failure(join.Error);
        }
        var token = RelayToken.Create();
        entry.Members[token] = slot;
        entry.Names[slot] = SanitizeName(displayName, slot);
        _relay.AddMember(entry.SessionId, slot, token);
        Touch(entry);
        long expires = _time.GetUtcNow().ToUnixTimeSeconds() + _config.Service.LobbyTtlSeconds;
        return Result<LobbyTicket>.Success(new LobbyTicket(entry.SessionId, entry.Code, slot, token.ToString(), expires));
    }

    private bool IsExtraHash(in HandshakeRequest handshake)
    {
        if (_extraHashes == null || handshake.ProductId != _config.ProductHash) return false;
        foreach (var h in _extraHashes(handshake.ProductId) ?? Array.Empty<ulong>())
            if (h == handshake.CatalogHash) return true;
        return false;
    }

    private void Touch(Entry e) => e.LastActivity = _time.GetTimestamp();

    private void Sweep(List<string> closed)
    {
        long now = _time.GetTimestamp();
        long ttl = _config.Service.LobbyTtlSeconds * _time.TimestampFrequency;
        List<Entry> expired = null;
        foreach (var e in _byId.Values)
            if (now - e.LastActivity >= ttl) (expired ??= new List<Entry>()).Add(e);
        if (expired != null) foreach (var e in expired) Close(e, closed);
    }

    private void Close(Entry e, List<string> closed)
    {
        _byId.Remove(e.SessionId);
        _byCode.Remove(e.Code);
        _relay.CloseRoom(e.SessionId);
        closed.Add(e.SessionId);
    }

    private void Raise(List<string> closed)
    {
        foreach (var id in closed) LobbyClosed?.Invoke(id);
    }

    private static Result<T> Fail<T>(string code, string message) => Result<T>.Failure(code, message);
}
