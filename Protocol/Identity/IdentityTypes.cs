using System;
using Curitor.Core.Abstractions;

namespace Curitor.Identity
{
    /// <summary>Stable failure codes of the identity module. Messages carry the fix hint and never contain a credential value.</summary>
    public static class IdentityErrors
    {
        public const string Missing = "auth.missing";
        public const string Invalid = "auth.invalid";
        public const string Expired = "auth.expired";
        public const string Unavailable = "auth.unavailable";

        public static Error MissingError(string hint = "Send the credential, for example the header 'Authorization: Bearer <token>'.") =>
            new Error(Missing, "No credential was supplied. " + hint);

        /// <summary>The same answer for an unknown and a wrong credential, so a caller learns nothing about which tokens exist.</summary>
        public static Error InvalidError() =>
            new Error(Invalid, "The credential is not valid. Request a new one or sign in again.");

        public static Error ExpiredError() =>
            new Error(Expired, "The credential has expired. Refresh it or sign in again.");

        public static Error UnavailableError(string what) =>
            new Error(Unavailable, "Authentication is not available right now (" + what + "). Try again later or check the server's identity store.");
    }

    /// <summary>
    /// Stable, opaque id of a player. 1 to <see cref="MaxLength"/> characters out of letters, digits and <c>- _ . :</c>.
    /// Services key their data on it and never on a token. Case-sensitive.
    /// </summary>
    public readonly struct IdentityId : IEquatable<IdentityId>
    {
        public const int MaxLength = 64;

        private readonly string _value;

        public string Value => _value ?? string.Empty;
        public bool IsEmpty => string.IsNullOrEmpty(_value);

        public IdentityId(string value)
        {
            if (!IsValid(value)) throw new ArgumentException("Invalid player id. Use 1 to " + MaxLength + " characters out of letters, digits and '-', '_', '.', ':'.", nameof(value));
            _value = value;
        }

        public static bool IsValid(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxLength) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.' || c == ':';
                if (!ok) return false;
            }
            return true;
        }

        public static bool TryParse(string value, out IdentityId id)
        {
            if (IsValid(value)) { id = new IdentityId(value); return true; }
            id = default;
            return false;
        }

        public bool Equals(IdentityId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is IdentityId other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
        public override string ToString() => Value;
        public static bool operator ==(IdentityId a, IdentityId b) => a.Equals(b);
        public static bool operator !=(IdentityId a, IdentityId b) => !a.Equals(b);
    }

    /// <summary>
    /// What a client presents: a scheme (<c>Bearer</c>) and a value (the token). The value is a secret:
    /// <see cref="ToString"/> and every error message show the scheme only. Use <see cref="ToHeaderValue"/> to build the header.
    /// </summary>
    public readonly struct IdentityCredential : IEquatable<IdentityCredential>
    {
        public const string BearerScheme = "Bearer";
        public const string AuthorizationHeader = "Authorization";
        public const int MaxValueLength = 4096;

        public string Scheme { get; }
        public string Value { get; }

        public bool IsEmpty => string.IsNullOrEmpty(Value);

        public IdentityCredential(string scheme, string value)
        {
            Scheme = scheme ?? string.Empty;
            Value = value ?? string.Empty;
        }

        public static IdentityCredential Bearer(string token) => new IdentityCredential(BearerScheme, token);

        /// <summary>The value for the <c>Authorization</c> header, for example <c>Bearer abc</c>. Contains the secret; never log it.</summary>
        public string ToHeaderValue() => Scheme + " " + Value;

        /// <summary>
        /// Parses an <c>Authorization</c> header value. Null or blank gives <c>auth.missing</c>; a value that is not
        /// "scheme space value" gives <c>auth.invalid</c>.
        /// </summary>
        public static Result<IdentityCredential> ParseHeaderValue(string header)
        {
            if (string.IsNullOrWhiteSpace(header)) return Result<IdentityCredential>.Failure(IdentityErrors.MissingError());
            string trimmed = header.Trim();
            int space = trimmed.IndexOf(' ');
            if (space <= 0 || space == trimmed.Length - 1) return Result<IdentityCredential>.Failure(IdentityErrors.InvalidError());
            string value = trimmed.Substring(space + 1).Trim();
            if (value.Length == 0 || value.Length > MaxValueLength) return Result<IdentityCredential>.Failure(IdentityErrors.InvalidError());
            return Result<IdentityCredential>.Success(new IdentityCredential(trimmed.Substring(0, space), value));
        }

        /// <summary>Reads the credential from request headers (no ASP.NET types: the server adapts its request to <see cref="IRequestHeaders"/>).</summary>
        public static Result<IdentityCredential> FromHeaders(IRequestHeaders headers)
        {
            if (headers == null) return Result<IdentityCredential>.Failure(IdentityErrors.MissingError());
            return headers.TryGetHeader(AuthorizationHeader, out string value)
                ? ParseHeaderValue(value)
                : Result<IdentityCredential>.Failure(IdentityErrors.MissingError());
        }

        public bool Equals(IdentityCredential other) =>
            string.Equals(Scheme, other.Scheme, StringComparison.Ordinal) && string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is IdentityCredential other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value ?? string.Empty);
        public override string ToString() => Scheme + " <redacted>";
        public static bool operator ==(IdentityCredential a, IdentityCredential b) => a.Equals(b);
        public static bool operator !=(IdentityCredential a, IdentityCredential b) => !a.Equals(b);
    }

    /// <summary>Read access to request headers without a web framework type. The server's HTTP layer implements it over its request.</summary>
    public interface IRequestHeaders
    {
        /// <summary>True when the header exists. Name lookup is case-insensitive.</summary>
        bool TryGetHeader(string name, out string value);
    }
}
