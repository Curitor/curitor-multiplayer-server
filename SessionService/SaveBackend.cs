using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Curitor.Core.Abstractions;
using Curitor.Identity;

namespace Curitor.SessionService;

/// <summary>Failure codes of the save service that the port's <see cref="SaveErrors"/> does not name yet. Same style: stable code, message with the fix.</summary>
public static class SaveServiceErrors
{
    public const string Conflict = SaveErrors.Conflict;
    public const string TooLarge = SaveErrors.TooLarge;
    public const string SlotInvalid = "save.slot.invalid";
    public const string SlotLimit = SaveErrors.SlotLimit;
    public const string Rate = SaveErrors.Rate;
    public const string Disabled = "save.disabled";
    public const string RevisionInvalid = "save.revision.invalid";
}

/// <summary>Slot names are StableIds (lowercase letters, digits, '.', '_', '-'), at most 64 characters, and never contain "..": a name is never a path.</summary>
public static class SaveSlotName
{
    public const int MaxLength = 64;

    public static bool IsValid(string slot) =>
        !string.IsNullOrEmpty(slot) && slot.Length <= MaxLength && StableId.IsValid(slot) && !slot.Contains("..", StringComparison.Ordinal);
}

/// <summary>One slot as listed: no payload.</summary>
public readonly record struct SaveSlotInfo(string Slot, long Revision, int SchemaVersion, long SavedAtUnixMs, int PayloadBytes);

/// <summary>A stored slot: the opaque document and its revision (1 for the first write, +1 for every write).</summary>
public readonly record struct StoredSave(long Revision, SaveDocument Document);

/// <summary>
/// Where the save service keeps slots. The reference is <see cref="FileSaveBackend"/>; a buyer implements this over a database and passes it to
/// <see cref="ServiceHost.StartAsync"/>. Every call works on a <see cref="IdentityId"/>, never on a token. Failures use <see cref="SaveErrors"/> and
/// <see cref="SaveServiceErrors"/> codes. Implementations must be safe for concurrent calls and make <see cref="WriteAsync"/> an atomic compare-and-swap.
/// </summary>
[ExtensionPoint("0.1")]
public interface ISaveBackend
{
    ValueTask<Result<IReadOnlyList<SaveSlotInfo>>> ListAsync(IdentityId player, CancellationToken cancellationToken = default);

    /// <summary>The slot, or <see cref="SaveErrors.NotFound"/>.</summary>
    ValueTask<Result<StoredSave>> ReadAsync(IdentityId player, string slot, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes only when the slot is at <paramref name="expectedRevision"/> (0 = the slot must not exist yet); otherwise <see cref="SaveServiceErrors.Conflict"/>.
    /// A new slot beyond <paramref name="maxSlots"/> gives <see cref="SaveServiceErrors.SlotLimit"/>. Returns the new revision.
    /// </summary>
    ValueTask<Result<long>> WriteAsync(IdentityId player, string slot, SaveDocument document, long expectedRevision, int maxSlots, CancellationToken cancellationToken = default);

    /// <summary>Removes the slot; true when it existed.</summary>
    ValueTask<Result<bool>> DeleteAsync(IdentityId player, string slot, CancellationToken cancellationToken = default);

    /// <summary>Removes every slot of the player (used by DELETE /devices/me). Succeeds when there is nothing.</summary>
    ValueTask<Result> DeletePlayerAsync(IdentityId player, CancellationToken cancellationToken = default);
}

/// <summary>
/// Reference backend: one directory per player under <c>&lt;dataFolder&gt;/saves</c> (named by a hash of the IdentityId, so no id is ever a path), one JSON file per
/// slot, written atomically (temporary file, flush, rename). Nothing is created until the first write. Suited for one service instance on one disk.
/// </summary>
public sealed class FileSaveBackend : ISaveBackend
{
    private const string Prefix = "s_";
    private const string Extension = ".json";

    private readonly string _root;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public FileSaveBackend(string dataFolder)
    {
        if (string.IsNullOrWhiteSpace(dataFolder)) throw new ArgumentException("The data folder is empty.", nameof(dataFolder));
        _root = Path.Combine(Path.GetFullPath(dataFolder), "saves");
    }

