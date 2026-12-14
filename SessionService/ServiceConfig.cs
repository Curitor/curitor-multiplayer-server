using System.Globalization;
using Curitor.Multiplayer;
using Microsoft.Extensions.Configuration;

namespace Curitor.SessionService;

public sealed class PoolEntry
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 7777;
}

public sealed class ServiceSection
{
    public string BindAddress { get; set; } = "0.0.0.0";
    public int HttpPort { get; set; } = 8080;
    public int RelayPort { get; set; } = 7778;
    /// <summary>Host name or IP that clients use to reach the relay. Set it when the service runs behind a container or NAT mapping.</summary>
    public string RelayPublicHost { get; set; } = "127.0.0.1";
    /// <summary>Port that clients use for the relay; 0 means the bound port.</summary>
    public int RelayPublicPort { get; set; }
    public int ProtocolVersion { get; set; } = 1;
    public int MinProtocolVersion { get; set; } = 1;
    public int JoinCodeLength { get; set; } = 6;
    /// <summary>A lobby and its join code expire after this many seconds without a create, join or leave.</summary>
    public int LobbyTtlSeconds { get; set; } = 1800;
    public int MaxLobbies { get; set; } = 1000;
    public int RelayMaxPacketBytes { get; set; } = 1200;
    public int RelayPacketsPerSecond { get; set; } = 200;
    public int RelayBurstPackets { get; set; } = 60;
    public List<PoolEntry> AllocationPool { get; set; } = new();
    /// <summary>Folder for persistent service data (device token hashes, save slots). Nothing is created in it until a feature that stores data is used. Mount it as a volume in Docker.</summary>
    public string DataFolder { get; set; } = "data";
}

/// <summary>
/// Identity (section "auth"). "off" (default) means no identity routes and no saves. "device-token" is the reference authenticator (no account, a random
/// token per device; the server keeps only its hash). Any other value is the StableId of an IAuthenticator that your own installer registered.
/// </summary>
public sealed class AuthSection
{
    public string Authenticator { get; set; } = "off";
    /// <summary>Lifetime of a device token in seconds; 0 = never expires (device-token only).</summary>
    public double TokenLifetimeSeconds { get; set; }
    /// <summary>Upper limit for POST /devices per client address and minute (device-token only).</summary>
    public int IssuePerMinute { get; set; } = 10;

