using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Curitor.Core.Abstractions;
using Curitor.Data;

namespace Curitor.Chat
{
    /// <summary>
    /// Offline <see cref="IChatPort"/>: rooms live only in memory on this device (ring buffer per room, nothing persisted). Same rules as the
    /// server: membership, length, rate limit, filter, duplicate protection. Used by tests, demos and single-player. When
    /// <see cref="ChatSettings.Enabled"/> is false every call returns <c>chat.disabled</c> and nothing is touched: no room, no buffer, no strategy call.
    /// Order of checks: disabled, member, request shape, duplicate, rate limit, filter. A retry of an already posted message costs no allowance;
    /// a filtered message does. Thread safe.
    /// </summary>
    public sealed class LocalChat : IChatPort
    {
        private sealed class Room
        {
            public readonly HashSet<string> Members = new HashSet<string>(StringComparer.Ordinal);
            public readonly ChatMessage[] Buffer;
            public readonly HashSet<string> ClientIds = new HashSet<string>(StringComparer.Ordinal);
            public int Head;      // index of the oldest kept message
            public int Count;
            public long NextId = 1;

            public Room(int size) { Buffer = new ChatMessage[size]; }

            public ChatMessage At(int i) => Buffer[(Head + i) % Buffer.Length];
        }

        private readonly object _gate = new object();
        private readonly Dictionary<ChatRoomId, Room> _rooms = new Dictionary<ChatRoomId, Room>();
        private readonly ChatSettings _settings;
        private readonly IClock _clock;
        private readonly IChatFilter _filter;
        private readonly IRateLimitPolicy _rate;
        private readonly IReadOnlyList<IQuickMessageSet> _quickSets;
        private readonly IReportSink _sink;

        public ChatSettings Settings => _settings;
        public bool Enabled => _settings.Enabled;

        public LocalChat(ChatSettings settings, IClock clock, IChatFilter filter, IRateLimitPolicy rateLimit,
            IReadOnlyList<IQuickMessageSet> quickMessages = null, IReportSink reportSink = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            Result valid = settings.Validate();
            if (valid.IsFailure) throw new ArgumentException(valid.Error.ToString(), nameof(settings));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _filter = filter ?? throw new ArgumentNullException(nameof(filter));
            _rate = rateLimit ?? throw new ArgumentNullException(nameof(rateLimit));
            _quickSets = quickMessages ?? Array.Empty<IQuickMessageSet>();
            _sink = reportSink;
        }

        /// <summary>Builds the chat from the strategies the settings name. Fails (never throws) when a named strategy is not registered.</summary>
        public static Result<LocalChat> Create(ChatSettings settings, IClock clock, ModuleRegistry registry, IReportSink reportSink = null)
        {
            if (settings == null || clock == null || registry == null) return Result<LocalChat>.Failure("chat.invalid", "Settings, clock and registry are required.");
            Result valid = settings.Validate();
            if (valid.IsFailure) return Result<LocalChat>.Failure(valid.Error);
            Result<IChatFilter> filter = registry.Strategies<IChatFilter>().Get(settings.FilterId);
            if (filter.IsFailure) return Result<LocalChat>.Failure(filter.Error);
            Result<IRateLimitPolicy> rate = registry.Strategies<IRateLimitPolicy>().Get(settings.RateLimitId);
            if (rate.IsFailure) return Result<LocalChat>.Failure(rate.Error);
            StrategyRegistry<IQuickMessageSet> quickRegistry = registry.Strategies<IQuickMessageSet>();
            var quick = new List<IQuickMessageSet>(quickRegistry.Count);
            for (int i = 0; i < quickRegistry.Ids.Count; i++)
            {
                if (quickRegistry.TryGet(quickRegistry.Ids[i], out IQuickMessageSet set)) quick.Add(set);
            }
            return Result<LocalChat>.Success(new LocalChat(settings, clock, filter.Value, rate.Value, quick, reportSink));
        }

