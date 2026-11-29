namespace AfkNotifier.Models;

public sealed class TrackedProgram
{
    public string Name { get; }
    public string WindowTitle { get; private set; }
    public int Pid { get; private set; }
    public DateTimeOffset StartedAt { get; }
    public DateTimeOffset? ClosedAt { get; private set; }
    public bool WasOpenAtSessionStart { get; }
    public TimeSpan ActiveTime { get; private set; } = TimeSpan.Zero;

    public bool IsRunning => ClosedAt is null;

    public TrackedProgram(
        string name,
        string windowTitle,
        int pid,
        DateTimeOffset startedAt,
        bool wasOpenAtSessionStart)
    {
        Name = name;
        WindowTitle = windowTitle;
        Pid = pid;
        StartedAt = startedAt;
        WasOpenAtSessionStart = wasOpenAtSessionStart;
    }

    public void UpdateMetadata(int pid, string windowTitle)
    {
        Pid = pid;
        if (!string.IsNullOrWhiteSpace(windowTitle))
            WindowTitle = windowTitle;
    }

    public void AddActiveTime(TimeSpan delta)
    {
        if (delta > TimeSpan.Zero)
            ActiveTime += delta;
    }

    public void MarkClosed(DateTimeOffset closedAt)
    {
        ClosedAt ??= closedAt >= StartedAt ? closedAt : StartedAt;
    }
}