    public bool Enabled => !string.IsNullOrWhiteSpace(Authenticator) && !string.Equals(Authenticator.Trim(), "off", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Optional online save slots (section "saves"). Off by default: a disabled service answers 404 save.disabled, keeps no state and creates no files. Needs "auth".</summary>
public sealed class SavesSection
{
    public bool Enabled { get; set; }
    /// <summary>Largest payload of one slot in bytes (UTF-8).</summary>
    public int MaxSlotBytes { get; set; } = 262144;
    public int MaxSlotsPerPlayer { get; set; } = 16;
    /// <summary>Writes (PUT) per player and minute.</summary>
    public int WritesPerMinute { get; set; } = 60;
}

/// <summary>Optional lobby chat (section "chat"). Off by default: a disabled chat answers 404 chat.disabled and keeps no state.</summary>
public sealed class ChatSection
{
    public bool Enabled { get; set; }
    public int MaxLength { get; set; } = 200;
    public double MessagesPerSecond { get; set; } = 1.0;
    public int Burst { get; set; } = 5;
    /// <summary>Messages kept per room (ring buffer, memory only).</summary>
    public int BufferSize { get; set; } = 200;
    /// <summary>Upper limit for the waitSeconds of a long poll.</summary>
    public int MaxWaitSeconds { get; set; } = 25;
    /// <summary>Words the reference filter rejects (whole words, case-insensitive).</summary>
    public List<string> BlockedWords { get; set; } = new();
    /// <summary>Quick messages by StableId; replaces the built-in defaults when set.</summary>
    public Dictionary<string, string> QuickMessages { get; set; } = new();
}

/// <summary>
/// Games the service hosts itself (section "games", see <see cref="IGamePlugin"/> and GameHosting.cs). Off by default: with it off nothing is loaded or bound and
/// allocations come from <c>service.allocationPool</c> only. When on, a lobby's allocation for a product with a game plugin starts a room in this process
/// (its own UDP port from portFirst to portLast); other products still use the pool.
/// </summary>
public sealed class GamesSection
{
    public bool Enabled { get; set; }
    /// <summary>Game plugin assemblies to load, as "plugins/&lt;file&gt;.dll" (see <see cref="GamePlugins"/>). Empty: you pass <see cref="IGamePlugin"/>s in code with ServiceHost.StartAsync(games: ...).</summary>
    public List<string> Assemblies { get; set; } = new();
    /// <summary>Address the room sockets bind to.</summary>
    public string BindAddress { get; set; } = "0.0.0.0";
    /// <summary>Host name or IP that clients use to reach a room (what the allocation returns). Set it when the service runs behind a container or NAT mapping.</summary>
    public string PublicHost { get; set; } = "127.0.0.1";
    /// <summary>First UDP port of the room range. 0 lets the system pick a free port for every room (tests); then portLast is ignored.</summary>
    public int PortFirst { get; set; } = 7800;
    public int PortLast { get; set; } = 7899;
    /// <summary>Rooms (running matches) at the same time.</summary>
    public int MaxRooms { get; set; } = 16;
}

/// <summary>
/// Settings as data. Product keys come from the product's MultiplayerProfileAsset export; the "service" section holds hosting settings.
/// Every key can be overridden by an environment variable with the prefix CURITOR_ (nested keys use a double underscore, e.g. CURITOR_service__httpPort).
/// </summary>
public sealed class ServiceConfig
{
    public string ProductId { get; set; } = "my-product";
    /// <summary>Hexadecimal catalog hash (up to 16 digits) shown by the build menu.</summary>
    public string CatalogHash { get; set; } = "0000000000000000";
    public int TickRate { get; set; } = 30;
    public int MaxPlayers { get; set; } = 4;
    public string RegionLabel { get; set; } = "local";
    public string JoinCodePolicy { get; set; } = "required";
    public string AuthMode { get; set; } = "off";
    public ServiceSection Service { get; set; } = new();
    public ChatSection Chat { get; set; } = new();
    public AuthSection Auth { get; set; } = new();
    public SavesSection Saves { get; set; } = new();
    public LeaderboardsSection Leaderboards { get; set; } = new();
    public GamesSection Games { get; set; } = new();

    public uint ProductHash => ProductIds.Hash(ProductId);

    public bool TryParseCatalogHash(out ulong hash) =>
        ulong.TryParse(CatalogHash?.Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out hash);

    public static ServiceConfig Load(string path, IEnumerable<KeyValuePair<string, string>> extra = null)
    {
        var builder = new ConfigurationBuilder();
        if (path != null && File.Exists(path)) builder.AddJsonFile(Path.GetFullPath(path), optional: false);
        builder.AddEnvironmentVariables("CURITOR_");
        if (extra != null) builder.AddInMemoryCollection(extra);
        var cfg = new ServiceConfig();
        builder.Build().Bind(cfg);
        return cfg;
    }

    /// <summary>Returns every problem with the way to fix it; empty when the configuration can run.</summary>
    public List<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ProductId)) errors.Add("productId is empty. Set it to the product id from your MultiplayerProfileAsset export.");
        if (!TryParseCatalogHash(out _)) errors.Add("catalogHash '" + CatalogHash + "' is not a hexadecimal number. Copy the hash shown by the Build Dedicated Server menu into server-config.json.");
        if (MaxPlayers < 1 || MaxPlayers > 16) errors.Add("maxPlayers must be between 1 and 16.");
        if (AuthMode != "off") errors.Add("authMode '" + AuthMode + "' needs an auth add-on that this service does not include. Set authMode to \"off\" or add your own token check in front of the service.");
        if (JoinCodePolicy != "required" && JoinCodePolicy != "open") errors.Add("joinCodePolicy must be \"required\" or \"open\".");
        var s = Service;
        if (s.JoinCodeLength < 4 || s.JoinCodeLength > 12) errors.Add("service.joinCodeLength must be between 4 and 12.");
        if (s.MinProtocolVersion < 0 || s.MinProtocolVersion > s.ProtocolVersion || s.ProtocolVersion > ushort.MaxValue) errors.Add("service.minProtocolVersion must not exceed service.protocolVersion, and both must fit 16 bits.");
        if (s.LobbyTtlSeconds < 1) errors.Add("service.lobbyTtlSeconds must be positive.");
        if (s.RelayMaxPacketBytes < 3 || s.RelayMaxPacketBytes > 65000) errors.Add("service.relayMaxPacketBytes must be between 3 and 65000.");
        if (s.RelayPacketsPerSecond < 1 || s.RelayBurstPackets < 1) errors.Add("service.relayPacketsPerSecond and service.relayBurstPackets must be positive.");
        if (s.MaxLobbies < 1) errors.Add("service.maxLobbies must be positive.");
        var c = Chat ?? new ChatSection();
        var settings = new Curitor.Chat.ChatSettings(c.Enabled, c.MaxLength, c.MessagesPerSecond, c.Burst, c.BufferSize);
        var chatCheck = settings.Validate();
        if (chatCheck.IsFailure) errors.Add(chatCheck.Error.Message.Replace("ChatSettings.", "chat.").Replace("in the chat settings", "in the chat section of server-config.json"));
        if (c.MaxWaitSeconds < 0 || c.MaxWaitSeconds > 120) errors.Add("chat.maxWaitSeconds must be between 0 and 120.");
        foreach (var id in c.QuickMessages.Keys)
            if (!Curitor.Core.Abstractions.StableId.IsValid(id)) errors.Add("chat.quickMessages key '" + id + "' is not a valid id. Use lowercase letters, digits, '.', '_' or '-', starting with a letter.");
        var a = Auth ?? new AuthSection();
        var sv = Saves ?? new SavesSection();
        if (a.Enabled)
        {
            var identity = new Curitor.Identity.IdentitySettings(tokenLifetimeSeconds: a.TokenLifetimeSeconds).Validate();
            if (identity.IsFailure) errors.Add("auth.tokenLifetimeSeconds must be 0 (never expires) up to 315360000.");
            if (a.IssuePerMinute < 1) errors.Add("auth.issuePerMinute must be positive.");
            string id = a.Authenticator.Trim();
            if (!Curitor.Core.Abstractions.StableId.IsValid(id) && !string.Equals(id, "device-token", StringComparison.OrdinalIgnoreCase))
                errors.Add("auth.authenticator '" + a.Authenticator + "' must be \"off\", \"device-token\" or the StableId of your own authenticator.");
        }
        if (sv.Enabled)
        {
            if (!a.Enabled) errors.Add("saves.enabled needs an identity: set auth.authenticator to \"device-token\" (reference) or the id of your own authenticator.");
            if (sv.MaxSlotBytes < 16 || sv.MaxSlotBytes > 16 * 1024 * 1024) errors.Add("saves.maxSlotBytes must be between 16 and 16777216.");
            if (sv.MaxSlotsPerPlayer < 1 || sv.MaxSlotsPerPlayer > 1000) errors.Add("saves.maxSlotsPerPlayer must be between 1 and 1000.");
            if (sv.WritesPerMinute < 1) errors.Add("saves.writesPerMinute must be positive.");
        }
        var lb = Leaderboards ?? new LeaderboardsSection();
        if (lb.Enabled)
        {
            if (!a.Enabled) errors.Add("leaderboards.enabled needs an identity: set auth.authenticator to \"device-token\" (reference) or the id of your own authenticator.");
            if (!Curitor.Core.Abstractions.StableId.IsValid(lb.Verifier ?? "")) errors.Add("leaderboards.verifier must be the rules version (a valid id) of a verifier you register, for example \"mygame.run.v1\".");
            if (string.IsNullOrWhiteSpace(lb.SeedSecret) || lb.SeedSecret.Length < 16) errors.Add("leaderboards.seedSecret needs at least 16 characters. Set it with the environment variable CURITOR_leaderboards__seedSecret.");
            if (lb.Boards == null || lb.Boards.Count == 0) errors.Add("leaderboards.boards is empty. List the board ids your game uses.");
            else foreach (var board in lb.Boards) if (!Curitor.Core.Abstractions.StableId.IsValid(board)) errors.Add("leaderboards.boards entry '" + board + "' is not a valid id. Use lowercase letters, digits, '.', '_' or '-', starting with a letter.");
            if (lb.MaxIntentLogBytes < 16 || lb.MaxIntentLogBytes > 4 * 1024 * 1024) errors.Add("leaderboards.maxIntentLogBytes must be between 16 and 4194304.");
            if (lb.MaxDeckEntries < 1 || lb.MaxDeckEntries > 1000) errors.Add("leaderboards.maxDeckEntries must be between 1 and 1000.");
            if (lb.SubmitsPerMinute < 1) errors.Add("leaderboards.submitsPerMinute must be positive.");
            if (lb.VerifyTimeoutSeconds <= 0 || lb.VerifyTimeoutSeconds > 120) errors.Add("leaderboards.verifyTimeoutSeconds must be above 0 and at most 120.");
            if (lb.MaxConcurrentVerifies < 1 || lb.MaxConcurrentVerifies > 64) errors.Add("leaderboards.maxConcurrentVerifies must be between 1 and 64.");
            if (lb.QueueLimit < 0 || lb.QueueLimit > 10000) errors.Add("leaderboards.queueLimit must be between 0 and 10000.");
            if (lb.MaxEntriesPerPeriod < 1) errors.Add("leaderboards.maxEntriesPerPeriod must be positive.");
        }
        var g = Games ?? new GamesSection();
        if (g.Enabled)
        {
            if (!System.Net.IPAddress.TryParse(g.BindAddress ?? "", out _)) errors.Add("games.bindAddress '" + g.BindAddress + "' is not an IP address. Use 0.0.0.0 for all interfaces.");
            if (string.IsNullOrWhiteSpace(g.PublicHost)) errors.Add("games.publicHost is empty. Set the host name or IP that players use to reach this service.");
            if (g.MaxRooms < 1 || g.MaxRooms > 1000) errors.Add("games.maxRooms must be between 1 and 1000.");
            if (g.PortFirst < 0 || g.PortFirst > 65535) errors.Add("games.portFirst must be 0 (system picks) or a port from 1 to 65535.");
            else if (g.PortFirst > 0)
            {
                if (g.PortLast < g.PortFirst || g.PortLast > 65535) errors.Add("games.portLast must be between games.portFirst and 65535.");
                else if (g.PortLast - g.PortFirst + 1 < g.MaxRooms) errors.Add("games.portFirst..portLast holds " + (g.PortLast - g.PortFirst + 1) + " ports but games.maxRooms is " + g.MaxRooms + ". Widen the range or lower maxRooms.");
            }
        }
        if ((a.Enabled || sv.Enabled || lb.Enabled) && string.IsNullOrWhiteSpace(s.DataFolder)) errors.Add("service.dataFolder is empty. Set a folder (in Docker, the mounted volume, for example /app/data).");
        return errors;
    }
}