        /// <summary>Adds a member to a room (creating the room). Online, lobby membership does this; offline, the host calls it.</summary>
        public Result AddMember(ChatRoomId room, string memberId)
        {
            if (!_settings.Enabled) return Disabled();
            if (room.IsEmpty || string.IsNullOrEmpty(memberId) || memberId.Length > ChatSender.MaxIdLength)
                return Result.Failure(ChatErrors.InvalidRequest, "A room id and a member id (1 to " + ChatSender.MaxIdLength + " characters) are required.");
            lock (_gate)
            {
                if (!_rooms.TryGetValue(room, out Room r))
                {
                    r = new Room(_settings.RoomBufferSize);
                    _rooms.Add(room, r);
                }
                r.Members.Add(memberId);
            }
            return Result.Success();
        }

        /// <summary>Removes a member. False when he was none (or chat is disabled).</summary>
        public bool RemoveMember(ChatRoomId room, string memberId)
        {
            if (!_settings.Enabled) return false;
            lock (_gate) return _rooms.TryGetValue(room, out Room r) && r.Members.Remove(memberId);
        }

        /// <summary>Drops the room and its messages (the lobby ended). False when there was none.</summary>
        public bool CloseRoom(ChatRoomId room)
        {
            if (!_settings.Enabled) return false;
            lock (_gate) return _rooms.Remove(room);
        }

        /// <summary>Messages currently kept in the room. 0 for an unknown room or a disabled chat. For diagnostics and tests.</summary>
        public int StoredCount(ChatRoomId room)
        {
            lock (_gate) return _rooms.TryGetValue(room, out Room r) ? r.Count : 0;
        }

        public int RoomCount { get { lock (_gate) return _rooms.Count; } }

        public Task<Result<ChatMessage>> SendAsync(ChatSendRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Send(request));

