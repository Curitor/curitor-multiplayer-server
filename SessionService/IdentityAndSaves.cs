using System.Text;
using System.Text.Json;
using Curitor.Core.Abstractions;
using Curitor.Identity;
using Microsoft.AspNetCore.Http;

namespace Curitor.SessionService;

/// <summary>Identity codes of the service itself (the module's own codes are in <see cref="IdentityErrors"/>).</summary>
public static class ServiceAuthErrors
{
    public const string Disabled = "auth.disabled";
    public const string Rate = "auth.rate";
}

/// <summary>Wall clock for the identity module: one tick is a millisecond since the Unix epoch, so token expiry survives restarts.</summary>
internal sealed class WallClock : IClock
{
    private readonly TimeProvider _time;
    public WallClock(TimeProvider time) { _time = time; }
    public long Tick => _time.GetUtcNow().ToUnixTimeMilliseconds();
    public double TickSeconds => 0.001;
}

/// <summary>The identity module reads headers through <see cref="IRequestHeaders"/>; this is the only place that knows ASP.NET.</summary>
internal sealed class RequestHeaders : IRequestHeaders
{
    private readonly IHeaderDictionary _headers;
    public RequestHeaders(IHeaderDictionary headers) { _headers = headers; }
    public bool TryGetHeader(string name, out string value)
    {
        if (_headers.TryGetValue(name, out var v) && v.Count > 0) { value = v.ToString(); return true; }
        value = null;
        return false;
    }
}

/// <summary>Fixed one-minute window per key. Memory is bounded: expired windows are dropped once the table grows.</summary>
internal sealed class MinuteLimiter
{
    private readonly int _perMinute;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, (long Window, int Count)> _windows = new();
    private readonly object _lock = new();

    public MinuteLimiter(int perMinute, TimeProvider time) { _perMinute = perMinute; _time = time; }

    public bool TryAcquire(string key)
    {
        long window = _time.GetUtcNow().ToUnixTimeSeconds() / 60;
        lock (_lock)
        {
            if (_windows.Count > 10000)
                foreach (var stale in _windows.Where(p => p.Value.Window != window).Select(p => p.Key).ToList()) _windows.Remove(stale);
            _windows.TryGetValue(key, out var w);
            if (w.Window != window) w = (window, 0);
            if (w.Count >= _perMinute) { _windows[key] = w; return false; }
            _windows[key] = (window, w.Count + 1);
            return true;
        }
    }
}

/// <summary>Device token store that survives restarts: one JSON file (<c>devices.json</c>) in the data folder with the token hashes only (never a token). Rewritten atomically on every change; fine for the reference scale, replace it behind <see cref="IDeviceTokenStore"/> for more. Nothing is created until the first device.</summary>
public sealed class FileDeviceTokenStore : IDeviceTokenStore
{
    private sealed class Row { public string Player { get; set; } public string Hash { get; set; } public double Issued { get; set; } public double Expires { get; set; } }

    private readonly string _file;
    private readonly Dictionary<string, DeviceRecord> _byHash = new(StringComparer.Ordinal);
    private readonly Dictionary<IdentityId, string> _hashByPlayer = new();
    private readonly object _lock = new();

    public FileDeviceTokenStore(string dataFolder)
    {
        if (string.IsNullOrWhiteSpace(dataFolder)) throw new ArgumentException("The data folder is empty.", nameof(dataFolder));
        _file = Path.Combine(Path.GetFullPath(dataFolder), "devices.json");
        if (!File.Exists(_file)) return;
        List<Row> rows;
        try { rows = JsonSerializer.Deserialize<List<Row>>(File.ReadAllBytes(_file), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new(); }
        catch (JsonException e) { throw new InvalidOperationException("The device file '" + _file + "' is damaged (" + e.Message + "). Restore it from a backup; deleting it makes every issued token invalid.", e); }
        foreach (var r in rows)
        {
            if (!IdentityId.TryParse(r.Player, out var player) || string.IsNullOrEmpty(r.Hash)) continue;
            _byHash[r.Hash] = new DeviceRecord(player, r.Hash, r.Issued, r.Expires);
            _hashByPlayer[player] = r.Hash;
        }
    }

    public int Count { get { lock (_lock) return _byHash.Count; } }

    private void Persist()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file));
        string tmp = _file + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var rows = _byHash.Values.OrderBy(r => r.Player.Value, StringComparer.Ordinal)
                    .Select(r => new Row { Player = r.Player.Value, Hash = r.TokenHash, Issued = r.IssuedSeconds, Expires = r.ExpiresSeconds }).ToList();
                JsonSerializer.Serialize(fs, rows, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                fs.Flush(true);
            }
            File.Move(tmp, _file, overwrite: true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    public ValueTask<bool> TryAddAsync(DeviceRecord record, CancellationToken cancellationToken = default)
    {
        if (record.Player.IsEmpty || string.IsNullOrEmpty(record.TokenHash)) return new ValueTask<bool>(false);
        lock (_lock)
        {
            if (_byHash.ContainsKey(record.TokenHash) || _hashByPlayer.ContainsKey(record.Player)) return new ValueTask<bool>(false);
            _byHash.Add(record.TokenHash, record);
            _hashByPlayer.Add(record.Player, record.TokenHash);
            try { Persist(); }
            catch (Exception) { _byHash.Remove(record.TokenHash); _hashByPlayer.Remove(record.Player); throw; }
            return new ValueTask<bool>(true);
        }
    }

    public ValueTask<DeviceRecord?> FindByHashAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        lock (_lock)
            return new ValueTask<DeviceRecord?>(tokenHash != null && _byHash.TryGetValue(tokenHash, out var r) ? r : (DeviceRecord?)null);
    }

    public ValueTask<bool> RemoveAsync(IdentityId player, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_hashByPlayer.TryGetValue(player, out var hash)) return new ValueTask<bool>(false);
            var record = _byHash[hash];
            _hashByPlayer.Remove(player);
            _byHash.Remove(hash);
            try { Persist(); }
            catch (Exception) { _byHash[hash] = record; _hashByPlayer[player] = hash; throw; }
            return new ValueTask<bool>(true);
        }
    }
}

