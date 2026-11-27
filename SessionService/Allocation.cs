using Curitor.Core.Abstractions;

namespace Curitor.SessionService;

public sealed record AllocationRequest(string SessionId, uint ProductId, string Region);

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
