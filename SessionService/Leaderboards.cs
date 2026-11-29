using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Curitor.Core.Abstractions;
using Curitor.Identity;
using Curitor.Multiplayer;

namespace Curitor.SessionService;

// The contract types (IRunVerifier, RunSubmission, Score, ScoreEntry, LeaderboardErrors) are the leaderboard contract of Curitor.Core.Abstractions
// (Protocol/Core/Leaderboard.cs, ADR-0018). A verifier written for the game's offline adapter runs here unchanged.

/// <summary>Optional leaderboards with replay verification (section "leaderboards", ADR-0018). Off by default: a disabled service answers 404 lb.disabled and keeps no state.</summary>
public sealed class LeaderboardsSection
{
    public bool Enabled { get; set; }
    /// <summary>RulesVersion of the verifier that judges new runs (for example "dungeon.run.v1"). Register the verifier with ServiceHost.StartAsync(verifiers: ...).</summary>
    public string Verifier { get; set; } = "";
    /// <summary>Secret for the weekly seed (HMAC). Set it with the environment variable CURITOR_leaderboards__seedSecret, never in a file you share.</summary>
    public string SeedSecret { get; set; } = "";
    /// <summary>Board ids (StableIds) this service accepts.</summary>
    public List<string> Boards { get; set; } = new();
    /// <summary>Verifier assemblies to load, as "plugins/&lt;file&gt;.dll" (see <see cref="VerifierPlugins"/>). Empty: you register verifiers in code with ServiceHost.StartAsync(verifiers: ...).</summary>
    public List<string> VerifierAssemblies { get; set; } = new();
    /// <summary>Largest intent log in bytes; checked before anything is parsed or replayed.</summary>
    public int MaxIntentLogBytes { get; set; } = 65536;
    public int MaxDeckEntries { get; set; } = 100;
    /// <summary>Runs one player may submit per minute.</summary>
    public int SubmitsPerMinute { get; set; } = 6;
    /// <summary>Wall-clock limit of one replay; a run that needs longer is rejected.</summary>
    public double VerifyTimeoutSeconds { get; set; } = 5;
    /// <summary>Replays that run at the same time.</summary>
    public int MaxConcurrentVerifies { get; set; } = 2;
    /// <summary>Runs that may wait for a replay slot; more are answered 503 lb.busy.</summary>
    public int QueueLimit { get; set; } = 8;
    /// <summary>Entries kept per board and period (the best ones).</summary>
    public int MaxEntriesPerPeriod { get; set; } = 10000;
}

/// <summary>Codes only the service can produce. Checks that the contract already names use <see cref="LeaderboardErrors"/>.</summary>
public static class LeaderboardServiceErrors
{
    public const string Disabled = "lb.disabled";
    public const string BoardUnknown = "lb.board.unknown";
    public const string PeriodClosed = "lb.period.closed";
    public const string Timeout = "lb.run.timeout";
    public const string Rate = "lb.rate";
    public const string Busy = "lb.busy";
    /// <summary>The verifier refused the run and gave no code of its own.</summary>
    public const string Rejected = "lb.run.rejected";
}

/// <summary>Gives the seed of a board and period. Extension point.</summary>
public interface ISeedSource
{
    ulong SeedFor(string boardId, string period);
}

/// <summary>HMAC-SHA256 of the server secret over "boardId|period", first eight bytes. The client cannot compute it before the server gives it out.</summary>
public sealed class HmacSeedSource : ISeedSource
{
    private readonly byte[] _key;
    public HmacSeedSource(string secret) { _key = Encoding.UTF8.GetBytes(secret ?? ""); }

    public ulong SeedFor(string boardId, string period)
    {
        using var h = new HMACSHA256(_key);
        var hash = h.ComputeHash(Encoding.UTF8.GetBytes(boardId + "|" + period));
        return BitConverter.ToUInt64(hash, 0);
    }
}

/// <summary>What a store keeps per player, board and period: only the verified score.</summary>
public sealed class StoredEntry
{
    public string Player { get; set; }
    public long Primary { get; set; }
    public long Tiebreak { get; set; }
    public List<KeyValuePair<string, long>> Summary { get; set; } = new();
    public long SubmittedAtUnixMs { get; set; }
}

/// <summary>Stores the best entry per player, board and period. Extension point; the reference stores are in memory and in one JSON file per board and period.</summary>
public interface ILeaderboardStore
{
    /// <summary>Keeps the entry when it beats the player's stored one (or there is none). Returns true when it was stored.</summary>
    ValueTask<bool> SubmitAsync(string boardId, string period, StoredEntry entry, int maxEntries, CancellationToken ct);
    ValueTask<IReadOnlyList<StoredEntry>> ListAsync(string boardId, string period, CancellationToken ct);
}

