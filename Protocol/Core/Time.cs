using System;

namespace Curitor.Core.Abstractions
{
    /// <summary>Simulation time source. Domain code never reads wall-clock or engine time.</summary>
    public interface IClock
    {
        /// <summary>Fixed simulation steps elapsed since start.</summary>
        long Tick { get; }

        /// <summary>Seconds per simulation step.</summary>
        double TickSeconds { get; }
    }

    /// <summary>Clock advanced explicitly by its owner (simulation loop or test).</summary>
    public sealed class ManualClock : IClock
    {
        public long Tick { get; private set; }
        public double TickSeconds { get; }

        public ManualClock(double tickSeconds)
        {
            if (tickSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(tickSeconds));
            TickSeconds = tickSeconds;
        }

        public void Advance(long ticks = 1)
        {
            if (ticks < 0) throw new ArgumentOutOfRangeException(nameof(ticks));
            Tick += ticks;
        }
    }
}