        public Task<Result<IReadOnlyList<ChatMessage>>> ReceiveAsync(ChatRoomId room, ChatSender member, long afterId, int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult(Receive(room, member, afterId, limit));

        public Task<Result> ReportAsync(ChatRoomId room, ChatSender reporter, long messageId, string reason, CancellationToken cancellationToken = default) =>
            Task.FromResult(Report(room, reporter, messageId, reason));

        private Result<ChatMessage> Send(ChatSendRequest q)
        {
            if (!_settings.Enabled) return Result<ChatMessage>.Failure(ChatErrors.Disabled, DisabledText);
            if (q.Room.IsEmpty || !q.Sender.IsValid)
                return Result<ChatMessage>.Failure(ChatErrors.InvalidRequest, "A send request needs a room id and a sender with an id (1 to " + ChatSender.MaxIdLength + " characters).");
            lock (_gate)
            {
                if (!_rooms.TryGetValue(q.Room, out Room room) || !room.Members.Contains(q.Sender.Id))
                    return Result<ChatMessage>.Failure(ChatErrors.NotMember, "Sender '" + q.Sender.Id + "' is not a member of room '" + q.Room + "'. Join the lobby first.");

                bool quick = !q.QuickId.IsEmpty;
                string text;
                if (quick)
                {
                    if (!string.IsNullOrEmpty(q.Text)) return Result<ChatMessage>.Failure(ChatErrors.InvalidRequest, "Send either text or a quick message id, not both.");
                    if (!TryQuickText(q.QuickId, out text)) return Result<ChatMessage>.Failure(ChatErrors.UnknownQuickMessage, "No quick message '" + q.QuickId + "' in the registered sets. Register a set with an IModuleInstaller.");
                }
                else
                {
                    text = q.Text;
                    if (string.IsNullOrWhiteSpace(text)) return Result<ChatMessage>.Failure(ChatErrors.Empty, "The message is empty. Write some text or send a quick message.");
                    if (text.Length > _settings.MaxLength) return Result<ChatMessage>.Failure(ChatErrors.TooLong, "The message has " + text.Length + " characters; the limit is " + _settings.MaxLength + ".");
                }

                string dedupeKey = null;
                if (q.ClientMessageId.Length > 0)
                {
                    dedupeKey = q.Sender.Id + "\n" + q.ClientMessageId;
                    if (room.ClientIds.Contains(dedupeKey)) return Result<ChatMessage>.Failure(ChatErrors.Duplicate, "Message id '" + q.ClientMessageId + "' was already posted by this sender. Use a new id for a new message.");
                }

                if (!_rate.TryAcquire(q.Sender.Id, _clock))
                    return Result<ChatMessage>.Failure(ChatErrors.Rate, "Too many messages; the limit is " + _settings.MessagesPerSecond + " per second with a burst of " + _settings.Burst + ". Wait a moment.");

                if (!quick && !_filter.IsAllowed(text, out string reason))
                    return Result<ChatMessage>.Failure(ChatErrors.Filtered, string.IsNullOrEmpty(reason) ? "The message was rejected by the chat filter." : reason);

                var message = new ChatMessage(room.NextId++, q.Room, q.Sender, q.ClientMessageId, text, q.QuickId, _clock.Tick);
                Append(room, message, dedupeKey);
                return Result<ChatMessage>.Success(message);
            }
        }

        private Result<IReadOnlyList<ChatMessage>> Receive(ChatRoomId roomId, ChatSender member, long afterId, int limit)
        {
            if (!_settings.Enabled) return Result<IReadOnlyList<ChatMessage>>.Failure(ChatErrors.Disabled, DisabledText);
            if (roomId.IsEmpty || !member.IsValid || limit < 1 || afterId < 0)
                return Result<IReadOnlyList<ChatMessage>>.Failure(ChatErrors.InvalidRequest, "Receive needs a room, a member id, afterId >= 0 and limit >= 1.");
            lock (_gate)
            {
                if (!_rooms.TryGetValue(roomId, out Room room) || !room.Members.Contains(member.Id))
                    return Result<IReadOnlyList<ChatMessage>>.Failure(ChatErrors.NotMember, "Member '" + member.Id + "' is not in room '" + roomId + "'. Join the lobby first.");
                var list = new List<ChatMessage>();
                for (int i = 0; i < room.Count && list.Count < limit; i++)
                {
                    ChatMessage m = room.At(i);
                    if (m.Id > afterId) list.Add(m);
                }
                return Result<IReadOnlyList<ChatMessage>>.Success(list);
            }
        }

        private Result Report(ChatRoomId roomId, ChatSender reporter, long messageId, string reason)
        {
            if (!_settings.Enabled) return Disabled();
            if (roomId.IsEmpty || !reporter.IsValid) return Result.Failure(ChatErrors.InvalidRequest, "A report needs a room and a reporter with an id.");
            if (reason != null && reason.Length > ChatReport.MaxReasonLength)
                return Result.Failure(ChatErrors.TooLong, "The report reason has " + reason.Length + " characters; the limit is " + ChatReport.MaxReasonLength + ".");
            lock (_gate)
            {
                if (!_rooms.TryGetValue(roomId, out Room room) || !room.Members.Contains(reporter.Id))
                    return Result.Failure(ChatErrors.NotMember, "Reporter '" + reporter.Id + "' is not in room '" + roomId + "'.");
                for (int i = 0; i < room.Count; i++)
                {
                    ChatMessage m = room.At(i);
                    if (m.Id != messageId) continue;
                    if (_sink != null) _sink.Accept(new ChatReport(roomId, reporter, m, reason));
                    return Result.Success();
                }
                return Result.Failure(ChatErrors.UnknownMessage, "Message " + messageId + " is not in room '" + roomId + "' (never posted or already left the buffer of " + _settings.RoomBufferSize + ").");
            }
        }

        private static void Append(Room room, ChatMessage message, string dedupeKey)
        {
            int size = room.Buffer.Length;
            if (room.Count == size)
            {
                ChatMessage oldest = room.Buffer[room.Head];
                if (oldest.ClientMessageId.Length > 0) room.ClientIds.Remove(oldest.Sender.Id + "\n" + oldest.ClientMessageId);
                room.Buffer[room.Head] = message;
                room.Head = (room.Head + 1) % size;
            }
            else
            {
                room.Buffer[(room.Head + room.Count) % size] = message;
                room.Count++;
            }
            if (dedupeKey != null) room.ClientIds.Add(dedupeKey);
        }

        private bool TryQuickText(StableId id, out string text)
        {
            for (int i = 0; i < _quickSets.Count; i++)
            {
                if (_quickSets[i].TryGetText(id, out text)) return true;
            }
            text = null;
            return false;
        }

        private const string DisabledText = "Chat is disabled. Set ChatSettings.Enabled to true (and run a chat service for online play).";

        private static Result Disabled() => Result.Failure(ChatErrors.Disabled, DisabledText);
    }
}