public static class LeaderboardOrder
{
    public static bool Beats(StoredEntry a, StoredEntry b) =>
        a.Primary != b.Primary ? a.Primary > b.Primary : a.Tiebreak > b.Tiebreak;

    public static List<StoredEntry> Sort(IEnumerable<StoredEntry> entries) =>
        entries.OrderByDescending(e => e.Primary).ThenByDescending(e => e.Tiebreak).ThenBy(e => e.SubmittedAtUnixMs).ThenBy(e => e.Player, StringComparer.Ordinal).ToList();
}

public sealed class MemoryLeaderboardStore : ILeaderboardStore
{
    private readonly Dictionary<string, Dictionary<string, StoredEntry>> _boards = new();
    private readonly object _lock = new();

    public ValueTask<bool> SubmitAsync(string boardId, string period, StoredEntry entry, int maxEntries, CancellationToken ct)
    {
        lock (_lock)
        {
            string key = boardId + "|" + period;
            if (!_boards.TryGetValue(key, out var map)) _boards[key] = map = new Dictionary<string, StoredEntry>();
            return new ValueTask<bool>(Put(map, entry, maxEntries));
        }
    }

    internal static bool Put(Dictionary<string, StoredEntry> map, StoredEntry entry, int maxEntries)
    {
        if (map.TryGetValue(entry.Player, out var own) && !LeaderboardOrder.Beats(entry, own)) return false;
        if (own == null && map.Count >= maxEntries)
        {
            var worst = LeaderboardOrder.Sort(map.Values)[^1];
            if (!LeaderboardOrder.Beats(entry, worst)) return false;
            map.Remove(worst.Player);
        }
        map[entry.Player] = entry;
        return true;
    }

    public ValueTask<IReadOnlyList<StoredEntry>> ListAsync(string boardId, string period, CancellationToken ct)
    {
        lock (_lock)
            return new ValueTask<IReadOnlyList<StoredEntry>>(_boards.TryGetValue(boardId + "|" + period, out var map) ? LeaderboardOrder.Sort(map.Values) : new List<StoredEntry>());
    }
}

/// <summary>One JSON file per board and period in <c>&lt;dataFolder&gt;/leaderboards/</c>, rewritten atomically. Nothing is created until the first entry. Fine for the reference scale; replace it behind <see cref="ILeaderboardStore"/> for more.</summary>
public sealed class FileLeaderboardStore : ILeaderboardStore
{
    private readonly string _folder;
    private readonly object _lock = new();

    public FileLeaderboardStore(string dataFolder) { _folder = Path.Combine(dataFolder, "leaderboards"); }

    private string PathOf(string boardId, string period) => Path.Combine(_folder, boardId + "_" + period + ".json");

    private Dictionary<string, StoredEntry> Read(string path)
    {
        if (!File.Exists(path)) return new Dictionary<string, StoredEntry>();
        var rows = JsonSerializer.Deserialize<List<StoredEntry>>(File.ReadAllText(path)) ?? new List<StoredEntry>();
        return rows.ToDictionary(r => r.Player);
    }

    public ValueTask<bool> SubmitAsync(string boardId, string period, StoredEntry entry, int maxEntries, CancellationToken ct)
    {
        lock (_lock)
        {
            var path = PathOf(boardId, period);
            var map = Read(path);
            if (!MemoryLeaderboardStore.Put(map, entry, maxEntries)) return new ValueTask<bool>(false);
            Directory.CreateDirectory(_folder);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(LeaderboardOrder.Sort(map.Values)));
            File.Move(temp, path, true);
            return new ValueTask<bool>(true);
        }
    }

    public ValueTask<IReadOnlyList<StoredEntry>> ListAsync(string boardId, string period, CancellationToken ct)
    {
        lock (_lock)
            return new ValueTask<IReadOnlyList<StoredEntry>>(LeaderboardOrder.Sort(Read(PathOf(boardId, period)).Values));
    }
}

public sealed class SubmitOutcome
{
    public Score Score { get; init; }
    public bool Stored { get; init; }
    public int Rank { get; init; }
    public bool ClaimMatches { get; init; }
}

/// <summary>The body of POST /leaderboards/{board}/runs after parsing; the service turns it into a <see cref="RunSubmission"/> once the cheap checks passed.</summary>
public sealed class RunRequest
{
    public string BoardId { get; init; }
    public string Period { get; init; }
    public ulong Seed { get; init; }
    public string RulesVersion { get; init; }
    public IReadOnlyList<string> Deck { get; init; } = Array.Empty<string>();
    public byte[] IntentLog { get; init; } = Array.Empty<byte>();
    public long ClaimedScore { get; init; }
}

