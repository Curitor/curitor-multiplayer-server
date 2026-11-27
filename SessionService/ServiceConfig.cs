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
        return errors;
    }
}