    private string PlayerDir(IdentityId player)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(player.Value));
        return Path.Combine(_root, Convert.ToHexString(hash, 0, 16).ToLowerInvariant());
    }

    private SemaphoreSlim LockFor(IdentityId player) =>
        _locks[(int)((uint)StringComparer.Ordinal.GetHashCode(player.Value) % (uint)_locks.Length)];

    private static string SlotFile(string dir, string slot) => Path.Combine(dir, Prefix + slot + Extension);

    private static Result<T> Io<T>(Exception e) =>
        Result<T>.Failure(SaveErrors.IoFailure, "The save storage failed (" + e.GetType().Name + "). Check the data folder: it must exist, be writable and have free space.");

    private static Error SlotError(string slot) =>
        new Error(SaveServiceErrors.SlotInvalid, "The slot name is not valid. Use 1 to " + SaveSlotName.MaxLength + " characters: lowercase letters, digits, '.', '_' and '-', starting with a letter, without '..'.");

    private static Result<StoredSave> Parse(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            var r = doc.RootElement;
            long revision = r.GetProperty("revision").GetInt64();
            int version = r.GetProperty("schemaVersion").GetInt32();
            string payload = r.GetProperty("payload").GetString();
            long savedAt = r.GetProperty("savedAtUnixMs").GetInt64();
            if (revision < 1 || payload == null) throw new JsonException();
            return Result<StoredSave>.Success(new StoredSave(revision, new SaveDocument(version, payload, savedAt)));
        }
        catch (Exception e) when (e is JsonException || e is KeyNotFoundException || e is InvalidOperationException || e is FormatException || e is ArgumentException)
        {
            return Result<StoredSave>.Failure(SaveErrors.Truncated, "The stored slot is damaged. Delete the slot (DELETE /saves/{slot}) and write it again; restore the data folder from a backup if you have one.");
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            return Io<StoredSave>(e);
        }
    }

    public async ValueTask<Result<IReadOnlyList<SaveSlotInfo>>> ListAsync(IdentityId player, CancellationToken cancellationToken = default)
    {
        var gate = LockFor(player);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var list = new List<SaveSlotInfo>();
            string dir = PlayerDir(player);
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.EnumerateFiles(dir, Prefix + "*" + Extension).OrderBy(f => f, StringComparer.Ordinal))
                {
                    string name = Path.GetFileName(file);
                    string slot = name.Substring(Prefix.Length, name.Length - Prefix.Length - Extension.Length);
                    var parsed = Parse(file);
                    if (parsed.IsFailure) continue;
                    var d = parsed.Value.Document;
                    list.Add(new SaveSlotInfo(slot, parsed.Value.Revision, d.SchemaVersion, d.SavedAtUnixMs, Encoding.UTF8.GetByteCount(d.Payload)));
                }
            }
            return Result<IReadOnlyList<SaveSlotInfo>>.Success(list);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            return Io<IReadOnlyList<SaveSlotInfo>>(e);
        }
        finally { gate.Release(); }
    }

    public async ValueTask<Result<StoredSave>> ReadAsync(IdentityId player, string slot, CancellationToken cancellationToken = default)
    {
        if (!SaveSlotName.IsValid(slot)) return Result<StoredSave>.Failure(SlotError(slot));
        var gate = LockFor(player);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string file = SlotFile(PlayerDir(player), slot);
            if (!File.Exists(file)) return Result<StoredSave>.Failure(SaveErrors.NotFound, "The slot '" + slot + "' has never been written. Write it first with PUT /saves/" + slot + ".");
            return Parse(file);
        }
        finally { gate.Release(); }
    }

    public async ValueTask<Result<long>> WriteAsync(IdentityId player, string slot, SaveDocument document, long expectedRevision, int maxSlots, CancellationToken cancellationToken = default)
    {
        if (!SaveSlotName.IsValid(slot)) return Result<long>.Failure(SlotError(slot));
        var gate = LockFor(player);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string tmp = null;
        try
        {
            string dir = PlayerDir(player);
            string file = SlotFile(dir, slot);
            long current = 0;
            if (File.Exists(file))
            {
                var parsed = Parse(file);
                if (parsed.IsFailure) return Result<long>.Failure(parsed.Error);
                current = parsed.Value.Revision;
            }
            if (current != expectedRevision)
                return Result<long>.Failure(SaveServiceErrors.Conflict,
                    "The slot '" + slot + "' is at revision " + current + ", not " + expectedRevision + ". Read it again (GET /saves/" + slot + "), merge, and retry with If-Match: " + current + ". Nothing was overwritten.");
            if (current == 0 && Directory.Exists(dir) && Directory.EnumerateFiles(dir, Prefix + "*" + Extension).Count() >= maxSlots)
                return Result<long>.Failure(SaveServiceErrors.SlotLimit, "This player already holds " + maxSlots + " slots (saves.maxSlotsPerPlayer). Delete one or raise the limit.");

            long next = current + 1;
            Directory.CreateDirectory(dir);
            tmp = file + ".tmp-" + Guid.NewGuid().ToString("N");
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var w = new Utf8JsonWriter(fs))
                {
                    w.WriteStartObject();
                    w.WriteNumber("revision", next);
                    w.WriteNumber("schemaVersion", document.SchemaVersion);
                    w.WriteNumber("savedAtUnixMs", document.SavedAtUnixMs);
                    w.WriteString("payload", document.Payload);
                    w.WriteEndObject();
                }
                fs.Flush(true);
            }
            File.Move(tmp, file, overwrite: true);
            tmp = null;
            return Result<long>.Success(next);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            return Io<long>(e);
        }
        finally
        {
            if (tmp != null) { try { File.Delete(tmp); } catch (Exception) { } }
            gate.Release();
        }
    }

    public async ValueTask<Result<bool>> DeleteAsync(IdentityId player, string slot, CancellationToken cancellationToken = default)
    {
        if (!SaveSlotName.IsValid(slot)) return Result<bool>.Failure(SlotError(slot));
        var gate = LockFor(player);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string file = SlotFile(PlayerDir(player), slot);
            bool existed = File.Exists(file);
            if (existed) File.Delete(file);
            return Result<bool>.Success(existed);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            return Io<bool>(e);
        }
        finally { gate.Release(); }
    }

    public async ValueTask<Result> DeletePlayerAsync(IdentityId player, CancellationToken cancellationToken = default)
    {
        var gate = LockFor(player);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string dir = PlayerDir(player);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            return Result.Success();
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            return Result.Failure(SaveErrors.IoFailure, "The save storage failed (" + e.GetType().Name + "). Check the data folder permissions and try again.");
        }
        finally { gate.Release(); }
    }
}
