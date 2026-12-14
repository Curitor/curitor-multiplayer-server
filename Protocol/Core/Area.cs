using System;
using System.Collections.Generic;

namespace Curitor.Core.Abstractions
{
    /// <summary>
    /// The area the player's view is in (a room, a corridor, a clearing). Products report it to an <see cref="AreaTracker"/>; atmosphere, ambience and
    /// weather each listen on their own and blend on their own, none depends on another. The parts come from the world's regions and zone classes.
    /// </summary>
    public readonly struct AreaInfo : IEquatable<AreaInfo>
    {
        public static readonly AreaInfo None = default;

        private readonly string _id;
        private readonly string _class;
        private readonly string _mood;

        /// <summary>Id of the region; empty = no area.</summary>
        public string Id => _id ?? string.Empty;

        /// <summary>Id of the region's zone class (for example <c>hall</c>); listeners map it to their own data (an ambience, a weather). Empty = none.</summary>
        public string Class => _class ?? string.Empty;

        /// <summary>Id of the mood profile the zone class names; empty = the world's own look.</summary>
        public string Mood => _mood ?? string.Empty;

        public bool IsNone => string.IsNullOrEmpty(_id);

        public AreaInfo(string id, string areaClass, string mood)
        {
            _id = id ?? string.Empty;
            _class = areaClass ?? string.Empty;
            _mood = mood ?? string.Empty;
        }

        public bool Equals(AreaInfo other) =>
            string.Equals(Id, other.Id, StringComparison.Ordinal) && string.Equals(Class, other.Class, StringComparison.Ordinal) && string.Equals(Mood, other.Mood, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is AreaInfo other && Equals(other);
        public override int GetHashCode() => Id.GetHashCode();
        public override string ToString() => IsNone ? "(no area)" : Id + " [" + Class + "]";

        public static bool operator ==(AreaInfo a, AreaInfo b) => a.Equals(b);
        public static bool operator !=(AreaInfo a, AreaInfo b) => !a.Equals(b);
    }

    /// <summary>Hears when the player's area changes. Each listener blends its own part (light, sound, weather); it never waits for another listener.</summary>
    public interface IAreaListener
    {
        void OnAreaChanged(AreaInfo previous, AreaInfo current);
    }

    /// <summary>
    /// Holds the current area and tells listeners when it changes. The product reports the area every frame or on each move; reporting the same area
    /// again is no change and allocates nothing. A listener added later gets the current area at once, so scene order does not matter.
    /// </summary>
    public sealed class AreaTracker
    {
        private readonly List<IAreaListener> _listeners = new List<IAreaListener>();

        public AreaInfo Current { get; private set; }

        public void Add(IAreaListener listener)
        {
            if (listener == null) throw new ArgumentNullException(nameof(listener));
            if (_listeners.Contains(listener)) return;
            _listeners.Add(listener);
            if (!Current.IsNone) listener.OnAreaChanged(AreaInfo.None, Current);
        }

        public void Remove(IAreaListener listener) => _listeners.Remove(listener);

        /// <summary>Sets the current area; returns true when it changed and the listeners were told.</summary>
        public bool Report(AreaInfo area)
        {
            if (area == Current) return false;
            AreaInfo previous = Current;
            Current = area;
            // Backwards, so a listener that removes itself while notified does not skip the next one.
            for (int i = _listeners.Count - 1; i >= 0; i--)
            {
                if (i >= _listeners.Count) continue;
                _listeners[i].OnAreaChanged(previous, area);
            }
            return true;
        }
    }
}
