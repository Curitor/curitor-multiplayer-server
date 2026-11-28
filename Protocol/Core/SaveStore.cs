using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Curitor.Core.Abstractions
{
    /// <summary>
    /// One stored save: versioned payload text plus the time it was written. The payload is opaque to the store
    /// (JSON in practice); the schema version tells the reader which migrations to run.
    /// </summary>
    public readonly struct SaveDocument : IEquatable<SaveDocument>
    {
        /// <summary>Schema version of <see cref="Payload"/>. Starts at 1.</summary>
        public int SchemaVersion { get; }

        /// <summary>Opaque payload text.</summary>
        public string Payload { get; }

        /// <summary>Wall-clock time of the write in milliseconds since the Unix epoch (UTC). Informational only.</summary>
        public long SavedAtUnixMs { get; }

        public SaveDocument(int schemaVersion, string payload, long savedAtUnixMs)
        {
            if (schemaVersion < 1) throw new ArgumentOutOfRangeException(nameof(schemaVersion), "Schema versions start at 1.");
            SchemaVersion = schemaVersion;
            Payload = payload ?? throw new ArgumentNullException(nameof(payload));
            SavedAtUnixMs = savedAtUnixMs;
        }

        public bool Equals(SaveDocument other) =>
            SchemaVersion == other.SchemaVersion && SavedAtUnixMs == other.SavedAtUnixMs && string.Equals(Payload, other.Payload, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is SaveDocument other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(SchemaVersion, Payload, SavedAtUnixMs);
    }

    /// <summary>Stable failure codes of <see cref="ISaveStore"/>. Messages carry the fix hint.</summary>
    public static class SaveErrors
    {
        public const string NotFound = "save.notFound";
        public const string Truncated = "save.corrupt.truncated";
        public const string ChecksumMismatch = "save.corrupt.checksum";
        public const string FutureVersion = "save.version.future";
        public const string MigrationMissing = "save.migration.missing";
        public const string MigrationFailed = "save.migration.failed";
        public const string IoFailure = "save.io";
        public const string Cancelled = "save.cancelled";
        public const string PayloadInvalid = "save.payload.invalid";

        // Added for online adapters (HttpSaveStore). Offline adapters never return them.

        /// <summary>The slot changed since it was last read (a stale revision); nothing was overwritten. Read it again, merge, retry.</summary>
        public const string Conflict = "save.conflict";

        /// <summary>The save is larger than the service accepts for one slot.</summary>
        public const string TooLarge = "save.too_large";

        /// <summary>The player already holds the maximum number of slots the service allows.</summary>
        public const string SlotLimit = "save.limit";

        /// <summary>Too many writes in a short time; wait and retry.</summary>
        public const string Rate = "save.rate";
    }

    /// <summary>
    /// Persists named save slots. Slots are StableIds. A read never merges: it returns exactly what the last successful
    /// write stored. Failures (missing slot, corruption, newer version) are Results with a fix hint, never silent defaults.
    /// Adapters: offline file store and in-memory store (persistence module); online adapters follow with the online programme.
    /// </summary>
    [ExtensionPoint("0.1")]
    public interface ISaveStore
    {
        /// <summary>Stores the document in the slot, replacing the previous content atomically (all or nothing).</summary>
        ValueTask<Result> WriteAsync(StableId slot, SaveDocument document, CancellationToken cancellationToken = default);

        /// <summary>Reads the slot. Failure code <see cref="SaveErrors.NotFound"/> when the slot has never been written.</summary>
        ValueTask<Result<SaveDocument>> ReadAsync(StableId slot, CancellationToken cancellationToken = default);

        /// <summary>True when the slot holds a save. Does not validate the content.</summary>
        ValueTask<Result<bool>> ExistsAsync(StableId slot, CancellationToken cancellationToken = default);

        /// <summary>Removes the slot. Deleting a missing slot succeeds.</summary>
        ValueTask<Result> DeleteAsync(StableId slot, CancellationToken cancellationToken = default);

        /// <summary>All slots that hold a save, ordered ordinally.</summary>
        ValueTask<Result<IReadOnlyList<StableId>>> ListSlotsAsync(CancellationToken cancellationToken = default);
    }
}
