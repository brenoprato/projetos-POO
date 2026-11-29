using System.Runtime.InteropServices;

namespace AfkNotifier.Idle;

public sealed class LinuxWaylandIdleDetector : IIdleDetector
{
    private const string NativeLibName = "libidle_wayland";
    private const int PollIntervalMs = 200;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeIdleCallback(int isIdle);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr idle_wayland_create(uint timeoutMs, NativeIdleCallback callback);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int idle_wayland_dispatch(IntPtr handle, int pollTimeoutMs);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void idle_wayland_stop(IntPtr handle);

    [DllImport(NativeLibName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void idle_wayland_destroy(IntPtr handle);

    private readonly object _syncLock = new();
    private NativeIdleCallback? _nativeCallback;
    private IntPtr _handle;
    private CancellationTokenSource? _cts;
    private Thread? _workerThread;
    private bool _disposed;

    public string BackendName => "Linux Wayland (libwayland-client + ext-idle-notify-v1)";

    public event Action? IdleStarted;
    public event Action? IdleResumed;

    public void Start(int thresholdSeconds, CancellationToken cancellationToken)
    {
        if (thresholdSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(thresholdSeconds), "O limite AFK deve ser positivo.");

        string nativePath = Path.Combine(AppContext.BaseDirectory, $"{NativeLibName}.so");
        if (!File.Exists(nativePath))
        {
            throw new FileNotFoundException(
                $"Biblioteca nativa '{NativeLibName}.so' não encontrada em '{AppContext.BaseDirectory}'. " +
                "Execute 'native/build_linux.sh' ou recompile com 'dotnet build'.",
                nativePath);
        }

        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_workerThread is not null)
                throw new InvalidOperationException("O detector de inatividade já foi iniciado.");

            // Mantém referência do delegate na instância para impedir coleta pelo GC durante P/Invoke
            _nativeCallback = OnNativeIdleChanged;
            uint timeoutMs = (uint)Math.Min((long)thresholdSeconds * 1000L, uint.MaxValue - 1);

            _handle = idle_wayland_create(timeoutMs, _nativeCallback);
            if (_handle == IntPtr.Zero)
            {
                _nativeCallback = null;
                throw new InvalidOperationException(
                    "Falha ao conectar ao compositor Wayland com o protocolo 'ext-idle-notify-v1'. " +
                    "Verifique se a sessão atual é Wayland (WAYLAND_DISPLAY) e se o compositor suporta ext_idle_notifier_v1.");
            }

            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = _cts.Token;

            _workerThread = new Thread(() => DispatchLoop(token))
            {
                IsBackground = true,
                Name = "LinuxWaylandIdleDetectorThread"
            };
            _workerThread.Start();
        }
    }

    private void OnNativeIdleChanged(int isIdle)
    {
        if (isIdle != 0)
            IdleStarted?.Invoke();
        else
            IdleResumed?.Invoke();
    }

    private void DispatchLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            IntPtr handle;
            lock (_syncLock)
            {
                handle = _handle;
            }

            if (handle == IntPtr.Zero)
                break;

            int status = idle_wayland_dispatch(handle, PollIntervalMs);
            if (status != 0)
                break;
        }
    }

    public void Dispose()
    {
        Thread? threadToJoin;
        IntPtr handleToStop;

        lock (_syncLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _cts?.Cancel();
            handleToStop = _handle;
            threadToJoin = _workerThread;
            _workerThread = null;

            if (handleToStop != IntPtr.Zero)
                idle_wayland_stop(handleToStop);
        }

        threadToJoin?.Join(TimeSpan.FromSeconds(2));

        lock (_syncLock)
        {
            if (_handle != IntPtr.Zero)
            {
                idle_wayland_destroy(_handle);
                _handle = IntPtr.Zero;
            }
            _nativeCallback = null;
        }

        _cts?.Dispose();
        _cts = null;
    }
}
