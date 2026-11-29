using System.Runtime.InteropServices;

namespace AfkNotifier.Idle;

public sealed class WindowsIdleDetector : IIdleDetector
{
    private const int PollIntervalMs = 200;

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    private readonly object _syncLock = new();
    private CancellationTokenSource? _cts;
    private Thread? _workerThread;
    private bool _disposed;

    public string BackendName => "Windows API (user32.dll!GetLastInputInfo)";

    public event Action? IdleStarted;
    public event Action? IdleResumed;

    public void Start(int thresholdSeconds, CancellationToken cancellationToken)
    {
        if (thresholdSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(thresholdSeconds), "O limite AFK deve ser positivo.");

        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_workerThread is not null)
                throw new InvalidOperationException("O detector de inatividade já foi iniciado.");

            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = _cts.Token;
            uint thresholdMs = (uint)Math.Min((long)thresholdSeconds * 1000L, uint.MaxValue - 1);

            _workerThread = new Thread(() => MonitorLoop(thresholdMs, token))
            {
                IsBackground = true,
                Name = "WindowsIdleDetectorThread"
            };
            _workerThread.Start();
        }
    }

    private void MonitorLoop(uint thresholdMs, CancellationToken token)
    {
        bool isCurrentlyIdle = false;

        while (!token.IsCancellationRequested)
        {
            uint idleMs = GetIdleTimeMs();

            if (!isCurrentlyIdle && idleMs >= thresholdMs)
            {
                isCurrentlyIdle = true;
                IdleStarted?.Invoke();
            }
            else if (isCurrentlyIdle && idleMs < thresholdMs)
            {
                isCurrentlyIdle = false;
                IdleResumed?.Invoke();
            }

            if (token.WaitHandle.WaitOne(PollIntervalMs))
                break;
        }
    }

    private static uint GetIdleTimeMs()
    {
        var info = new LASTINPUTINFO
        {
            cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>()
        };

        if (!GetLastInputInfo(ref info))
            return 0;

        // Aritmética uint evita estouro após 49,7 dias de sistema ligado
        return unchecked((uint)Environment.TickCount - info.dwTime);
    }

    public void Dispose()
    {
        Thread? threadToJoin;
        lock (_syncLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _cts?.Cancel();
            threadToJoin = _workerThread;
            _workerThread = null;
        }

        threadToJoin?.Join(TimeSpan.FromSeconds(2));
        _cts?.Dispose();
        _cts = null;
    }
}
