using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Curitor.Core.Abstractions;
using Curitor.Data;

namespace Curitor.Identity
{
    /// <summary>
    /// Client side of identity: supplies the credential that every service call carries. Swap this (and <see cref="IAuthenticator"/> on the
    /// server) to change the auth system; nothing else changes. All adapters (HTTP save store, chat, lobby, leaderboard) ask this interface.
    /// Implementations inherit <c>IdentityProviderContract</c>. Failures use the codes of <see cref="IdentityErrors"/>; a provider that has
    /// nothing to give answers <c>auth.missing</c> without any network call.
    /// </summary>
    [ExtensionPoint("0.1")]
    public interface IIdentityProvider : IStrategy
    {
        /// <summary>The credential for the next call, obtained or created when needed.</summary>
        Task<Result<IdentityCredential>> GetCredentialAsync(CancellationToken cancellationToken = default);

        /// <summary>Renews the credential after the server answered <c>auth.expired</c> or <c>auth.invalid</c>. Providers without renewal return the current one.</summary>
        Task<Result<IdentityCredential>> RefreshAsync(CancellationToken cancellationToken = default);

        /// <summary>Forgets the credential on this device. The next <see cref="GetCredentialAsync"/> starts over (a new identity for providers that create one).</summary>
        Task<Result> SignOutAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Server side of identity: turns a credential into a stable <see cref="IdentityId"/> or a failure (<c>auth.missing</c>, <c>auth.invalid</c>,
    /// <c>auth.expired</c>, <c>auth.unavailable</c>). Services work with the IdentityId and never see a token. An unknown and a wrong credential
    /// must answer identically. Implementations inherit <c>AuthenticatorContract</c>.
    /// </summary>
    [ExtensionPoint("0.1")]
    public interface IAuthenticator : IStrategy
    {
        Task<Result<IdentityId>> AuthenticateAsync(IdentityCredential credential, CancellationToken cancellationToken = default);
    }

    public static class AuthenticatorExtensions
    {
        /// <summary>Reads the credential from the request headers (<c>Authorization</c>) and authenticates it. No header gives <c>auth.missing</c>.</summary>
        public static async Task<Result<IdentityId>> AuthenticateAsync(this IAuthenticator authenticator, IRequestHeaders headers, CancellationToken cancellationToken = default)
        {
            if (authenticator == null) throw new ArgumentNullException(nameof(authenticator));
            Result<IdentityCredential> credential = IdentityCredential.FromHeaders(headers);
            if (credential.IsFailure) return Result<IdentityId>.Failure(credential.Error);
            return await authenticator.AuthenticateAsync(credential.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Identity configuration (own block). The ids select the registered strategies; <see cref="TokenLifetimeSeconds"/> belongs to the reference
    /// <c>device-token</c> implementation (0 = tokens never expire).
    /// </summary>
    public sealed class IdentitySettings
    {
        public static readonly StableId DefaultAuthenticatorId = new StableId("identity.auth.device-token");
        public static readonly StableId DefaultProviderId = new StableId("identity.provider.device-token");

        public StableId AuthenticatorId { get; }
        public StableId ProviderId { get; }
        public double TokenLifetimeSeconds { get; }

        public static IdentitySettings Default { get; } = new IdentitySettings();

        public IdentitySettings(StableId authenticatorId = default, StableId providerId = default, double tokenLifetimeSeconds = 0)
        {
            AuthenticatorId = authenticatorId.IsEmpty ? DefaultAuthenticatorId : authenticatorId;
            ProviderId = providerId.IsEmpty ? DefaultProviderId : providerId;
            TokenLifetimeSeconds = tokenLifetimeSeconds;
        }

        public IdentitySettings With(StableId? authenticatorId = null, StableId? providerId = null, double? tokenLifetimeSeconds = null) =>
            new IdentitySettings(authenticatorId ?? AuthenticatorId, providerId ?? ProviderId, tokenLifetimeSeconds ?? TokenLifetimeSeconds);

        public Result Validate()
        {
            if (double.IsNaN(TokenLifetimeSeconds) || TokenLifetimeSeconds < 0 || TokenLifetimeSeconds > 3650.0 * 86400.0)
                return Result.Failure("identity.settings.invalid",
                    "IdentitySettings.TokenLifetimeSeconds must be 0 (never expires) up to 315360000 but is " + TokenLifetimeSeconds + ". Fix the value in the identity settings.");
            return Result.Success();
        }
    }

    /// <summary>Registers the reference <c>device-token</c> authenticator (server side). A buyer registers an own <see cref="IAuthenticator"/> with another installer and names its id in the settings.</summary>
    public sealed class DeviceTokenAuthenticatorInstaller : IModuleInstaller
    {
        private readonly IdentitySettings _settings;
        private readonly IDeviceTokenStore _store;
        private readonly IRandom _random;
        private readonly IClock _clock;

        public DeviceTokenAuthenticatorInstaller(IdentitySettings settings, IDeviceTokenStore store, IRandom random, IClock clock)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _random = random ?? throw new ArgumentNullException(nameof(random));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        }

        public Result Install(ModuleRegistry registry)
        {
            Result valid = _settings.Validate();
            if (valid.IsFailure) return valid;
            return registry.Strategies<IAuthenticator>().Register(
                new DeviceTokenAuthenticator(_store, _random, _clock, _settings.TokenLifetimeSeconds, _settings.AuthenticatorId));
        }
    }

    /// <summary>Registers the reference <c>device-token</c> provider (client side).</summary>
    public sealed class DeviceTokenProviderInstaller : IModuleInstaller
    {
        private readonly IdentitySettings _settings;
        private readonly ISecretStore _secrets;
        private readonly IDeviceTokenIssuer _issuer;

        /// <param name="issuer">Requests a token from the server. Null: the provider never calls out and answers <c>auth.missing</c> until a token is stored.</param>
        public DeviceTokenProviderInstaller(IdentitySettings settings, ISecretStore secrets, IDeviceTokenIssuer issuer = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
            _issuer = issuer;
        }

        public Result Install(ModuleRegistry registry)
        {
            Result valid = _settings.Validate();
            if (valid.IsFailure) return valid;
            return registry.Strategies<IIdentityProvider>().Register(new DeviceTokenIdentityProvider(_secrets, _issuer, _settings.ProviderId));
        }
    }
}
