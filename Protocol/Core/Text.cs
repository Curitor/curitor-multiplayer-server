using System;
using System.Globalization;

namespace Curitor.Core.Abstractions
{
    /// <summary>
    /// Key of a shipped text (ADR-0022). A StableId with a module or product prefix as first segment, for example
    /// "farm.item.carrot.name". At least two non-empty segments; a key never carries the text itself.
    /// </summary>
    public readonly struct TextKey : IEquatable<TextKey>
    {
        private readonly string _value;

        public string Value => _value ?? string.Empty;
        public bool IsEmpty => string.IsNullOrEmpty(_value);

        /// <summary>First segment (module or product prefix), empty for the default key.</summary>
        public string Prefix
        {
            get
            {
                if (IsEmpty) return string.Empty;
                int dot = _value.IndexOf('.');
                return _value.Substring(0, dot);
            }
        }

        public TextKey(string value)
        {
            if (!IsValid(value)) throw new ArgumentException("Invalid TextKey '" + value + "'. Use a prefix and a name like 'farm.item.carrot' (lowercase letters, digits, '_', '-', segments separated by single dots, starting with a letter).", nameof(value));
            _value = value;
        }

        public static bool IsValid(string value)
        {
            if (!StableId.IsValid(value)) return false;
            if (value.IndexOf('.') < 0) return false;
            if (value[value.Length - 1] == '.') return false;
            for (int i = 1; i < value.Length; i++)
                if (value[i] == '.' && value[i - 1] == '.') return false;
            return true;
        }

        public static bool TryParse(string value, out TextKey key)
        {
            if (IsValid(value)) { key = new TextKey(value); return true; }
            key = default;
            return false;
        }

        public bool Equals(TextKey other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is TextKey other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value;

        public static bool operator ==(TextKey a, TextKey b) => a.Equals(b);
        public static bool operator !=(TextKey a, TextKey b) => !a.Equals(b);
    }

    /// <summary>
    /// Named placeholder values for a text ({name}, {count}). Value type with room for four pairs, so building and passing it
    /// allocates nothing; numbers are stored as numbers and formatted invariant on read. Immutable: With returns a copy.
    /// </summary>
    public readonly struct TextArgs
    {
        public const int MaxArgs = 4;

        public static readonly TextArgs Empty = default;

        private readonly string _n0, _n1, _n2, _n3;
        private readonly string _t0, _t1, _t2, _t3;
        private readonly long _v0, _v1, _v2, _v3;
        private readonly byte _count;

        public int Count => _count;

        private TextArgs(byte count, string n0, string t0, long v0, string n1, string t1, long v1, string n2, string t2, long v2, string n3, string t3, long v3)
        {
            _count = count;
            _n0 = n0; _t0 = t0; _v0 = v0;
            _n1 = n1; _t1 = t1; _v1 = v1;
            _n2 = n2; _t2 = t2; _v2 = v2;
            _n3 = n3; _t3 = t3; _v3 = v3;
        }

        public TextArgs With(string name, string text) => Put(name, text ?? string.Empty, 0);
        public TextArgs With(string name, long number) => Put(name, null, number);

        private TextArgs Put(string name, string text, long number)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOf('{') >= 0 || name.IndexOf('}') >= 0)
                throw new ArgumentException("Placeholder name must be non-empty and contain no braces.", nameof(name));
            int slot = IndexOf(name);
            if (slot < 0)
            {
                if (_count >= MaxArgs) throw new InvalidOperationException("TextArgs holds at most " + MaxArgs + " values.");
                slot = _count;
            }
            string n0 = _n0, n1 = _n1, n2 = _n2, n3 = _n3, t0 = _t0, t1 = _t1, t2 = _t2, t3 = _t3;
            long v0 = _v0, v1 = _v1, v2 = _v2, v3 = _v3;
            switch (slot)
            {
                case 0: n0 = name; t0 = text; v0 = number; break;
                case 1: n1 = name; t1 = text; v1 = number; break;
                case 2: n2 = name; t2 = text; v2 = number; break;
                default: n3 = name; t3 = text; v3 = number; break;
            }
            byte count = slot >= _count ? (byte)(slot + 1) : _count;
            return new TextArgs(count, n0, t0, v0, n1, t1, v1, n2, t2, v2, n3, t3, v3);
        }

        private int IndexOf(string name)
        {
            if (_count > 0 && string.Equals(_n0, name, StringComparison.Ordinal)) return 0;
            if (_count > 1 && string.Equals(_n1, name, StringComparison.Ordinal)) return 1;
            if (_count > 2 && string.Equals(_n2, name, StringComparison.Ordinal)) return 2;
            if (_count > 3 && string.Equals(_n3, name, StringComparison.Ordinal)) return 3;
            return -1;
        }

        /// <summary>The value as text (numbers formatted invariant). Allocates only for numbers.</summary>
        public bool TryGet(string name, out string text)
        {
            int i = IndexOf(name);
            if (i < 0) { text = null; return false; }
            string t; long v;
            switch (i) { case 0: t = _t0; v = _v0; break; case 1: t = _t1; v = _v1; break; case 2: t = _t2; v = _v2; break; default: t = _t3; v = _v3; break; }
            text = t ?? v.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        /// <summary>The value if it was given as a number (for plural choice and culture-aware formatting by the adapter).</summary>
        public bool TryGetNumber(string name, out long number)
        {
            int i = IndexOf(name);
            number = 0;
            if (i < 0) return false;
            string t; long v;
            switch (i) { case 0: t = _t0; v = _v0; break; case 1: t = _t1; v = _v1; break; case 2: t = _t2; v = _v2; break; default: t = _t3; v = _v3; break; }
            if (t != null) return false;
            number = v;
            return true;
        }
    }

    /// <summary>
    /// The only text port (ADR-0022). Content stores TextKeys, never resolved text; Resolve gives the default text (English) or
    /// the current language and never returns null. Offline adapter: table built from the default texts of the assets.
    /// </summary>
    public interface ITextSource
    {
        /// <summary>Language code of the active table, never empty.</summary>
        string CurrentLanguage { get; }

        event Action LanguageChanged;

        /// <summary>Text of the key; an unknown key returns the key itself (visible, never null).</summary>
        string Resolve(TextKey key);

        /// <summary>Text for keys defined in code: the explicit fallback replaces the key when the key is unknown.</summary>
        string Resolve(TextKey key, string fallback);

        /// <summary>Text with named placeholders filled; unknown placeholders stay visible.</summary>
        string Resolve(TextKey key, in TextArgs args);
    }
}