/// <summary>
/// The identity routes (<c>POST /devices</c>, <c>DELETE /devices/me</c>) and the authentication every protected route uses. Services get a
/// <see cref="IdentityId"/> from the configured <see cref="IAuthenticator"/>; they never see a token.
/// </summary>
public sealed class IdentityService
{
    private readonly AuthSection _config;
    private readonly IAuthenticator _authenticator;
    private readonly DeviceTokenAuthenticator _devices;
    private readonly ISaveBackend _saves;
    private readonly ServiceMetrics _metrics;
    private readonly MinuteLimiter _issueLimit;

    public bool Enabled => _authenticator != null;

    internal IdentityService(AuthSection config, IAuthenticator authenticator, ISaveBackend saves, ServiceMetrics metrics, TimeProvider time)
    {
        _config = config;
        _authenticator = authenticator;
        _devices = authenticator as DeviceTokenAuthenticator;
        _saves = saves;
        _metrics = metrics;
        _issueLimit = new MinuteLimiter(Math.Max(1, config.IssuePerMinute), time);
    }

    public static Error DisabledError() =>
        new Error(ServiceAuthErrors.Disabled, "Identity is off. Set \"auth\": { \"authenticator\": \"device-token\" } in server-config.json (or the id of your own authenticator) and restart.");

