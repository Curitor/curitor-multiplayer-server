using System;
using Curitor.Core.Abstractions;

namespace Curitor.Chat
{
    /// <summary>
    /// Chat configuration. Immutable; its own block (not part of GameSettings). <see cref="Enabled"/> is false by default: a disabled
    /// chat answers every call with <c>chat.disabled</c> and has no effect at all (no state touched, no strategy called).
    /// Use <see cref="With"/> to derive a changed copy. <see cref="Validate"/> names every offending value.
    /// </summary>
    public sealed class ChatSettings
    {
        public const int MaxLengthLimit = 2000;
        public const int RoomBufferSizeLimit = 10000;

        public static readonly StableId DefaultFilterId = new StableId("chat.filter.wordlist");
        public static readonly StableId DefaultRateLimitId = new StableId("chat.rate.token-bucket");

        public bool Enabled { get; }
        public int MaxLength { get; }
        public double MessagesPerSecond { get; }
        public int Burst { get; }
        public int RoomBufferSize { get; }
        public StableId FilterId { get; }
        public StableId RateLimitId { get; }

        public static ChatSettings Default { get; } = new ChatSettings();

        public ChatSettings(bool enabled = false, int maxLength = 200, double messagesPerSecond = 1.0, int burst = 5, int roomBufferSize = 200,
            StableId filterId = default, StableId rateLimitId = default)
        {
            Enabled = enabled;
            MaxLength = maxLength;
            MessagesPerSecond = messagesPerSecond;
            Burst = burst;
            RoomBufferSize = roomBufferSize;
            FilterId = filterId.IsEmpty ? DefaultFilterId : filterId;
            RateLimitId = rateLimitId.IsEmpty ? DefaultRateLimitId : rateLimitId;
        }

        public ChatSettings With(bool? enabled = null, int? maxLength = null, double? messagesPerSecond = null, int? burst = null, int? roomBufferSize = null,
            StableId? filterId = null, StableId? rateLimitId = null) =>
            new ChatSettings(enabled ?? Enabled, maxLength ?? MaxLength, messagesPerSecond ?? MessagesPerSecond, burst ?? Burst, roomBufferSize ?? RoomBufferSize,
                filterId ?? FilterId, rateLimitId ?? RateLimitId);

        public Result Validate()
        {
            if (MaxLength < 1 || MaxLength > MaxLengthLimit) return Fail(nameof(MaxLength), "1 to " + MaxLengthLimit, MaxLength);
            if (double.IsNaN(MessagesPerSecond) || MessagesPerSecond <= 0 || MessagesPerSecond > 100) return Fail(nameof(MessagesPerSecond), "above 0 up to 100", MessagesPerSecond);
            if (Burst < 1 || Burst > 100) return Fail(nameof(Burst), "1 to 100", Burst);
            if (RoomBufferSize < 1 || RoomBufferSize > RoomBufferSizeLimit) return Fail(nameof(RoomBufferSize), "1 to " + RoomBufferSizeLimit, RoomBufferSize);
            return Result.Success();
        }

        private static Result Fail(string field, string range, object actual) =>
            Result.Failure("chat.settings.invalid", "ChatSettings." + field + " must be " + range + " but is " + actual + ". Fix the value in the chat settings.");
    }
}