public sealed class LeaderboardService
{
    private readonly LeaderboardsSection _config;
    private readonly IRunVerifier _verifier;
    private readonly ISeedSource _seeds;
    private readonly ILeaderboardStore _store;
    private readonly TimeProvider _time;
    private readonly MinuteLimiter _limit;
    private readonly SemaphoreSlim _slots;
    private int _waiting;

    public bool Enabled => _config.Enabled;
    public int MaxBodyBytes => _config.MaxIntentLogBytes * 2 + _config.MaxDeckEntries * 80 + 4096;

    internal LeaderboardService(LeaderboardsSection config, IRunVerifier verifier, ISeedSource seeds, ILeaderboardStore store, TimeProvider time)
    {
        _config = config;
        _verifier = verifier;
        _seeds = seeds;
        _store = store;
        _time = time;
        _limit = new MinuteLimiter(Math.Max(1, config.SubmitsPerMinute), time);
        _slots = new SemaphoreSlim(Math.Max(1, config.MaxConcurrentVerifies));
    }

    public static Error DisabledError() =>
        new Error(LeaderboardServiceErrors.Disabled, "Leaderboards are off. Set \"leaderboards\": { \"enabled\": true, \"verifier\": ..., \"boards\": [...] } in server-config.json, register a verifier and restart. Needs auth.");

    /// <summary>ISO 8601 week of a moment, for example "2026-W48" (weeks start on Monday, UTC).</summary>
    public static string PeriodOf(DateTimeOffset moment)
    {
        var d = moment.UtcDateTime;
        int week = ISOWeek.GetWeekOfYear(d);
        return ISOWeek.GetYear(d).ToString("D4", CultureInfo.InvariantCulture) + "-W" + week.ToString("D2", CultureInfo.InvariantCulture);
    }

