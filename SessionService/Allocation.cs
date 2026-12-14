using Curitor.Core.Abstractions;

namespace Curitor.SessionService;

/// <summary>
/// What the host of a lobby asked for. <see cref="Options"/> is optional free text from the host (POST /allocations field "options", at most <see cref="AllocationOptions.MaxLength"/> characters,
/// <c>key=value;key=value</c> by convention, read with <see cref="AllocationOptions.TryGet"/>); the service passes it on untouched to the game plugin, which decides what it means (a track, a mode) and refuses what it does not know.
/// </summary>
public sealed record AllocationRequest(string SessionId, uint ProductId, string Region, string Options)
{
    public AllocationRequest(string sessionId, uint productId, string region) : this(sessionId, productId, region, null) { }
}

/// <summary>Reads the <c>key=value;key=value</c> convention of <see cref="AllocationRequest.Options"/>. Keys and values are trimmed, keys compare case-insensitively, the first of a repeated key wins.</summary>
public static class AllocationOptions
{
    public const int MaxLength = 256;
    public const string ErrorCode = "svc.alloc.options";

    /// <summary>False with the reason when the text is too long or holds control characters.</summary>
    public static bool IsValid(string options, out string problem)
    {
        problem = null;
        if (string.IsNullOrEmpty(options)) return true;
        if (options.Length > MaxLength) { problem = "The allocation options are " + options.Length + " characters long; at most " + MaxLength + " are allowed. Shorten them."; return false; }
        foreach (char c in options)
            if (char.IsControl(c)) { problem = "The allocation options hold a control character. Use plain text like track=track.city.downtown."; return false; }
        return true;
    }

    public static bool TryGet(string options, string key, out string value)
    {
        value = null;
        if (string.IsNullOrEmpty(options) || string.IsNullOrEmpty(key)) return false;
        foreach (string part in options.Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (!string.Equals(part.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase)) continue;
            value = part.Substring(eq + 1).Trim();
            return true;
        }
        return false;
    }
}

public sealed record GameServerAllocation(string AllocationId, string Host, int Port);

/// <summary>
/// Vendor-neutral port to a pool of dedicated game servers. The static pool below ships with the skeleton;
/// an orchestrator, a container host API or a VPS fleet is a different implementation of this interface.
/// </summary>
public interface IGameServerAllocator
{
    Task<Result<GameServerAllocation>> AllocateAsync(AllocationRequest request, CancellationToken cancellation);
    Task<Result> ReleaseAsync(string allocationId, CancellationToken cancellation);
}

/// <summary>Hands out the servers listed in server-config.json one session at a time.</summary>
public sealed class StaticPoolAllocator : IGameServerAllocator
{
    private readonly object _gate = new();
    private readonly List<PoolEntry> _pool;
    private readonly Dictionary<string, int> _inUse = new();

    public StaticPoolAllocator(IEnumerable<PoolEntry> pool) { _pool = pool.ToList(); }

    public int Capacity => _pool.Count;
    public int Active { get { lock (_gate) return _inUse.Count; } }

    public Task<Result<GameServerAllocation>> AllocateAsync(AllocationRequest request, CancellationToken cancellation)
    {
        lock (_gate)
        {
            if (_pool.Count == 0)
                return Task.FromResult(Result<GameServerAllocation>.Failure("svc.alloc.no_pool", "No dedicated game server is configured. Add entries to service.allocationPool in server-config.json."));
            for (int i = 0; i < _pool.Count; i++)
            {
                if (_inUse.ContainsValue(i)) continue;
                string id = "srv-" + i + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                _inUse[id] = i;
                return Task.FromResult(Result<GameServerAllocation>.Success(new GameServerAllocation(id, _pool[i].Host, _pool[i].Port)));
            }
            return Task.FromResult(Result<GameServerAllocation>.Failure("svc.alloc.exhausted", "All " + _pool.Count + " dedicated game servers are in use. Add servers to service.allocationPool or wait for a session to end."));
        }
    }

    public Task<Result> ReleaseAsync(string allocationId, CancellationToken cancellation)
    {
        lock (_gate)
            return Task.FromResult(_inUse.Remove(allocationId) ? Result.Success() : Result.Failure("svc.alloc.unknown", "The allocation id is unknown or already released."));
    }
}
