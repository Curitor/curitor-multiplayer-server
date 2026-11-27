using Curitor.Chat;
using Curitor.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace Curitor.SessionService;

public sealed class ChatSendDto
{
    public string RelayToken { get; set; }
    public string Text { get; set; }
    public string QuickId { get; set; }
    public string ClientMessageId { get; set; }
    public string DisplayName { get; set; }
}

public sealed class ChatReportDto
{
    public string RelayToken { get; set; }
    public long MessageId { get; set; }
    public string Reason { get; set; }
}

/// <summary>Clock for the chat rules, read from the service's <see cref="TimeProvider"/>: one tick is one millisecond.</summary>
internal sealed class ServiceClock : IClock
{
    private readonly TimeProvider _time;
    private readonly long _start;
    public ServiceClock(TimeProvider time) { _time = time; _start = time.GetTimestamp(); }
    public long Tick => (long)_time.GetElapsedTime(_start).TotalMilliseconds;
    public double TickSeconds => 0.001;
}

/// <summary>Writes member reports to the server log; the operator decides what happens next.</summary>
internal sealed class LogReportSink : IReportSink
{
    private readonly ILogger _log;
    public LogReportSink(ILogger log) { _log = log; }
    public StableId Id { get; } = new StableId("chat.report.log");
    public void Accept(in ChatReport report) =>
        _log.LogWarning("Chat report in room {Room} by {Reporter}: message {MessageId} from {Sender} \"{Text}\" (reason: {Reason})",
            report.Room, report.Reporter.Id, report.Message.Id, report.Message.Sender.Id, report.Message.Text, report.Reason);
}

/// <summary>
/// The lobby chat service. The rules (membership, length, rate limit, filter, duplicates, ring buffer) are the chat module's own
/// <see cref="LocalChat"/>, compiled into this service, so the offline adapter and the server share one rule set. This class adds the
/// lobby identity (relay token to seat), long polling, room lifetime and metrics. Messages live in memory only. When chat is disabled
/// there is no engine, no room and no state at all.
/// </summary>
public sealed class ChatService
{
    private sealed class Signal { public TaskCompletionSource<bool> Tcs = NewTcs(); }

    private readonly ChatSection _config;
    private readonly LobbyDirectory _directory;
    private readonly ServiceMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly LocalChat _engine;
    private readonly object _signalGate = new();
    private readonly Dictionary<string, Signal> _signals = new();

    public bool Enabled => _config.Enabled;
    public int RoomCount => _engine?.RoomCount ?? 0;

    public static readonly Dictionary<string, string> DefaultQuickMessages = new()
    {
        ["chat.quick.gg"] = "Good game",
        ["chat.quick.hello"] = "Hello",
        ["chat.quick.help"] = "I need help",
        ["chat.quick.thanks"] = "Thank you",
        ["chat.quick.ready"] = "Ready"
    };

    public ChatService(ChatSection config, LobbyDirectory directory, ServiceMetrics metrics, TimeProvider time, ILogger log)
    {
        _config = config;
        _directory = directory;
        _metrics = metrics;
        _time = time;
        if (!config.Enabled) return;
        var settings = new ChatSettings(true, config.MaxLength, config.MessagesPerSecond, config.Burst, config.BufferSize);
        var quick = new List<KeyValuePair<StableId, string>>();
        foreach (var kv in config.QuickMessages.Count > 0 ? config.QuickMessages : DefaultQuickMessages)
            quick.Add(new KeyValuePair<StableId, string>(new StableId(kv.Key), kv.Value));
        _engine = new LocalChat(settings, new ServiceClock(time), new WordListFilter(config.BlockedWords), new TokenBucketRateLimit(settings),
            new IQuickMessageSet[] { new StaticQuickMessageSet(new StableId("chat.quick.default"), quick) }, new LogReportSink(log));
    }

    public static Error Disabled() => new Error(ChatErrors.Disabled,
        "Chat is switched off on this server. Set \"chat\": { \"enabled\": true } in server-config.json (or the environment variable CURITOR_chat__enabled=true) and restart the service.");

    /// <summary>Ends the room of a closed lobby and wakes its waiting readers.</summary>
    public void OnLobbyClosed(string sessionId)
    {
        if (_engine == null) return;
        _engine.CloseRoom(new ChatRoomId(sessionId));
        Notify(sessionId, remove: true);
    }

