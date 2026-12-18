using System;
using System.Collections.Generic;

namespace Curitor.Core.Abstractions
{
    /// <summary>
    /// Where a signal is read: an abstract owner (entity, part or cell object id, zero = none) and a position in whole numbers.
    /// The meaning of the position is the product's; core does not care.
    /// </summary>
    public readonly struct SignalSite : IEquatable<SignalSite>
    {
        public EntityId Owner { get; }
        public int X { get; }
        public int Y { get; }
        public int Z { get; }

        public SignalSite(EntityId owner, int x, int y, int z) { Owner = owner; X = x; Y = y; Z = z; }

        public bool Equals(SignalSite o) => Owner == o.Owner && X == o.X && Y == o.Y && Z == o.Z;
        public override bool Equals(object obj) => obj is SignalSite o && Equals(o);
        public override int GetHashCode() => HashCode.Combine(Owner.Value, X, Y, Z);
    }

    /// <summary>
    /// Port that tells a rule how strong a kind of signal is at a site (light, water, power, rain ...), as an integer level.
    /// 0 means none, the level is never negative, an unknown signal type is level 0. The product adapts its own source
    /// (sun, lamp, pipe, grid, weather). Consumers only read; they never know where the signal comes from.
    /// </summary>
    public interface ISignalSource
    {
        int GetLevel(StableId signalType, in SignalSite site);
    }

    /// <summary>Offline adapter and test source: a plain table of levels per type and site.</summary>
    public sealed class SignalTable : ISignalSource
    {
        private readonly struct Key : IEquatable<Key>
        {
            private readonly StableId _type;
            private readonly SignalSite _site;
            public Key(StableId type, SignalSite site) { _type = type; _site = site; }
            public bool Equals(Key o) => _type == o._type && _site.Equals(o._site);
            public override bool Equals(object obj) => obj is Key o && Equals(o);
            public override int GetHashCode() => HashCode.Combine(_type.GetHashCode(), _site.GetHashCode());
        }

        private readonly Dictionary<Key, int> _levels = new Dictionary<Key, int>();

        public int GetLevel(StableId signalType, in SignalSite site)
        {
            if (signalType.IsEmpty) return 0;
            return _levels.TryGetValue(new Key(signalType, site), out int level) ? level : 0;
        }

        public void Set(StableId signalType, in SignalSite site, int level)
        {
            if (signalType.IsEmpty) throw new ArgumentException("A signal needs a type id.", nameof(signalType));
            if (level < 0) throw new ArgumentOutOfRangeException(nameof(level), "A signal level is 0 or more.");
            var key = new Key(signalType, site);
            if (level == 0) _levels.Remove(key); else _levels[key] = level;
        }

        public void Clear() => _levels.Clear();
    }
}
