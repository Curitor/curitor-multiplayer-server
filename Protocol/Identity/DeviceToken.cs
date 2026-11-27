using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Curitor.Core.Abstractions;
using Curitor.Data;

namespace Curitor.Identity
{
    /// <summary>What the server keeps for one device: the player, the SHA-256 hash of its token (never the token) and the expiry in clock seconds (0 = never).</summary>
    public readonly struct DeviceRecord
    {
        public IdentityId Player { get; }
        public string TokenHash { get; }
        public double IssuedSeconds { get; }
        public double ExpiresSeconds { get; }

        public DeviceRecord(IdentityId player, string tokenHash, double issuedSeconds, double expiresSeconds)
        {
            Player = player;
            TokenHash = tokenHash ?? string.Empty;
            IssuedSeconds = issuedSeconds;
            ExpiresSeconds = expiresSeconds;
        }
    }

    /// <summary>Server-side storage of device records. A buyer implements it over a file or database. Lookup is by hash only.</summary>
    [ExtensionPoint("0.1")]
    public interface IDeviceTokenStore
    {
        int Count { get; }

        /// <summary>Adds the record. False when the hash or the player already exists (nothing changes). Must be safe for concurrent calls.</summary>
        ValueTask<bool> TryAddAsync(DeviceRecord record, CancellationToken cancellationToken = default);

        /// <summary>The record with this token hash, or null when there is none.</summary>
        ValueTask<DeviceRecord?> FindByHashAsync(string tokenHash, CancellationToken cancellationToken = default);

        /// <summary>Removes the device of the player. True when one existed. This is the whole "delete my device" operation: the identity is gone.</summary>
        ValueTask<bool> RemoveAsync(IdentityId player, CancellationToken cancellationToken = default);
    }

    /// <summary>In-memory store (tests, demos, single-process servers). Thread safe; completes synchronously.</summary>
    public sealed class InMemoryDeviceTokenStore : IDeviceTokenStore
    {
        private readonly Dictionary<string, DeviceRecord> _byHash = new Dictionary<string, DeviceRecord>(StringComparer.Ordinal);
        private readonly Dictionary<IdentityId, string> _hashByPlayer = new Dictionary<IdentityId, string>();

        private readonly object _lock = new object();

        public int Count { get { lock (_lock) return _byHash.Count; } }

        public ValueTask<bool> TryAddAsync(DeviceRecord record, CancellationToken cancellationToken = default)
        {
            if (record.Player.IsEmpty || string.IsNullOrEmpty(record.TokenHash)) return new ValueTask<bool>(false);
            lock (_lock)
            {
                if (_byHash.ContainsKey(record.TokenHash) || _hashByPlayer.ContainsKey(record.Player)) return new ValueTask<bool>(false);
                _byHash.Add(record.TokenHash, record);
                _hashByPlayer.Add(record.Player, record.TokenHash);
                return new ValueTask<bool>(true);
            }
        }

        public ValueTask<DeviceRecord?> FindByHashAsync(string tokenHash, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (tokenHash != null && _byHash.TryGetValue(tokenHash, out DeviceRecord record)) return new ValueTask<DeviceRecord?>(record);
                return new ValueTask<DeviceRecord?>((DeviceRecord?)null);
            }
        }