    public Result<ChatMessage> Send(string sessionId, ChatSendDto body)
    {
        if (!_config.Enabled) return Result<ChatMessage>.Failure(Disabled());
        if (!Resolve(sessionId, body?.RelayToken, body?.DisplayName, out var room, out var sender, out var error)) { _metrics.ChatMessageRejected(); return Result<ChatMessage>.Failure(error); }
        ChatSendRequest request;
        if (!string.IsNullOrEmpty(body.QuickId))
        {
            if (!StableId.TryParse(body.QuickId, out var quickId))
            {
                _metrics.ChatMessageRejected();
                return Result<ChatMessage>.Failure(ChatErrors.UnknownQuickMessage, "'" + body.QuickId + "' is not a quick message id.");
            }
            request = new ChatSendRequest(room, sender, body.ClientMessageId, body.Text, quickId);
        }
        else request = ChatSendRequest.Free(room, sender, body.Text, body.ClientMessageId);
        var r = _engine.SendAsync(request).GetAwaiter().GetResult();
        if (r.IsSuccess) { _metrics.ChatMessageSent(); Notify(sessionId, remove: false); }
        else _metrics.ChatMessageRejected();
        return r;
    }

    /// <summary>Messages after <paramref name="afterId"/>. With <paramref name="waitSeconds"/> above 0 (capped by chat.maxWaitSeconds) it waits until a message arrives, the time is up, the room ends or the request is cancelled.</summary>
    public async Task<Result<IReadOnlyList<ChatMessage>>> ReceiveAsync(string sessionId, string relayToken, long afterId, int limit, int waitSeconds, CancellationToken ct)
    {
        if (!_config.Enabled) return Result<IReadOnlyList<ChatMessage>>.Failure(Disabled());
        if (!Resolve(sessionId, relayToken, null, out var room, out var sender, out var error)) return Result<IReadOnlyList<ChatMessage>>.Failure(error);
        limit = Math.Clamp(limit, 1, Math.Max(1, _config.BufferSize));
        waitSeconds = Math.Clamp(waitSeconds, 0, _config.MaxWaitSeconds);
        var deadline = TimeSpan.FromSeconds(waitSeconds);
        var started = _time.GetTimestamp();
        while (true)
        {
            var wake = WaitTask(sessionId); // taken before reading, so a message that arrives in between is never missed
            var r = await _engine.ReceiveAsync(room, sender, afterId, limit, ct);
            if (r.IsFailure || r.Value.Count > 0 || waitSeconds == 0) return r;
            var left = deadline - _time.GetElapsedTime(started);
            if (left <= TimeSpan.Zero) return r;
            try { await Task.WhenAny(wake, Task.Delay(left, _time, ct)); }
            catch (OperationCanceledException) { return r; }
            if (ct.IsCancellationRequested) return r;
        }
    }

    public Result Report(string sessionId, ChatReportDto body)
    {
        if (!_config.Enabled) return Result.Failure(Disabled());
        if (!Resolve(sessionId, body?.RelayToken, null, out var room, out var sender, out var error)) return Result.Failure(error);
        var r = _engine.ReportAsync(room, sender, body.MessageId, body.Reason).GetAwaiter().GetResult();
        if (r.IsSuccess) _metrics.ChatReported();
        return r;
    }

    /// <summary>The lobby is the only identity: the relay token gives the seat, the seat gives the sender id (never taken from the body).</summary>
    private bool Resolve(string sessionId, string relayToken, string displayName, out ChatRoomId room, out ChatSender sender, out Error error)
    {
        room = default;
        sender = default;
        if (!ChatRoomId.IsValid(sessionId) || !_directory.TryGetMemberSlot(sessionId, relayToken, out int slot))
        {
            error = new Error(ChatErrors.NotMember, "The session or relay token is unknown, or the lobby has ended. Join a lobby first and send the sessionId with the relayToken of your ticket.");
            return false;
        }
        room = new ChatRoomId(sessionId);
        string name = displayName == null ? string.Empty : displayName.Trim();
        if (name.Length > ChatSender.MaxNameLength) name = name.Substring(0, ChatSender.MaxNameLength);
        sender = new ChatSender("slot-" + slot, name);
        _engine.AddMember(room, sender.Id);
        error = default;
        return true;
    }

    private Task WaitTask(string sessionId)
    {
        lock (_signalGate)
        {
            if (!_signals.TryGetValue(sessionId, out var s)) _signals[sessionId] = s = new Signal();
            return s.Tcs.Task;
        }
    }

    private void Notify(string sessionId, bool remove)
    {
        TaskCompletionSource<bool> old;
        lock (_signalGate)
        {
            if (!_signals.TryGetValue(sessionId, out var s)) return;
            old = s.Tcs;
            if (remove) _signals.Remove(sessionId); else s.Tcs = NewTcs();
        }
        old.TrySetResult(true);
    }

    private static TaskCompletionSource<bool> NewTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
