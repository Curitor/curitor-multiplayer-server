using System;

namespace Curitor.Core.Abstractions
{
    /// <summary>Complete generator state so a run can be saved and resumed deterministically.</summary>
    public readonly struct RandomState : IEquatable<RandomState>
    {
        public ulong State { get; }
        public ulong Increment { get; }

        public RandomState(ulong state, ulong increment)
        {
            State = state;
            Increment = increment;
        }

        public bool Equals(RandomState other) => State == other.State && Increment == other.Increment;
        public override bool Equals(object obj) => obj is RandomState other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(State, Increment);
    }

    /// <summary>Seedable random source with serializable state.</summary>
    public interface IRandom
    {
        RandomState State { get; set; }

        uint NextUInt();

        /// <summary>Uniform integer in [minInclusive, maxExclusive).</summary>
        int NextInt(int minInclusive, int maxExclusive);

        /// <summary>Uniform float in [0, 1).</summary>
        float NextFloat();
    }

    /// <summary>PCG-XSH-RR 32-bit generator. Deterministic across platforms, allocation free.</summary>
    public sealed class Pcg32Random : IRandom
    {
        private const ulong Multiplier = 6364136223846793005UL;

        private ulong _state;
        private ulong _increment;

        public Pcg32Random(ulong seed, ulong stream = 54UL)
        {
            _increment = (stream << 1) | 1UL;
            _state = 0UL;
            NextUInt();
            _state = unchecked(_state + seed);
            NextUInt();
        }

        public RandomState State
        {
            get => new RandomState(_state, _increment);
            set
            {
                if ((value.Increment & 1UL) == 0UL) throw new ArgumentException("PCG increment must be odd.", nameof(value));
                _state = value.State;
                _increment = value.Increment;
            }
        }

        public uint NextUInt()
        {
            ulong old = _state;
            _state = unchecked(old * Multiplier + _increment);
            uint xorShifted = (uint)(((old >> 18) ^ old) >> 27);
            int rot = (int)(old >> 59);
            return (xorShifted >> rot) | (xorShifted << ((-rot) & 31));
        }

        public int NextInt(int minInclusive, int maxExclusive)
        {
            if (maxExclusive <= minInclusive) throw new ArgumentOutOfRangeException(nameof(maxExclusive), "maxExclusive must be greater than minInclusive.");
            uint range = unchecked((uint)(maxExclusive - minInclusive));
            // Rejection sampling removes modulo bias.
            uint threshold = unchecked((uint)(-(long)range)) % range;
            uint r;
            do { r = NextUInt(); } while (r < threshold);
            return unchecked((int)(minInclusive + (r % range)));
        }

        public float NextFloat() => (NextUInt() >> 8) * (1.0f / 16777216.0f);
    }
}
