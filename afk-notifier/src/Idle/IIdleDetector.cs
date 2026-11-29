namespace AfkNotifier.Idle;

public interface IIdleDetector : IDisposable
{
    string BackendName { get; }

    event Action? IdleStarted;
    event Action? IdleResumed;

    void Start(int thresholdSeconds, CancellationToken cancellationToken);

    static IIdleDetector CreateForCurrentOS()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsIdleDetector();

        if (OperatingSystem.IsLinux())
            return new LinuxWaylandIdleDetector();

        throw new PlatformNotSupportedException(
            "Sistema operacional não suportado. Utilize Windows ou Linux (Wayland).");
    }
}
