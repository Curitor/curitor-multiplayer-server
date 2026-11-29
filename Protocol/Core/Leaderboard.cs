using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Curitor.Core.Abstractions
{
    /// <summary>Stable failure codes of <see cref="ILeaderboardPort"/> and <see cref="IRunVerifier"/> (ADR-0018). Messages carry the fix hint.</summary>
    public static class LeaderboardErrors
    {
        public const string PeriodInvalid = "leaderboard.period.invalid";
        public const string RulesVersion = "leaderboard.rules_version";
        public const string LogTooLarge = "leaderboard.log_too_large";
        public const string TooManySteps = "leaderboard.too_many_steps";
        public const string LogInvalid = "leaderboard.log_invalid";
        public const string IntentInvalid = "leaderboard.intent_invalid";
        public const string DeckNotAllowed = "leaderboard.deck_not_allowed";
        public const string DeckMismatch = "leaderboard.deck_mismatch";
        public const string RunUnfinished = "leaderboard.run_unfinished";
        public const string SeedMismatch = "leaderboard.seed_mismatch";
        public const string NoEntry = "leaderboard.no_entry";
        public const string Range = "leaderboard.range";
        public const string Submission = "leaderboard.submission.invalid";
        public const string StorageFailed = "leaderboard.storage";
    }

    /// <summary>A leaderboard period is a short label such as <c>2026-W48</c>. The port treats it as an opaque, bounded token.</summary>
    public static class LeaderboardPeriod
    {
        public const int MaxLength = 16;

        /// <summary>Letters, digits and '-', 1 to <see cref="MaxLength"/> characters.</summary>
        public static bool IsValid(string period)
        {
            if (string.IsNullOrEmpty(period) || period.Length > MaxLength) return false;
            for (int i = 0; i < period.Length; i++)
            {
                char c = period[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-';
                if (!ok) return false;
            }
            return true;
        }
    }

    /// <summary>One key/value pair of a score summary (depth, turns, hp ...). Keys are lowercase letters, digits, '.', '_' and '-'.</summary>
    public readonly struct ScoreEntry : IEquatable<ScoreEntry>
    {
        public string Key { get; }
        public long Value { get; }

        public ScoreEntry(string key, long value)
        {
            Key = key;
            Value = value;
        }

        public bool Equals(ScoreEntry other) => string.Equals(Key, other.Key, StringComparison.Ordinal) && Value == other.Value;
        public override bool Equals(object obj) => obj is ScoreEntry other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Key, Value);
    }

    /// <summary>
    /// A verified or claimed result. <see cref="Primary"/> (higher is better) orders the board, <see cref="Tiebreak"/> (higher is better)
    /// orders equal primaries, <see cref="Summary"/> is a small ordered list for display. The summary is bounded
    /// (<see cref="MaxSummaryEntries"/> entries, keys up to <see cref="MaxKeyLength"/> characters) so a board never stores unbounded data.
    /// </summary>
    public sealed class Score : IEquatable<Score>
    {
        public const int MaxSummaryEntries = 8;
        public const int MaxKeyLength = 24;

        private static readonly IReadOnlyList<ScoreEntry> NoSummary = Array.Empty<ScoreEntry>();

        public long Primary { get; }
        public long Tiebreak { get; }
        public IReadOnlyList<ScoreEntry> Summary { get; }

        public Score(long primary, long tiebreak, IReadOnlyList<ScoreEntry> summary = null)
        {
            Primary = primary;
            Tiebreak = tiebreak;
            if (summary == null || summary.Count == 0)
            {
                Summary = NoSummary;
                return;
            }
            if (summary.Count > MaxSummaryEntries)
                throw new ArgumentException("A score summary holds at most " + MaxSummaryEntries + " entries, got " + summary.Count + ".", nameof(summary));
            var copy = new ScoreEntry[summary.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                string key = summary[i].Key;
                if (!IsValidKey(key))
                    throw new ArgumentException("Invalid summary key '" + key + "'. Use 1 to " + MaxKeyLength + " characters of lowercase letters, digits, '.', '_' or '-'.", nameof(summary));
                copy[i] = summary[i];
            }
            Summary = copy;
        }

        public static bool IsValidKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength) return false;
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>Board order: negative when this score ranks better than <paramref name="other"/>.</summary>
        public int CompareRank(Score other)
        {
            if (other == null) return -1;
            int c = other.Primary.CompareTo(Primary);
            return c != 0 ? c : other.Tiebreak.CompareTo(Tiebreak);
        }

        public bool Equals(Score other)
        {
            if (other == null || Primary != other.Primary || Tiebreak != other.Tiebreak || Summary.Count != other.Summary.Count) return false;
            for (int i = 0; i < Summary.Count; i++) if (!Summary[i].Equals(other.Summary[i])) return false;
            return true;
        }

        public override bool Equals(object obj) => Equals(obj as Score);
        public override int GetHashCode() => HashCode.Combine(Primary, Tiebreak, Summary.Count);
    }

    /// <summary>
    /// A finished run as the client reports it. The board only trusts what <see cref="IRunVerifier"/> recomputes from
    /// <see cref="Seed"/>, <see cref="Deck"/> and <see cref="IntentLog"/>; <see cref="ClaimedScore"/> is for display and plausibility only.
    /// </summary>
    public sealed class RunSubmission
    {
        public StableId BoardId { get; }
        public string Period { get; }
        public ulong Seed { get; }
        /// <summary>The rule set the run was played with, for example <c>dungeon.run.v1</c>.</summary>
        public string RulesVersion { get; }
        public IReadOnlyList<StableId> Deck { get; }
        /// <summary>Compact binary log of the player's decisions in a product-defined format. Treat as read-only.</summary>
        public byte[] IntentLog { get; }
        public Score ClaimedScore { get; }

        public RunSubmission(StableId boardId, string period, ulong seed, string rulesVersion, IReadOnlyList<StableId> deck, byte[] intentLog, Score claimedScore = null)
        {
            if (boardId.IsEmpty) throw new ArgumentException("A submission needs a board id.", nameof(boardId));
            if (!LeaderboardPeriod.IsValid(period)) throw new ArgumentException("Invalid period '" + period + "'. Use up to " + LeaderboardPeriod.MaxLength + " letters, digits or '-', for example 2026-W48.", nameof(period));
            BoardId = boardId;
            Period = period;
            Seed = seed;
            RulesVersion = rulesVersion ?? string.Empty;
            Deck = deck ?? throw new ArgumentNullException(nameof(deck));
            IntentLog = intentLog ?? throw new ArgumentNullException(nameof(intentLog));
            ClaimedScore = claimedScore;
        }

        public RunSubmission With(string rulesVersion = null, byte[] intentLog = null, Score claimedScore = null, IReadOnlyList<StableId> deck = null, ulong? seed = null)
            => new RunSubmission(BoardId, Period, seed ?? Seed, rulesVersion ?? RulesVersion, deck ?? Deck, intentLog ?? IntentLog, claimedScore ?? ClaimedScore);
    }

    /// <summary>One line of a board: rank (1 is best), the player and the verified score.</summary>
    public sealed class LeaderboardEntry
    {
        public int Rank { get; }
        public string PlayerId { get; }
        public Score Score { get; }

        public LeaderboardEntry(int rank, string playerId, Score score)
        {
            if (rank < 1) throw new ArgumentOutOfRangeException(nameof(rank), "Ranks start at 1.");
            Rank = rank;
            PlayerId = playerId ?? string.Empty;
            Score = score ?? throw new ArgumentNullException(nameof(score));
        }
    }

    /// <summary>
    /// Pure replay of a run: same submission, same score, on client and server (ADR-0018). No clock, files, network or randomness except
    /// the seed. Implemented by the product that owns the rules.
    /// </summary>
    [ExtensionPoint("0.1")]
    public interface IRunVerifier
    {
        /// <summary>The rule set this verifier replays. A submission with another version is rejected with <see cref="LeaderboardErrors.RulesVersion"/>.</summary>
        string RulesVersion { get; }

        /// <summary>Replays the run and returns the recomputed score. <see cref="RunSubmission.ClaimedScore"/> is never read.</summary>
        Result<Score> Verify(RunSubmission submission);
    }

    /// <summary>
    /// Leaderboards with replay verification (ADR-0018). A board is a StableId, a period a short label such as <c>2026-W48</c>.
    /// Adapters: offline (own runs, same verifier) and online (server verifies by replay). Entries carry only verified scores.
    /// </summary>
    [ExtensionPoint("0.1")]
    public interface ILeaderboardPort
    {
        /// <summary>The seed every player uses for the board in the period. Offline a fixed derivation, online issued by the server.</summary>
        ValueTask<Result<ulong>> GetSeedAsync(StableId boardId, string period, CancellationToken cancellationToken = default);

        /// <summary>Verifies the run by replay and enters the verified score. Returns the entry with its rank. Rejected runs change nothing.</summary>
        ValueTask<Result<LeaderboardEntry>> SubmitAsync(RunSubmission submission, CancellationToken cancellationToken = default);

        /// <summary>Entries best first, <paramref name="count"/> from 1 to <see cref="LeaderboardLimits.MaxPageSize"/>, <paramref name="offset"/> from 0.</summary>
        ValueTask<Result<IReadOnlyList<LeaderboardEntry>>> GetEntriesAsync(StableId boardId, string period, int offset, int count, CancellationToken cancellationToken = default);

        /// <summary>The caller's best entry, or failure <see cref="LeaderboardErrors.NoEntry"/>.</summary>
        ValueTask<Result<LeaderboardEntry>> GetOwnBestAsync(StableId boardId, string period, CancellationToken cancellationToken = default);
    }

    public static class LeaderboardLimits
    {
        public const int MaxPageSize = 100;
    }
}
