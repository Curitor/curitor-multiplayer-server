using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Curitor.Core.Abstractions;

namespace Curitor.SessionService;

/// <summary>
/// Loads run verifiers (<see cref="IRunVerifier"/>) from assemblies you name in <c>leaderboards.verifierAssemblies</c>, so the container image and
/// <c>dotnet run</c> can verify any game's runs without changing this repository. The service knows no game: the assembly comes from your game project.
/// Only the files you list are loaded, and only from the <c>plugins</c> folder next to the service; nothing is scanned, downloaded or loaded without being listed.
/// Loading an assembly runs its code with the rights of the service, so list only files you built or trust. The SHA-256 of every loaded file is logged.
/// A type qualifies when it is public, not abstract, implements <see cref="IRunVerifier"/> and has either a public static <c>Create()</c> returning one or a public parameterless constructor.
/// </summary>
public static class VerifierPlugins
{
    public const string FolderName = "plugins";

    public static Result<List<IRunVerifier>> Load(IEnumerable<string> files, string baseFolder, Action<string> log = null)
    {
        var verifiers = new List<IRunVerifier>();
        string root = Path.GetFullPath(Path.Combine(baseFolder, FolderName)) + Path.DirectorySeparatorChar;
        foreach (var listed in files ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(listed)) continue;
            string full = Path.GetFullPath(Path.Combine(baseFolder, listed));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return Fail("leaderboards.verifierAssemblies entry '" + listed + "' is outside the '" + FolderName + "' folder next to the service (" + root + "). Put the assembly there and list it as \"" + FolderName + "/<file>.dll\".");
            if (!string.Equals(Path.GetExtension(full), ".dll", StringComparison.OrdinalIgnoreCase))
                return Fail("leaderboards.verifierAssemblies entry '" + listed + "' is not a .dll file.");
            if (!File.Exists(full))
                return Fail("leaderboards.verifierAssemblies entry '" + listed + "' does not exist (" + full + "). Build your verifier project and copy its output (the dll and its dependencies) into the '" + FolderName + "' folder; in Docker mount that folder at /app/" + FolderName + ".");

            Assembly assembly;
            try
            {
                var resolver = new AssemblyDependencyResolver(full);
                Func<AssemblyLoadContext, AssemblyName, Assembly> resolve = (context, name) =>
                {
                    string path = resolver.ResolveAssemblyToPath(name);
                    return path == null ? null : context.LoadFromAssemblyPath(path);
                };
                AssemblyLoadContext.Default.Resolving += (context, name) => resolve(context, name);
                assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(full);
            }
            catch (Exception e) when (e is BadImageFormatException or FileLoadException or FileNotFoundException)
            {
                return Fail("'" + listed + "' could not be loaded: " + e.Message + " Build it for the same .NET version as the service.");
            }

            string hash;
            using (var stream = File.OpenRead(full)) hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            int found = 0;
            Type[] types;
            try { types = assembly.GetExportedTypes(); }
            catch (Exception e) when (e is FileNotFoundException or FileLoadException or ReflectionTypeLoadException)
            {
                return Fail("'" + listed + "' refers to an assembly that is not next to it: " + e.Message + " Copy the dependencies of your verifier into the '" + FolderName + "' folder as well.");
            }
            foreach (var type in types)
            {
                if (type.IsAbstract || type.IsInterface || !typeof(IRunVerifier).IsAssignableFrom(type)) continue;
                try
                {
                    var create = type.GetMethod("Create", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                    object instance = create != null && typeof(IRunVerifier).IsAssignableFrom(create.ReturnType)
                        ? create.Invoke(null, null)
                        : type.GetConstructor(Type.EmptyTypes)?.Invoke(null);
                    if (instance is not IRunVerifier verifier) continue;
                    verifiers.Add(verifier);
                    found++;
                    log?.Invoke("Loaded verifier '" + verifier.RulesVersion + "' (" + type.FullName + ") from " + listed + ", sha256 " + hash);
                }
                catch (Exception e) when (e is TargetInvocationException or MemberAccessException)
                {
                    return Fail("Verifier type " + type.FullName + " in '" + listed + "' failed to start: " + (e.InnerException ?? e).Message);
                }
            }
            if (found == 0)
                return Fail("'" + listed + "' contains no usable verifier. A verifier is a public, non-abstract class that implements IRunVerifier with a public static Create() or a public parameterless constructor.");
        }
        var dup = verifiers.GroupBy(v => v.RulesVersion).FirstOrDefault(g => g.Count() > 1);
        if (dup != null) return Fail("Two verifiers claim the rules version '" + dup.Key + "'. Keep one.");
        return Result<List<IRunVerifier>>.Success(verifiers);
    }

    private static Result<List<IRunVerifier>> Fail(string message) => Result<List<IRunVerifier>>.Failure("lb.plugin.invalid", message);
}
