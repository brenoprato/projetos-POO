namespace AfkNotifier.Models;

public sealed class AfkInterval
{
    public DateTimeOffset StartedAt { get; }
    public DateTimeOffset? EndedAt { get; private set; }
    public string? VideoPlayed { get; private set; }
    public bool ProlongedAlertSent { get; private set; }

    public bool IsActive => EndedAt is null;

    public TimeSpan Duration => (EndedAt ?? DateTimeOffset.Now) - StartedAt;

    public AfkInterval(DateTimeOffset startedAt)
    {
        StartedAt = startedAt;
    }

    public void SetVideoPlayed(string? videoName)
    {
        VideoPlayed = videoName;
    }

    public void MarkProlongedAlertSent()
    {
        ProlongedAlertSent = true;
    }

    public void Finish(DateTimeOffset endedAt)
    {
        EndedAt ??= endedAt >= StartedAt ? endedAt : StartedAt;
    }
}
