using Curitor.Core.Abstractions;

namespace Curitor.SessionService;

/// <summary>
/// Loads run verifiers (<see cref="IRunVerifier"/>) from assemblies you name in <c>leaderboards.verifierAssemblies</c>, so the container image and
/// <c>dotnet run</c> can verify any game's runs without changing this repository. The service knows no game: the assembly comes from your game project.
/// Only the files you list are loaded, and only from the <c>plugins</c> folder next to the service; nothing is scanned, downloaded or loaded without being listed.
/// Loading an assembly runs its code with the rights of the service, so list only files you built or trust. The SHA-256 of every loaded file is logged.
/// A type qualifies when it is public, not abstract, implements <see cref="IRunVerifier"/> and has either a public static <c>Create()</c> returning one or a public parameterless constructor.
/// The loading itself is <see cref="PluginLoader"/>, shared with <see cref="GamePlugins"/>.
/// </summary>
public static class VerifierPlugins
{
    public const string FolderName = PluginLoader.FolderName;

    public static Result<List<IRunVerifier>> Load(IEnumerable<string> files, string baseFolder, Action<string> log = null)
    {
        var loaded = PluginLoader.Load<IRunVerifier>(files, baseFolder, "leaderboards.verifierAssemblies", "verifier", "lb.plugin.invalid", v => v.RulesVersion, log);
        if (loaded.IsFailure) return loaded;
        var dup = loaded.Value.GroupBy(v => v.RulesVersion).FirstOrDefault(g => g.Count() > 1);
        if (dup != null) return Result<List<IRunVerifier>>.Failure("lb.plugin.invalid", "Two verifiers claim the rules version '" + dup.Key + "'. Keep one.");
        return loaded;
    }
}
