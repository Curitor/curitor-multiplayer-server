namespace Curitor.SessionService;

/// <summary>Counters read by /metrics. Updated with Interlocked, so the relay loop never allocates for them.</summary>
public sealed class ServiceMetrics
{
    private long _relayBytes, _relayForwarded, _droppedOversize, _droppedRateLimited, _droppedUnknown, _droppedMalformed, _relayBinds;

    public long RelayBytes => Interlocked.Read(ref _relayBytes);
    public long RelayForwarded => Interlocked.Read(ref _relayForwarded);
    public long DroppedOversize => Interlocked.Read(ref _droppedOversize);
    public long DroppedRateLimited => Interlocked.Read(ref _droppedRateLimited);
    public long DroppedUnknown => Interlocked.Read(ref _droppedUnknown);
    public long DroppedMalformed => Interlocked.Read(ref _droppedMalformed);
    public long RelayBinds => Interlocked.Read(ref _relayBinds);

    private long _chatSent, _chatRejected, _chatReports;
    public long ChatSent => Interlocked.Read(ref _chatSent);
    public long ChatRejected => Interlocked.Read(ref _chatRejected);
    public long ChatReports => Interlocked.Read(ref _chatReports);
    public void ChatMessageSent() => Interlocked.Increment(ref _chatSent);
    public void ChatMessageRejected() => Interlocked.Increment(ref _chatRejected);
    public void ChatReported() => Interlocked.Increment(ref _chatReports);

    private long _savesWritten, _savesRejected, _devicesIssued;
    public long SavesWritten => Interlocked.Read(ref _savesWritten);
    public long SavesRejected => Interlocked.Read(ref _savesRejected);
    public long DevicesIssued => Interlocked.Read(ref _devicesIssued);
    private long _leaderboardAccepted, _leaderboardRejected;
    public long LeaderboardRunsAccepted => Interlocked.Read(ref _leaderboardAccepted);
    public long LeaderboardRunsRejected => Interlocked.Read(ref _leaderboardRejected);
    public void LeaderboardAccepted() => Interlocked.Increment(ref _leaderboardAccepted);
    public void LeaderboardRejected() => Interlocked.Increment(ref _leaderboardRejected);

    public void SaveWritten() => Interlocked.Increment(ref _savesWritten);
    public void SaveRejected() => Interlocked.Increment(ref _savesRejected);
    public void DeviceIssued() => Interlocked.Increment(ref _devicesIssued);

    public void Forwarded(int bytes) { Interlocked.Increment(ref _relayForwarded); Interlocked.Add(ref _relayBytes, bytes); }
    public void Oversize() => Interlocked.Increment(ref _droppedOversize);
    public void RateLimited() => Interlocked.Increment(ref _droppedRateLimited);
    public void Unknown() => Interlocked.Increment(ref _droppedUnknown);
    public void Malformed() => Interlocked.Increment(ref _droppedMalformed);
    public void Bound() => Interlocked.Increment(ref _relayBinds);
}
