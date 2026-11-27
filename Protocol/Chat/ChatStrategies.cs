using System;
using System.Collections.Generic;
using Curitor.Core.Abstractions;
using Curitor.Data;

namespace Curitor.Chat
{
    /// <summary>Decides whether a free-text message may be posted (ADR-0009 strategy, selected by <see cref="ChatSettings.FilterId"/>).</summary>
    [ExtensionPoint("0.1")]
    public interface IChatFilter : IStrategy
    {
        /// <summary>True when the text may be posted. On false <paramref name="reason"/> names the rule that rejected it (shown to the sender).</summary>
        bool IsAllowed(string text, out string reason);
    }

    /// <summary>Decides whether a sender may post now (strategy, selected by <see cref="ChatSettings.RateLimitId"/>). May keep per-sender state; time comes from the injected clock.</summary>
    [ExtensionPoint("0.1")]
    public interface IRateLimitPolicy : IStrategy
    {
        /// <summary>Consumes one message of the sender's allowance. False when the sender is over the limit; nothing is consumed then.</summary>
        bool TryAcquire(string senderKey, IClock clock);
    }

    /// <summary>A set of predefined messages ("good game", "need help") addressed by StableId. Texts are defaults; clients may localize by id.</summary>
    [ExtensionPoint("0.1")]
    public interface IQuickMessageSet : IStrategy
    {
        bool TryGetText(StableId quickId, out string text);
    }

    /// <summary>Receives member reports. The reference sink collects them in memory; a buyer attaches a log, a webhook or a moderation queue.</summary>
    [ExtensionPoint("0.1")]
    public interface IReportSink : IStrategy
    {
        void Accept(in ChatReport report);
    }

    /// <summary>Reference filter: rejects texts containing a listed word (case-insensitive, whole words, split at anything that is not a letter or digit). The list is data.</summary>
    public sealed class WordListFilter : IChatFilter
    {
        private readonly HashSet<string> _words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public StableId Id { get; }
        public int WordCount => _words.Count;

        public WordListFilter(IEnumerable<string> words, StableId id = default)
        {
            Id = id.IsEmpty ? ChatSettings.DefaultFilterId : id;
            if (words == null) return;
            foreach (string w in words)
            {
                if (!string.IsNullOrWhiteSpace(w)) _words.Add(w.Trim());
            }
        }

        public bool IsAllowed(string text, out string reason)
        {
            reason = null;
            if (string.IsNullOrEmpty(text) || _words.Count == 0) return true;
            int start = -1;
            for (int i = 0; i <= text.Length; i++)
            {
                bool inWord = i < text.Length && char.IsLetterOrDigit(text[i]);
                if (inWord && start < 0) start = i;
                if (!inWord && start >= 0)
                {
                    if (_words.Contains(text.Substring(start, i - start)))
                    {
                        reason = "The message contains a word that is not allowed in this chat.";
                        return false;
                    }
                    start = -1;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// Reference rate limit: each sender has a bucket of <see cref="ChatSettings.Burst"/> messages that refills with
    /// <see cref="ChatSettings.MessagesPerSecond"/> per clock second. Time is read from the injected clock only.
    /// </summary>
    public sealed class TokenBucketRateLimit : IRateLimitPolicy
    {
        private struct Bucket
        {
            public double Tokens;
            public double LastSeconds;
        }

        private readonly double _perSecond;
        private readonly double _capacity;
        private readonly Dictionary<string, Bucket> _buckets = new Dictionary<string, Bucket>();

        public StableId Id { get; }

        public TokenBucketRateLimit(double messagesPerSecond, int burst, StableId id = default)
        {
            if (messagesPerSecond <= 0 || double.IsNaN(messagesPerSecond)) throw new ArgumentOutOfRangeException(nameof(messagesPerSecond), "Must be above 0.");
            if (burst < 1) throw new ArgumentOutOfRangeException(nameof(burst), "Must be at least 1.");
            _perSecond = messagesPerSecond;
            _capacity = burst;
            Id = id.IsEmpty ? ChatSettings.DefaultRateLimitId : id;
        }

        public TokenBucketRateLimit(ChatSettings settings) : this(settings.MessagesPerSecond, settings.Burst, settings.RateLimitId) { }

        public bool TryAcquire(string senderKey, IClock clock)
        {
            double now = clock.Tick * clock.TickSeconds;
            if (!_buckets.TryGetValue(senderKey, out Bucket b)) b = new Bucket { Tokens = _capacity, LastSeconds = now };
            double elapsed = now - b.LastSeconds;
            if (elapsed > 0)
            {
                b.Tokens = Math.Min(_capacity, b.Tokens + elapsed * _perSecond);
                b.LastSeconds = now;
            }
            bool ok = b.Tokens >= 1.0;
            if (ok) b.Tokens -= 1.0;
            _buckets[senderKey] = b;
            return ok;
        }
    }

    /// <summary>Quick messages from a fixed table.</summary>
    public sealed class StaticQuickMessageSet : IQuickMessageSet
    {
        private readonly Dictionary<StableId, string> _texts = new Dictionary<StableId, string>();

        public StableId Id { get; }
        public int Count => _texts.Count;

        public StaticQuickMessageSet(StableId id, IEnumerable<KeyValuePair<StableId, string>> messages)
        {
            if (id.IsEmpty) throw new ArgumentException("A quick message set needs an id such as 'chat.quick.default'.", nameof(id));
            Id = id;
            if (messages == null) return;
            foreach (var kv in messages) _texts[kv.Key] = kv.Value ?? string.Empty;
        }

        public bool TryGetText(StableId quickId, out string text) => _texts.TryGetValue(quickId, out text);
    }

    /// <summary>Reference sink: keeps reports in memory (tests, demos). Not thread safe.</summary>
    public sealed class InMemoryReportSink : IReportSink
    {
        private readonly List<ChatReport> _reports = new List<ChatReport>();

        public StableId Id { get; }
        public IReadOnlyList<ChatReport> Reports => _reports;

        public InMemoryReportSink(StableId id = default)
        {
            Id = id.IsEmpty ? new StableId("chat.report.memory") : id;
        }

        public void Accept(in ChatReport report) => _reports.Add(report);
    }

    /// <summary>Registers the reference filter and rate limit for the given settings. A buyer adds own strategies with another <see cref="IModuleInstaller"/>.</summary>
    public sealed class ChatModuleInstaller : IModuleInstaller
    {
        private readonly ChatSettings _settings;
        private readonly IEnumerable<string> _blockedWords;

        public ChatModuleInstaller(ChatSettings settings, IEnumerable<string> blockedWords = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _blockedWords = blockedWords;
        }

        public Result Install(ModuleRegistry registry)
        {
            Result valid = _settings.Validate();
            if (valid.IsFailure) return valid;
            Result r = registry.Strategies<IChatFilter>().Register(new WordListFilter(_blockedWords));
            if (r.IsFailure) return r;
            return registry.Strategies<IRateLimitPolicy>().Register(new TokenBucketRateLimit(_settings));
        }
    }
}
