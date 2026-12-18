using System;
using System.Collections.Generic;

namespace Curitor.Core.Abstractions
{
    /// <summary>Coarse part of the day. Integer step function, no float and no sun position.</summary>
    public enum DayPhase
    {
        Day = 0,
        Dusk = 1,
        Night = 2,
    }

    /// <summary>One step of the day table: from this permille of the day (0..999) the phase holds until the next step.</summary>
    public readonly struct DayPhaseStep
    {
        public int StartPermille { get; }
        public DayPhase Phase { get; }
        public DayPhaseStep(int startPermille, DayPhase phase) { StartPermille = startPermille; Phase = phase; }
    }

    /// <summary>Day, dusk and night as data: steps over the permille of the day. The first step starts at 0, steps ascend strictly.</summary>
    public sealed class DayPhaseTable
    {
        private readonly DayPhaseStep[] _steps;
        public int Count => _steps.Length;
        public DayPhaseStep this[int index] => _steps[index];

        public DayPhaseTable(IReadOnlyList<DayPhaseStep> steps)
        {
            if (steps == null || steps.Count == 0) throw new ArgumentException("A day phase table needs at least one step.", nameof(steps));
            _steps = new DayPhaseStep[steps.Count];
            for (int i = 0; i < steps.Count; i++)
            {
                var s = steps[i];
                if (s.StartPermille < 0 || s.StartPermille > 999) throw new ArgumentException("Step start must be 0 to 999 permille.", nameof(steps));
                if (i == 0 && s.StartPermille != 0) throw new ArgumentException("The first step must start at 0 permille.", nameof(steps));
                if (i > 0 && s.StartPermille <= steps[i - 1].StartPermille) throw new ArgumentException("Steps must ascend strictly.", nameof(steps));
                _steps[i] = s;
            }
        }

        public DayPhase PhaseAtPermille(int permille)
        {
            DayPhase phase = _steps[0].Phase;
            for (int i = 0; i < _steps.Length; i++)
            {
                if (_steps[i].StartPermille > permille) break;
                phase = _steps[i].Phase;
            }
            return phase;
        }
    }

    /// <summary>
    /// Clock of the simulated world in whole ticks, with day length and day phase from data. Owner of the interface is core;
    /// the cycle data comes from world, the mood from atmosphere. Domain code reads it, only the simulation owner advances it.
    /// </summary>
    public interface IWorldClock
    {
        /// <summary>Current tick of the world.</summary>
        long Tick { get; }

        /// <summary>Ticks in one day, at least 1000.</summary>
        int TicksPerDay { get; }

        /// <summary>Phase at any tick (not only now), so a long interval can be evaluated exactly.</summary>
        DayPhase PhaseAt(long tick);

        /// <summary>First tick after the given one at which the phase differs, or long.MaxValue if it never changes.</summary>
        long NextPhaseChangeAfter(long tick);
    }

    /// <summary>World clock advanced by its owner (simulation loop, sleeping or a test).</summary>
    public sealed class ManualWorldClock : IWorldClock
    {
        private readonly DayPhaseTable _table;

        public long Tick { get; private set; }
        public int TicksPerDay { get; }

        public ManualWorldClock(int ticksPerDay, DayPhaseTable table)
        {
            if (ticksPerDay < 1000) throw new ArgumentOutOfRangeException(nameof(ticksPerDay), "A day needs at least 1000 ticks to resolve permille steps.");
            _table = table ?? throw new ArgumentNullException(nameof(table));
            TicksPerDay = ticksPerDay;
        }

        public void Advance(long ticks = 1)
        {
            if (ticks < 0) throw new ArgumentOutOfRangeException(nameof(ticks));
            Tick += ticks;
        }

        /// <summary>Sleeping: jumps the clock forward to the tick. A tick in the past changes nothing, the clock never runs back.</summary>
        public void SleepUntil(long tick)
        {
            if (tick > Tick) Tick = tick;
        }

        public long DayAt(long tick) => CheckTick(tick) / TicksPerDay;
        public int TickOfDay(long tick) => (int)(CheckTick(tick) % TicksPerDay);

        public DayPhase PhaseAt(long tick)
        {
            int tickOfDay = TickOfDay(tick);
            return _table.PhaseAtPermille((int)((long)tickOfDay * 1000 / TicksPerDay));
        }

        public long NextPhaseChangeAfter(long tick)
        {
            CheckTick(tick);
            DayPhase now = PhaseAt(tick);
            long dayStart = tick - tick % TicksPerDay;
            // look at the rest of this day and the whole next day; steps of the same phase do not count as a change
            for (int d = 0; d < 2; d++)
            {
                for (int i = 0; i < _table.Count; i++)
                {
                    long boundary = dayStart + d * (long)TicksPerDay + BoundaryTick(_table[i].StartPermille);
                    if (boundary > tick && _table[i].Phase != now) return boundary;
                }
            }
            return long.MaxValue;
        }

        // first tick of the day whose permille (floor) reaches the step start: ceil(permille * ticksPerDay / 1000)
        private long BoundaryTick(int permille) => ((long)permille * TicksPerDay + 999) / 1000;

        private static long CheckTick(long tick)
        {
            if (tick < 0) throw new ArgumentOutOfRangeException(nameof(tick), "World ticks are not negative.");
            return tick;
        }
    }
}