    public static bool TryParsePeriod(string period, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (period == null || period.Length != 8 || period[4] != '-' || period[5] != 'W') return false;
        if (!int.TryParse(period.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int year)
            || !int.TryParse(period.AsSpan(6, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int week)) return false;
        if (year < 2000 || year > 2200 || week < 1 || week > ISOWeek.GetWeeksInYear(year)) return false;
        start = new DateTimeOffset(ISOWeek.ToDateTime(year, week, DayOfWeek.Monday), TimeSpan.Zero);
        end = start.AddDays(7);
        return true;
    }

    public string CurrentPeriod => PeriodOf(_time.GetUtcNow());

    public Error? CheckBoard(string boardId) =>
        _config.Boards.Contains(boardId) ? (Error?)null : new Error(LeaderboardServiceErrors.BoardUnknown, "Board '" + boardId + "' is not listed in leaderboards.boards.");

    public Result<(string Period, ulong Seed, DateTimeOffset Start, DateTimeOffset End)> Seed(string boardId)
    {
        var bad = CheckBoard(boardId);
        if (bad.HasValue) return Result<(string, ulong, DateTimeOffset, DateTimeOffset)>.Failure(bad.Value);
        string period = CurrentPeriod;
        TryParsePeriod(period, out var start, out var end);
        return Result<(string, ulong, DateTimeOffset, DateTimeOffset)>.Success((period, _seeds.SeedFor(boardId, period), start, end));
    }

    public async Task<Result<SubmitOutcome>> SubmitAsync(IdentityId player, RunRequest run, CancellationToken ct)
    {
        static Result<SubmitOutcome> Fail(string code, string message) => Result<SubmitOutcome>.Failure(code, message);
        var bad = CheckBoard(run.BoardId);
        if (bad.HasValue) return Result<SubmitOutcome>.Failure(bad.Value);
        if (!_limit.TryAcquire(player.Value)) return Fail(LeaderboardServiceErrors.Rate, "Too many runs from this player. Wait a minute (leaderboards.submitsPerMinute).");
        if (!TryParsePeriod(run.Period, out _, out _)) return Fail(LeaderboardErrors.PeriodInvalid, "period must look like 2026-W48.");
        if (run.Period != CurrentPeriod) return Fail(LeaderboardServiceErrors.PeriodClosed, "Only the current period (" + CurrentPeriod + ") takes runs.");
        if (run.IntentLog == null || run.IntentLog.Length == 0) return Fail(LeaderboardErrors.Submission, "intentLog is empty.");
        if (run.IntentLog.Length > _config.MaxIntentLogBytes) return Fail(LeaderboardErrors.LogTooLarge, "intentLog has " + run.IntentLog.Length + " bytes; the limit is leaderboards.maxIntentLogBytes (" + _config.MaxIntentLogBytes + ").");
        if (run.Deck == null || run.Deck.Count > _config.MaxDeckEntries || run.Deck.Any(id => !StableId.IsValid(id)))
            return Fail(LeaderboardErrors.Submission, "deck must hold at most " + _config.MaxDeckEntries + " valid ids.");
        if (run.RulesVersion != _verifier.RulesVersion) return Fail(LeaderboardErrors.RulesVersion, "The game and the server use different rules versions (client '" + run.RulesVersion + "', server '" + _verifier.RulesVersion + "'). Update the game, or redeploy the verifier and its content on the server.");
        if (run.Seed != _seeds.SeedFor(run.BoardId, run.Period)) return Fail(LeaderboardErrors.SeedMismatch, "The seed is not the seed of this board and period. Fetch it from GET /leaderboards/{board}/seed.");

        RunSubmission submission;
        try
        {
            submission = new RunSubmission(new StableId(run.BoardId), run.Period, run.Seed, run.RulesVersion, run.Deck.Select(id => new StableId(id)).ToList(), run.IntentLog, new Score(run.ClaimedScore, 0));
        }
        catch (ArgumentException e) { return Fail(LeaderboardErrors.Submission, e.Message); }

        if (Interlocked.Increment(ref _waiting) > _config.QueueLimit + _config.MaxConcurrentVerifies)
        {
            Interlocked.Decrement(ref _waiting);
            return Fail(LeaderboardServiceErrors.Busy, "Too many runs are being checked. Try again in a moment (leaderboards.queueLimit).");
        }
        Score score;
        try
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var task = Task.Run(() =>
                {
                    try { return _verifier.Verify(submission); }
                    catch (Exception e) { return Result<Score>.Failure(LeaderboardServiceErrors.Rejected, "The replay failed: " + e.GetType().Name + "."); }
                }, CancellationToken.None);
                if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(Math.Max(0.1, _config.VerifyTimeoutSeconds)), ct)).ConfigureAwait(false) != task)
                {
                    ct.ThrowIfCancellationRequested();
                    return Fail(LeaderboardServiceErrors.Timeout, "The replay took longer than leaderboards.verifyTimeoutSeconds; the run was dropped.");
                }
                var r = await task.ConfigureAwait(false);
                if (r.IsFailure)
                    return r.Error.Code.StartsWith("leaderboard.", StringComparison.Ordinal)
                        ? Fail(r.Error.Code, r.Error.Message)
                        : Fail(LeaderboardServiceErrors.Rejected, r.Error.Message + " (" + r.Error.Code + ")");
                score = r.Value;
            }
            finally { _slots.Release(); }
        }
        finally { Interlocked.Decrement(ref _waiting); }

        var entry = new StoredEntry
        {
            Player = player.Value, Primary = score.Primary, Tiebreak = score.Tiebreak, SubmittedAtUnixMs = _time.GetUtcNow().ToUnixTimeMilliseconds(),
            Summary = score.Summary.Select(s => new KeyValuePair<string, long>(s.Key, s.Value)).ToList()
        };
        bool stored = await _store.SubmitAsync(run.BoardId, run.Period, entry, _config.MaxEntriesPerPeriod, ct).ConfigureAwait(false);
        var list = await _store.ListAsync(run.BoardId, run.Period, ct).ConfigureAwait(false);
        int rank = 0;
        for (int i = 0; i < list.Count; i++) if (list[i].Player == player.Value) { rank = i + 1; break; }
        return Result<SubmitOutcome>.Success(new SubmitOutcome { Score = score, Stored = stored, Rank = rank, ClaimMatches = run.ClaimedScore == score.Primary });
    }

    /// <summary>Entries of a board and period, best first. The caller shows players as a short hash (<see cref="PublicId"/>), never as the identity id.</summary>
    public async Task<Result<IReadOnlyList<StoredEntry>>> EntriesAsync(string boardId, string period, CancellationToken ct)
    {
        var bad = CheckBoard(boardId);
        if (bad.HasValue) return Result<IReadOnlyList<StoredEntry>>.Failure(bad.Value);
        if (!TryParsePeriod(period, out _, out _)) return Result<IReadOnlyList<StoredEntry>>.Failure(LeaderboardErrors.PeriodInvalid, "period must look like 2026-W48.");
        return Result<IReadOnlyList<StoredEntry>>.Success(await _store.ListAsync(boardId, period, ct).ConfigureAwait(false));
    }

    public static string PublicId(string player)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(player));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }
}
