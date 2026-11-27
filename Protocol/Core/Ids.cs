using System;

namespace Curitor.Core.Abstractions
{
    /// <summary>
    /// Identifies authored content (definitions, levels, items) across saves and network.
    /// Lowercase letters, digits, '.', '_', '-'; must start with a letter. Never an asset reference or class name.
    /// </summary>
    public readonly struct StableId : IEquatable<StableId>, IComparable<StableId>
    {
        private readonly string _value;

        public string Value => _value ?? string.Empty;
        public bool IsEmpty => string.IsNullOrEmpty(_value);

        public StableId(string value)
        {
            if (!IsValid(value)) throw new ArgumentException("Invalid StableId '" + value + "'. Use lowercase letters, digits, '.', '_' or '-', starting with a letter.", nameof(value));
            _value = value;
        }

        public static bool IsValid(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            if (value[0] < 'a' || value[0] > 'z') return false;
            for (int i = 1; i < value.Length; i++)
            {
                char c = value[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        public static bool TryParse(string value, out StableId id)
        {
            if (IsValid(value)) { id = new StableId(value); return true; }
            id = default;
            return false;
        }

        public bool Equals(StableId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is StableId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(StableId other) => string.CompareOrdinal(Value, other.Value);
        public override string ToString() => Value;

        public static bool operator ==(StableId a, StableId b) => a.Equals(b);
        public static bool operator !=(StableId a, StableId b) => !a.Equals(b);
    }

    /// <summary>Identifies a runtime instance within one simulation. Zero means none. Never persisted as content identity.</summary>
    public readonly struct EntityId : IEquatable<EntityId>, IComparable<EntityId>
    {
        public static readonly EntityId None = default;

        public int Value { get; }
        public bool IsNone => Value == 0;

        public EntityId(int value) { Value = value; }

        public bool Equals(EntityId other) => Value == other.Value;
        public override bool Equals(object obj) => obj is EntityId other && Equals(other);
        public override int GetHashCode() => Value;
        public int CompareTo(EntityId other) => Value.CompareTo(other.Value);
        public override string ToString() => "Entity#" + Value;

        public static bool operator ==(EntityId a, EntityId b) => a.Value == b.Value;
        public static bool operator !=(EntityId a, EntityId b) => a.Value != b.Value;
    }

    /// <summary>Identifies who issued an intent (local player slot or remote client). Zero means unset.</summary>
    public readonly struct SenderId : IEquatable<SenderId>
    {
        public static readonly SenderId None = default;

        public int Value { get; }
        public bool IsNone => Value == 0;

        public SenderId(int value) { Value = value; }

        public bool Equals(SenderId other) => Value == other.Value;
        public override bool Equals(object obj) => obj is SenderId other && Equals(other);
        public override int GetHashCode() => Value;
        public override string ToString() => "Sender#" + Value;

        public static bool operator ==(SenderId a, SenderId b) => a.Value == b.Value;
        public static bool operator !=(SenderId a, SenderId b) => a.Value != b.Value;
    }
}
