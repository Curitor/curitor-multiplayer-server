using System.Security.Cryptography;
using System.Text;
using Curitor.Core.Abstractions;
using Curitor.Data;
using Curitor.Identity;

namespace Curitor.SessionService;

/// <summary>
/// Example of your own authentication system: a fixed list of known secrets, one per player, taken from the environment variable
/// <c>CURITOR_EXAMPLE_SECRETS</c> (<c>alice=alice-secret;bob=bob-secret</c>). The name before the equals sign becomes the <see cref="IdentityId"/>.
/// It exists to show the swap: select it with <c>auth.authenticator = "example.auth.secrets"</c>, and the saves and chat services work unchanged.
/// Replace it with your own <see cref="IAuthenticator"/> (a JWT check, your account service, a platform ticket) and register it the same way.
/// </summary>
public sealed class ExampleSecretsAuthenticator : IAuthenticator
{
    public const string EnvironmentVariable = "CURITOR_EXAMPLE_SECRETS";
    public static readonly StableId AuthenticatorId = new("example.auth.secrets");

    private readonly (string Identity, byte[] Secret)[] _entries;

    public StableId Id => AuthenticatorId;

    public ExampleSecretsAuthenticator(IEnumerable<KeyValuePair<string, string>> secrets) =>
        _entries = secrets.Select(s => (s.Key, SHA256.HashData(Encoding.UTF8.GetBytes(s.Value)))).ToArray();

    public Task<Result<IdentityId>> AuthenticateAsync(IdentityCredential credential, CancellationToken cancellationToken = default)
    {
        // Hashes have equal length, so the comparison takes the same time for every candidate.
        byte[] given = SHA256.HashData(Encoding.UTF8.GetBytes(credential.Value ?? string.Empty));
        string match = null;
        foreach (var (identity, secretHash) in _entries)
            if (CryptographicOperations.FixedTimeEquals(given, secretHash))
                match = identity;
        return Task.FromResult(match == null ? Result<IdentityId>.Failure(IdentityErrors.InvalidError()) : Result<IdentityId>.Success(new IdentityId(match)));
    }

    /// <summary>Parses <c>name=secret;name=secret</c>. Returns an error text for a malformed entry, otherwise null.</summary>
    public static string TryParse(string text, out List<KeyValuePair<string, string>> secrets)
    {
        secrets = new List<KeyValuePair<string, string>>();
        foreach (string part in (text ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0 || eq == part.Length - 1) return EnvironmentVariable + " has an entry without 'name=secret'. Use name=secret;name=secret.";
            secrets.Add(new KeyValuePair<string, string>(part[..eq].Trim(), part[(eq + 1)..].Trim()));
        }
        return secrets.Count == 0 ? EnvironmentVariable + " is empty. Use name=secret;name=secret." : null;
    }
}

public sealed class ExampleSecretsInstaller : IModuleInstaller
{
    private readonly ExampleSecretsAuthenticator _authenticator;
    public ExampleSecretsInstaller(ExampleSecretsAuthenticator authenticator) => _authenticator = authenticator;
    public Result Install(ModuleRegistry registry) => registry.Strategies<IAuthenticator>().Register(_authenticator);

    /// <summary>The installer when the environment variable is set, otherwise null (nothing registered). A malformed value is reported as an error text.</summary>
    public static ExampleSecretsInstaller FromEnvironment(out string error)
    {
        error = null;
        string text = Environment.GetEnvironmentVariable(ExampleSecretsAuthenticator.EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(text)) return null;
        error = ExampleSecretsAuthenticator.TryParse(text, out var secrets);
        return error == null ? new ExampleSecretsInstaller(new ExampleSecretsAuthenticator(secrets)) : null;
    }
}
