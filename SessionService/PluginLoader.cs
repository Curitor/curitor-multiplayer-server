using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Curitor.Core.Abstractions;

namespace Curitor.SessionService;

/// <summary>
/// The one loader behind <see cref="VerifierPlugins"/> and <see cref="GamePlugins"/>: only the files you list are loaded, only from the <c>plugins</c> folder next
/// to the service, into the default load context; the SHA-256 of every loaded file is logged. Loading an assembly runs its code with the rights of the service,
/// so list only files you built or trust. A type qualifies when it is public, not abstract, implements <typeparamref name="T"/> and has either a public static
/// <c>Create()</c> returning one or a public parameterless constructor.
/// </summary>
public static class PluginLoader
{
    public const string FolderName = "plugins";

    /// <param name="configKey">Config key the list comes from, used in messages (for example "leaderboards.verifierAssemblies").</param>
    /// <param name="noun">What the plugin is called in messages (for example "verifier", "game").</param>
    /// <param name="errorCode">Code of the failure result.</param>
    /// <param name="describe">Short name of a loaded instance for the log line.</param>
    public static Result<List<T>> Load<T>(IEnumerable<string> files, string baseFolder, string configKey, string noun, string errorCode, Func<T, string> describe, Action<string> log = null)
        where T : class
    {
        var found = new List<T>();
        string root = Path.GetFullPath(Path.Combine(baseFolder, FolderName)) + Path.DirectorySeparatorChar;
        foreach (var listed in files ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(listed)) continue;
            string full = Path.GetFullPath(Path.Combine(baseFolder, listed));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return Fail<T>(errorCode, configKey + " entry '" + listed + "' is outside the '" + FolderName + "' folder next to the service (" + root + "). Put the assembly there and list it as \"" + FolderName + "/<file>.dll\".");
            if (!string.Equals(Path.GetExtension(full), ".dll", StringComparison.OrdinalIgnoreCase))
                return Fail<T>(errorCode, configKey + " entry '" + listed + "' is not a .dll file.");
            if (!File.Exists(full))
                return Fail<T>(errorCode, configKey + " entry '" + listed + "' does not exist (" + full + "). Build your " + noun + " project and copy its output (the dll and its dependencies) into the '" + FolderName + "' folder; in Docker mount that folder at /app/" + FolderName + ".");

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
                return Fail<T>(errorCode, "'" + listed + "' could not be loaded: " + e.Message + " Build it for the same .NET version as the service.");
            }

            string hash;
            using (var stream = File.OpenRead(full)) hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            int count = 0;
            Type[] types;
            try { types = assembly.GetExportedTypes(); }
            catch (Exception e) when (e is FileNotFoundException or FileLoadException or ReflectionTypeLoadException)
            {
                return Fail<T>(errorCode, "'" + listed + "' refers to an assembly that is not next to it: " + e.Message + " Copy the dependencies of your " + noun + " into the '" + FolderName + "' folder as well.");
            }
            foreach (var type in types)
            {
                if (type.IsAbstract || type.IsInterface || !typeof(T).IsAssignableFrom(type)) continue;
                try
                {
                    var create = type.GetMethod("Create", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                    object instance = create != null && typeof(T).IsAssignableFrom(create.ReturnType)
                        ? create.Invoke(null, null)
                        : type.GetConstructor(Type.EmptyTypes)?.Invoke(null);
                    if (instance is not T item) continue;
                    found.Add(item);
                    count++;
                    log?.Invoke("Loaded " + noun + " '" + describe(item) + "' (" + type.FullName + ") from " + listed + ", sha256 " + hash);
                }
                catch (Exception e) when (e is TargetInvocationException or MemberAccessException)
                {
                    return Fail<T>(errorCode, char.ToUpperInvariant(noun[0]) + noun.Substring(1) + " type " + type.FullName + " in '" + listed + "' failed to start: " + (e.InnerException ?? e).Message);
                }
            }
            if (count == 0)
                return Fail<T>(errorCode, "'" + listed + "' contains no usable " + noun + ". A " + noun + " is a public, non-abstract class that implements " + typeof(T).Name + " with a public static Create() or a public parameterless constructor.");
        }
        return Result<List<T>>.Success(found);
    }

    private static Result<List<T>> Fail<T>(string code, string message) => Result<List<T>>.Failure(code, message);
}
