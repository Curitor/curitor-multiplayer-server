using Curitor.SessionService;

// Usage: Curitor.SessionService [path/to/server-config.json]
// The path may also come from CURITOR_CONFIG. Every key can be overridden with CURITOR_<key> environment variables
// (nested keys use a double underscore, e.g. CURITOR_service__httpPort).
// "--healthcheck" asks a running instance on this machine for /health and exits 0 (healthy) or 1; the container image uses it.
bool healthcheck = args.Contains("--healthcheck");
string path = args.FirstOrDefault(a => !a.StartsWith("--")) ?? Environment.GetEnvironmentVariable("CURITOR_CONFIG") ?? "server-config.json";
if (!File.Exists(path) && !healthcheck)
    Console.Error.WriteLine("No config file at '" + path + "'; starting with defaults and environment overrides. Copy server-config.example.json to server-config.json to set your product.");

var config = ServiceConfig.Load(path);

if (healthcheck)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var response = await http.GetAsync("http://127.0.0.1:" + config.Service.HttpPort + "/health");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception) { return 1; }
}

var errors = config.Validate();
if (errors.Count > 0)
{
    foreach (var e in errors) Console.Error.WriteLine("Config error: " + e);
    return 2;
}

// Example of your own authentication system (CURITOR_EXAMPLE_SECRETS, see ExampleAuthenticator.cs); nothing is registered without the variable.
var example = ExampleSecretsInstaller.FromEnvironment(out string exampleError);
if (exampleError != null) { Console.Error.WriteLine("Config error: " + exampleError); return 2; }
// Run verifiers of your game (leaderboards.verifierAssemblies, see VerifierPlugins.cs); only the listed files from the plugins folder are loaded.
List<Curitor.Core.Abstractions.IRunVerifier> verifiers = null;
if (config.Leaderboards.Enabled && config.Leaderboards.VerifierAssemblies.Count > 0)
{
    var loaded = VerifierPlugins.Load(config.Leaderboards.VerifierAssemblies, Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", Console.WriteLine);
    if (loaded.IsFailure) { Console.Error.WriteLine("Config error: " + loaded.Error.Message); return 2; }
    verifiers = loaded.Value;
}
// Games the service hosts itself (games.enabled, games.assemblies, see GameHosting.cs); only the listed files from the plugins folder are loaded.
List<IGamePlugin> games = null;
if (config.Games.Enabled && config.Games.Assemblies.Count > 0)
{
    var loadedGames = GamePlugins.Load(config.Games.Assemblies, Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".", config, Console.WriteLine);
    if (loadedGames.IsFailure) { Console.Error.WriteLine("Config error: " + loadedGames.Error.Message); return 2; }
    games = loadedGames.Value;
}
await using var service = await ServiceHost.StartAsync(config, installers: example == null ? null : new[] { example }, verifiers: verifiers, games: games);
var stop = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.TrySetResult();
await stop.Task;
return 0;