        public ValueTask<bool> RemoveAsync(IdentityId player, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (!_hashByPlayer.TryGetValue(player, out string hash)) return new ValueTask<bool>(false);
                _hashByPlayer.Remove(player);
                _byHash.Remove(hash);
                return new ValueTask<bool>(true);
            }
        }
    }

    /// <summary>A freshly issued device: the id and the credential. The token exists only here; the server keeps its hash. Hand it to the client once.</summary>
    public readonly struct DeviceIssue
    {
        public IdentityId Player { get; }
        public IdentityCredential Credential { get; }

        public DeviceIssue(IdentityId player, IdentityCredential credential)
        {
            Player = player;
            Credential = credential;
        }

        public override string ToString() => Player + " (" + Credential + ")";
    }

    /// <summary>
    /// Reference authenticator <c>device-token</c>: <see cref="Issue"/> creates a random 256-bit token and a new player; only the SHA-256 hash is
    /// stored. Authentication hashes the presented token and compares in constant time; an unknown and a wrong token take the same path and answer
    /// <c>auth.invalid</c>. No password and no personal data. A lost token means the identity is lost.
    /// </summary>
    public sealed class DeviceTokenAuthenticator : IAuthenticator
    {
        public const int TokenBytes = 32;
        public const string PlayerPrefix = "dev-";

        private static readonly string DummyHash = Hash("curitor.identity.dummy");

        private readonly IDeviceTokenStore _store;
        private readonly IRandom _random;
        private readonly IClock _clock;
        private readonly double _lifetimeSeconds;
        private readonly object _lock = new object();

        public StableId Id { get; }

        /// <param name="random">Entropy source. Production must pass a cryptographically secure one such as <see cref="SecureRandom"/>; a seeded PCG makes tokens guessable.</param>
        /// <param name="lifetimeSeconds">0 = tokens never expire.</param>
        public DeviceTokenAuthenticator(IDeviceTokenStore store, IRandom random, IClock clock, double lifetimeSeconds = 0, StableId id = default)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _random = random ?? throw new ArgumentNullException(nameof(random));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            if (double.IsNaN(lifetimeSeconds) || lifetimeSeconds < 0) throw new ArgumentOutOfRangeException(nameof(lifetimeSeconds), "Must be 0 (never expires) or above.");
            _lifetimeSeconds = lifetimeSeconds;
            Id = id.IsEmpty ? IdentitySettings.DefaultAuthenticatorId : id;
        }

        private double NowSeconds => _clock.Tick * _clock.TickSeconds;

        /// <summary>Creates a device: new token, new player. Fails with <c>auth.unavailable</c> when the store refuses or throws.</summary>
        public async ValueTask<Result<DeviceIssue>> IssueAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    string token;
                    IdentityId player;
                    lock (_lock)
                    {
                        token = NewToken();
                        player = new IdentityId(PlayerPrefix + NewHex(16));
                    }
                    double now = NowSeconds;
                    double expires = _lifetimeSeconds > 0 ? now + _lifetimeSeconds : 0;
                    if (await _store.TryAddAsync(new DeviceRecord(player, Hash(token), now, expires), cancellationToken).ConfigureAwait(false))
                        return Result<DeviceIssue>.Success(new DeviceIssue(player, IdentityCredential.Bearer(token)));
                }
                return Result<DeviceIssue>.Failure(IdentityErrors.UnavailableError("could not create a unique device"));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Result<DeviceIssue>.Failure(IdentityErrors.UnavailableError("the device store failed"));
            }
        }

        /// <summary>Deletes the device of the player: its token stops working at once. True when a device existed.</summary>
        public ValueTask<bool> DeleteDeviceAsync(IdentityId player, CancellationToken cancellationToken = default) =>
            _store.RemoveAsync(player, cancellationToken);

        public async Task<Result<IdentityId>> AuthenticateAsync(IdentityCredential credential, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await AuthenticateCoreAsync(credential, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask<Result<IdentityId>> AuthenticateCoreAsync(IdentityCredential credential, CancellationToken cancellationToken)
        {
            if (credential.IsEmpty) return Result<IdentityId>.Failure(IdentityErrors.MissingError());
            bool shapeOk = string.Equals(credential.Scheme, IdentityCredential.BearerScheme, StringComparison.OrdinalIgnoreCase)
                           && credential.Value.Length <= IdentityCredential.MaxValueLength;
            // A wrong scheme or an oversize value takes the same hashing path with a stand-in value, so timing does not separate the cases.
            string hash = Hash(shapeOk ? credential.Value : "curitor.identity.invalid");
            DeviceRecord? found;
            try
            {
                found = await _store.FindByHashAsync(hash, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Result<IdentityId>.Failure(IdentityErrors.UnavailableError("the device store failed"));
            }
            DeviceRecord record = found ?? default;
            bool equal = ConstantTimeEquals(hash, found.HasValue ? record.TokenHash : DummyHash);
            if (!shapeOk || !found.HasValue || !equal) return Result<IdentityId>.Failure(IdentityErrors.InvalidError());
            if (record.ExpiresSeconds > 0 && NowSeconds >= record.ExpiresSeconds) return Result<IdentityId>.Failure(IdentityErrors.ExpiredError());
            return Result<IdentityId>.Success(record.Player);
        }

        private string NewToken()
        {
            var bytes = new byte[TokenBytes];
            FillBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private string NewHex(int byteCount)
        {
            var bytes = new byte[byteCount];
            FillBytes(bytes);
            return ToHex(bytes);
        }

        private void FillBytes(byte[] bytes)
        {
            for (int i = 0; i < bytes.Length; i += 4)
            {
                uint v = _random.NextUInt();
                for (int j = 0; j < 4 && i + j < bytes.Length; j++) bytes[i + j] = (byte)(v >> (8 * j));
            }
        }

        internal static string Hash(string token)
        {
            using (SHA256 sha = SHA256.Create()) return ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(token)));
        }

        private static string ToHex(byte[] bytes)
        {
            const string digits = "0123456789abcdef";
            var chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                chars[2 * i] = digits[bytes[i] >> 4];
                chars[2 * i + 1] = digits[bytes[i] & 15];
            }
            return new string(chars);
        }

        /// <summary>Compares without stopping at the first difference (length is public: both are SHA-256 hex).</summary>
        public static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }

    /// <summary><see cref="IRandom"/> over the operating system's cryptographically secure generator. Use for tokens in production. Not seedable: setting <see cref="State"/> throws.</summary>
    public sealed class SecureRandom : IRandom
    {
        private readonly RandomNumberGenerator _rng = RandomNumberGenerator.Create();
        private readonly byte[] _buffer = new byte[4];

        public RandomState State
        {
            get => default;
            set => throw new NotSupportedException("SecureRandom cannot be seeded or restored. Use Pcg32Random for deterministic tests.");
        }

        public uint NextUInt()
        {
            lock (_buffer)
            {
                _rng.GetBytes(_buffer);
                return BitConverter.ToUInt32(_buffer, 0);
            }
        }

        public int NextInt(int minInclusive, int maxExclusive)
        {
            if (maxExclusive <= minInclusive) throw new ArgumentOutOfRangeException(nameof(maxExclusive), "maxExclusive must be greater than minInclusive.");
            uint range = unchecked((uint)(maxExclusive - minInclusive));
            uint threshold = unchecked((uint)(-(long)range)) % range;
            uint r;
            do { r = NextUInt(); } while (r < threshold);
            return unchecked((int)(minInclusive + (r % range)));
        }

        public float NextFloat() => (NextUInt() >> 8) * (1.0f / 16777216.0f);
    }

    /// <summary>Small secret storage of the client (token). The platform adapter uses the keychain, keystore or an encrypted file; <see cref="InMemorySecretStore"/> is for tests.</summary>
    [ExtensionPoint("0.1")]
    public interface ISecretStore
    {
        /// <summary>The stored value, or null when there is none.</summary>
        ValueTask<string> GetAsync(string key, CancellationToken cancellationToken = default);
        ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default);
        ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default);
    }

    public sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.Ordinal);

        public int Count { get { lock (_values) return _values.Count; } }

        public ValueTask<string> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            lock (_values) return new ValueTask<string>(_values.TryGetValue(key, out string v) ? v : null);
        }

        public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            lock (_values) _values[key] = value;
            return default;
        }

        public ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            lock (_values) return new ValueTask<bool>(_values.Remove(key));
        }
    }

    /// <summary>Asks the server for a new device token (offline: the authenticator itself; online: an HTTP <c>POST /devices</c> adapter).</summary>
    [ExtensionPoint("0.1")]
    public interface IDeviceTokenIssuer
    {
        Task<Result<IdentityCredential>> IssueAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>Issuer that calls a <see cref="DeviceTokenAuthenticator"/> in the same process (offline mode, tests, listen servers).</summary>
    public sealed class LocalDeviceTokenIssuer : IDeviceTokenIssuer
    {
        private readonly DeviceTokenAuthenticator _authenticator;

        public LocalDeviceTokenIssuer(DeviceTokenAuthenticator authenticator)
        {
            _authenticator = authenticator ?? throw new ArgumentNullException(nameof(authenticator));
        }

        public async Task<Result<IdentityCredential>> IssueAsync(CancellationToken cancellationToken = default)
        {
            Result<DeviceIssue> issue = await _authenticator.IssueAsync(cancellationToken).ConfigureAwait(false);
            return issue.IsSuccess
                ? Result<IdentityCredential>.Success(issue.Value.Credential)
                : Result<IdentityCredential>.Failure(issue.Error);
        }
    }

    /// <summary>
    /// Reference provider <c>device-token</c>: keeps the token in an <see cref="ISecretStore"/> and requests one from the issuer when there is none
    /// (once; concurrent callers share the result). Device tokens do not renew, so <see cref="RefreshAsync"/> returns the stored token:
    /// replacing it would silently create a new player and orphan the old data. <see cref="SignOutAsync"/> deletes the stored token.
    /// Without an issuer and without a stored token every call answers <c>auth.missing</c> and nothing is called.
    /// </summary>
    public sealed class DeviceTokenIdentityProvider : IIdentityProvider
    {
        public const string DefaultSecretKey = "curitor.identity.device-token";

        private readonly ISecretStore _secrets;
        private readonly IDeviceTokenIssuer _issuer;
        private readonly string _key;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        public StableId Id { get; }

        public DeviceTokenIdentityProvider(ISecretStore secrets, IDeviceTokenIssuer issuer = null, StableId id = default, string secretKey = DefaultSecretKey)
        {
            _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
            _issuer = issuer;
            _key = string.IsNullOrEmpty(secretKey) ? DefaultSecretKey : secretKey;
            Id = id.IsEmpty ? IdentitySettings.DefaultProviderId : id;
        }

        public async Task<Result<IdentityCredential>> GetCredentialAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string token;
                try { token = await _secrets.GetAsync(_key, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { return Result<IdentityCredential>.Failure(IdentityErrors.UnavailableError("the secret store failed")); }
                if (!string.IsNullOrEmpty(token)) return Result<IdentityCredential>.Success(IdentityCredential.Bearer(token));
                if (_issuer == null)
                    return Result<IdentityCredential>.Failure(IdentityErrors.MissingError("No device token is stored and no issuer is configured; pass an IDeviceTokenIssuer to the provider."));
                Result<IdentityCredential> issued;
                try
                {
                    issued = await _issuer.IssueAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    return Result<IdentityCredential>.Failure(IdentityErrors.UnavailableError("the token issuer failed"));
                }
                if (issued.IsFailure) return issued;
                if (issued.Value.IsEmpty) return Result<IdentityCredential>.Failure(IdentityErrors.UnavailableError("the token issuer returned no token"));
                try { await _secrets.SetAsync(_key, issued.Value.Value, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { return Result<IdentityCredential>.Failure(IdentityErrors.UnavailableError("the secret store failed")); }
                return Result<IdentityCredential>.Success(IdentityCredential.Bearer(issued.Value.Value));
            }
            finally
            {
                _gate.Release();
            }
        }

        public Task<Result<IdentityCredential>> RefreshAsync(CancellationToken cancellationToken = default) => GetCredentialAsync(cancellationToken);

        public async Task<Result> SignOutAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                try { await _secrets.RemoveAsync(_key, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { return Result.Failure(IdentityErrors.UnavailableError("the secret store failed")); }
                return Result.Success();
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
