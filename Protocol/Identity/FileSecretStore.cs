using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Curitor.Identity
{
    /// <summary>
    /// <see cref="ISecretStore"/> that keeps each secret as one small file in a folder of your choice (a game passes <c>Application.persistentDataPath</c>),
    /// so the device identity survives app restarts. Engine-free: <c>System.IO</c> only.
    /// <list type="bullet">
    /// <item>A key is a file name (<c>key + ".secret"</c>): 1 to <see cref="MaxKeyLength"/> characters out of letters, digits, <c>.</c>, <c>_</c> and <c>-</c>, not starting with a dot and without <c>..</c>.
    /// Anything else (path separators, drive letters, <c>..</c>) throws <see cref="ArgumentException"/>: a bad key is a programming error and never reaches the file system.
    /// <see cref="DeviceTokenIdentityProvider"/> turns that into <c>auth.unavailable</c>.</item>
    /// <item>Writes are atomic: the value goes into a uniquely named temporary file that is renamed over the target, so a crash leaves the old value or the new one, never half of one.
    /// Calls on one instance are serialised; several instances over one folder are safe as well (last writer wins).</item>
    /// <item><see cref="GetAsync"/> returns null when the secret is absent or its file is empty. A file that exists but cannot be read (permissions, disk error) throws
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>: the provider answers <c>auth.unavailable</c> and does NOT issue a second device, which would silently orphan the saves of the first.</item>
    /// <item><b>Trust:</b> the value is a plain text file with the same protection as the save files next to it (the app's private storage). It is not encrypted. A game that needs more
    /// (iOS Keychain, Android Keystore, DPAPI) implements <see cref="ISecretStore"/> over the platform keystore; nothing else changes.</item>
    /// </list>
    /// </summary>
    public sealed class FileSecretStore : ISecretStore
    {
        public const int MaxKeyLength = 128;
        public const string Extension = ".secret";

        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        private readonly string _directory;
        private readonly object _lock = new object();

        public string Directory => _directory;

        /// <param name="directory">Folder for the secret files. Created on the first write. Must not be empty.</param>
        public FileSecretStore(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("A folder is required, for example Application.persistentDataPath.", nameof(directory));
            _directory = Path.GetFullPath(directory);
        }

        /// <summary>True when the key is a valid file-name key (see the class remarks).</summary>
        public static bool IsValidKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength || key[0] == '.' || key.Contains("..")) return false;
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        private string PathFor(string key)
        {
            if (!IsValidKey(key))
                throw new ArgumentException("Invalid secret key. Use 1 to " + MaxKeyLength + " characters out of letters, digits, '.', '_' and '-', not starting with '.' and without '..'.", nameof(key));
            return System.IO.Path.Combine(_directory, key + Extension);
        }

        public ValueTask<string> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            string path = PathFor(key);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                // A replace by another store instance over the same folder can make the file appear missing for a moment (seen in the
                // concurrent-write test), so "missing" is confirmed by a few short retries before it counts.
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        string text = File.ReadAllText(path, Utf8);
                        return new ValueTask<string>(text.Length == 0 ? null : text);
                    }
                    catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
                    {
                        if (attempt >= 3) return new ValueTask<string>((string)null);
                        Thread.Sleep(2);
                    }
                }
            }
        }

        public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            string path = PathFor(key);
            if (string.IsNullOrEmpty(value)) throw new ArgumentException("A secret must not be empty; use RemoveAsync to delete it.", nameof(value));
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                System.IO.Directory.CreateDirectory(_directory);
                string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        byte[] bytes = Utf8.GetBytes(value);
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(true);
                    }
                    // netstandard2.1 has no File.Move(overwrite): Replace swaps over an existing target, Move creates a new one.
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else
                    {
                        try { File.Move(temp, path); }
                        catch (IOException) when (File.Exists(path)) { File.Replace(temp, path, null); }   // another instance created it in between
                    }
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            return default;
        }

        public ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            string path = PathFor(key);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (!File.Exists(path)) return new ValueTask<bool>(false);
                File.Delete(path);
                return new ValueTask<bool>(true);
            }
        }
    }
}