    /// <summary>The player behind the request's Authorization header, or the identity module's failure (same answer for unknown and wrong tokens).</summary>
    public async Task<Result<IdentityId>> AuthenticateAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (_authenticator == null) return Result<IdentityId>.Failure(DisabledError());
        return await _authenticator.AuthenticateAsync(new RequestHeaders(request.Headers), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>POST /devices: issues a token. Only with the device-token reference authenticator.</summary>
    public async Task<Result<DeviceIssue>> IssueAsync(string clientKey, CancellationToken cancellationToken)
    {
        if (_authenticator == null) return Result<DeviceIssue>.Failure(DisabledError());
        if (_devices == null)
            return Result<DeviceIssue>.Failure(ServiceAuthErrors.Disabled, "This service uses your own authenticator ('" + _config.Authenticator + "'); tokens are issued by your auth system, not by POST /devices.");
        if (!_issueLimit.TryAcquire(clientKey))
            return Result<DeviceIssue>.Failure(ServiceAuthErrors.Rate, "Too many devices were requested from this address. Wait a minute (auth.issuePerMinute).");
        var issue = await _devices.IssueAsync(cancellationToken).ConfigureAwait(false);
        if (issue.IsSuccess) _metrics.DeviceIssued();
        return issue;
    }

    /// <summary>DELETE /devices/me: removes all saves of the player and, with the reference authenticator, the device. Saves go first; if that fails the device stays so the call can be repeated.</summary>
    public async Task<Result> DeleteMeAsync(IdentityId player, CancellationToken cancellationToken)
    {
        var saves = await _saves.DeletePlayerAsync(player, cancellationToken).ConfigureAwait(false);
        if (saves.IsFailure) return saves;
        if (_devices != null)
        {
            try { await _devices.DeleteDeviceAsync(player, cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return Result.Failure(IdentityErrors.Unavailable, "The device store failed (" + e.GetType().Name + "). Check the data folder and repeat the call.");
            }
        }
        return Result.Success();
    }
}

/// <summary>The save routes' logic: validates the envelope for shape and size only, never looks into the payload, and works on a IdentityId.</summary>
public sealed class SaveService
{
    private readonly SavesSection _config;
    private readonly ISaveBackend _backend;
    private readonly ServiceMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly MinuteLimiter _writes;

    public bool Enabled => _config.Enabled;
    public int MaxBodyBytes => _config.MaxSlotBytes * 2 + 1024;

    internal SaveService(SavesSection config, ISaveBackend backend, ServiceMetrics metrics, TimeProvider time)
    {
        _config = config;
        _backend = backend;
        _metrics = metrics;
        _time = time;
        _writes = new MinuteLimiter(Math.Max(1, config.WritesPerMinute), time);
    }

    public static Error DisabledError() =>
        new Error(SaveServiceErrors.Disabled, "Online saves are off. Set \"saves\": { \"enabled\": true } (and \"auth\") in server-config.json and restart.");

    private static Error SlotError() =>
        new Error(SaveServiceErrors.SlotInvalid, "The slot name is not valid. Use 1 to " + SaveSlotName.MaxLength + " characters: lowercase letters, digits, '.', '_' and '-', starting with a letter, without '..'.");

    public ValueTask<Result<IReadOnlyList<SaveSlotInfo>>> ListAsync(IdentityId player, CancellationToken ct) => _backend.ListAsync(player, ct);

    public ValueTask<Result<StoredSave>> GetAsync(IdentityId player, string slot, CancellationToken ct) =>
        SaveSlotName.IsValid(slot) ? _backend.ReadAsync(player, slot, ct) : new ValueTask<Result<StoredSave>>(Result<StoredSave>.Failure(SlotError()));

    public async ValueTask<Result<bool>> DeleteAsync(IdentityId player, string slot, CancellationToken ct) =>
        SaveSlotName.IsValid(slot) ? await _backend.DeleteAsync(player, slot, ct).ConfigureAwait(false) : Result<bool>.Failure(SlotError());

    /// <summary>Parses an If-Match value: absent = 0 (the slot must not exist yet); a quoted or bare non-negative integer otherwise.</summary>
    public static Result<long> ParseRevision(string ifMatch)
    {
        if (string.IsNullOrWhiteSpace(ifMatch)) return Result<long>.Success(0);
        string v = ifMatch.Trim().Trim('"');
        return long.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long r)
            ? Result<long>.Success(r)
            : Result<long>.Failure(SaveServiceErrors.RevisionInvalid, "If-Match must be the revision you last read, a whole number (0 for a first write).");
    }

    public async ValueTask<Result<long>> PutAsync(IdentityId player, string slot, long expectedRevision, byte[] body, bool bodyTooLarge, CancellationToken ct)
    {
        var r = await PutCoreAsync(player, slot, expectedRevision, body, bodyTooLarge, ct).ConfigureAwait(false);
        if (r.IsSuccess) _metrics.SaveWritten(); else _metrics.SaveRejected();
        return r;
    }

    private async ValueTask<Result<long>> PutCoreAsync(IdentityId player, string slot, long expectedRevision, byte[] body, bool bodyTooLarge, CancellationToken ct)
    {
        if (!SaveSlotName.IsValid(slot)) return Result<long>.Failure(SlotError());
        if (!_writes.TryAcquire(player.Value))
            return Result<long>.Failure(SaveServiceErrors.Rate, "Too many writes. Wait a moment (saves.writesPerMinute is " + _config.WritesPerMinute + " per player).");
        var tooLarge = Result<long>.Failure(SaveServiceErrors.TooLarge, "The save is larger than saves.maxSlotBytes (" + _config.MaxSlotBytes + " bytes). Send less data or raise the limit.");
        if (bodyTooLarge) return tooLarge;
        SaveDocument document;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new FormatException();
            int version = root.GetProperty("schemaVersion").GetInt32();
            if (version < 1) throw new FormatException();
            var payloadElement = root.GetProperty("payload");
            if (payloadElement.ValueKind != JsonValueKind.String) throw new FormatException();
            string payload = payloadElement.GetString();
            long savedAt = 0;
            if (root.TryGetProperty("savedAtUnixMs", out var at) && at.ValueKind == JsonValueKind.Number) savedAt = at.GetInt64();
            if (savedAt <= 0) savedAt = _time.GetUtcNow().ToUnixTimeMilliseconds();
            if (Encoding.UTF8.GetByteCount(payload) > _config.MaxSlotBytes) return tooLarge;
            document = new SaveDocument(version, payload, savedAt);
        }
        catch (Exception e) when (e is JsonException || e is KeyNotFoundException || e is InvalidOperationException || e is FormatException)
        {
            return Result<long>.Failure(SaveErrors.PayloadInvalid, "The body must be JSON like {\"schemaVersion\":1,\"payload\":\"...\",\"savedAtUnixMs\":0}: schemaVersion a whole number from 1, payload a string.");
        }
        return await _backend.WriteAsync(player, slot, document, expectedRevision, _config.MaxSlotsPerPlayer, ct).ConfigureAwait(false);
    }
}
