using System;
using System.Collections.Generic;
using Curitor.Core.Abstractions;

namespace Curitor.Data
{
    /// <summary>A replaceable rule selected by StableId (targeting, damage formula, wave plan). Implementations must be stateless or deterministic.</summary>
    public interface IStrategy
    {
        StableId Id { get; }
    }

    /// <summary>Strategies of one kind keyed by StableId. Definitions name a strategy by id; the registry resolves it. Iteration is ordered by id.</summary>
    public sealed class StrategyRegistry<T> where T : class, IStrategy
    {
        private readonly Dictionary<StableId, T> _byId = new Dictionary<StableId, T>();
        private readonly List<StableId> _ids = new List<StableId>();

        public int Count => _ids.Count;
        public IReadOnlyList<StableId> Ids => _ids;

        public Result Register(T strategy)
        {
            if (strategy == null) return Result.Failure("strategy.null", "Cannot register a null strategy.");
            StableId id = strategy.Id;
            if (id.IsEmpty) return Result.Failure("strategy.id.empty", "A strategy has an empty id. Give it a StableId such as 'targeting.first'.");
            if (_byId.ContainsKey(id)) return Result.Failure("strategy.id.duplicate", "A strategy with id '" + id + "' is already registered. Use a different id for your implementation.");
            _byId.Add(id, strategy);
            int index = _ids.BinarySearch(id);
            _ids.Insert(~index, id);
            return Result.Success();
        }

        public bool Contains(StableId id) => _byId.ContainsKey(id);

        public bool TryGet(StableId id, out T strategy) => _byId.TryGetValue(id, out strategy);

        public Result<T> Get(StableId id)
        {
            if (_byId.TryGetValue(id, out T s)) return Result<T>.Success(s);
            return Result<T>.Failure("strategy.id.unknown", "No strategy with id '" + id + "'. Registered: " + string.Join(", ", _ids) + ". Register it with an IModuleInstaller.");
        }
    }

    /// <summary>Holds the strategy registries of all kinds. Installers add their strategies here; there is no static registry.</summary>
    public sealed class ModuleRegistry
    {
        private readonly Dictionary<Type, object> _registries = new Dictionary<Type, object>();

        /// <summary>The registry for strategies of kind <typeparamref name="T"/>, created on first use.</summary>
        public StrategyRegistry<T> Strategies<T>() where T : class, IStrategy
        {
            if (_registries.TryGetValue(typeof(T), out object existing)) return (StrategyRegistry<T>)existing;
            var created = new StrategyRegistry<T>();
            _registries.Add(typeof(T), created);
            return created;
        }
    }

    /// <summary>
    /// Registers a module's strategies into a <see cref="ModuleRegistry"/>. A buyer adds a strategy by writing an installer
    /// and passing it to the bootstrap. Install returns a failure instead of throwing.
    /// </summary>
    [ExtensionPoint]
    public interface IModuleInstaller
    {
        Result Install(ModuleRegistry registry);
    }
}
