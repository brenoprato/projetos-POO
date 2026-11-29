using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AfkNotifier.Models;

namespace AfkNotifier.Services;

public sealed class ProgramTracker : IDisposable
{
    private const int PollIntervalMs = 1000;
    private static readonly TimeSpan MaxDeltaClamp = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> LinuxIgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "dbus-broker",
        "dbus-broker-launch",
        "at-spi-bus-launcher",
        "at-spi2-registryd",
        "xdg-desktop-portal",
        "xdg-desktop-portal-gtk",
        "xdg-desktop-portal-hyprland",
        "xdg-desktop-portal-kde",
        "xdg-desktop-portal-gnome",
        "xdg-desktop-portal-wlr",
        "xdg-document-portal",
        "xdg-permission-store",
        "xdg-dbus-proxy",
        "gvfsd",
        "gvfsd-metadata",
        "gvfs-udisks2-volume-monitor",
        "dconf",
        "dconf-service",
        "p11-kit-server",
        "Xwayland",
        "wl-paste",
        "wl-copy",
        "flatpak-session-helper",
        "bwrap",
        "chrome_crashpad_handler",
        "crashpad_handler",
        "kded6",
        "kwalletd6",
        "sleep",
        "sh",
        "bash",
        "zsh",
        "fish",
        "dash",
        "cat",
        "grep",
        "rg",
        "awk",
        "sed",
        "cut",
        "tr",
        "head",
        "tail",
        "ps",
        "env",
        "timeout",
        "find",
        "ls",
        "sort",
        "xargs",
        "dotnet",
        "kitten",
        "copilot-runtime"
    };

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private sealed record ProcessSample(
        string Key,
        string DisplayName,
        string WindowTitle,
        int Pid,
        DateTimeOffset StartedAt);

    private sealed record ActiveWindowSample(string Key, string WindowTitle);

    private readonly Func<int?>? _getIgnoredPid;
    private readonly Func<bool>? _isUserAfk;
    private readonly string? _hyprctlPath;

    private readonly object _syncLock = new();
    private readonly Dictionary<string, TrackedProgram> _activePrograms = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TrackedProgram> _history = [];
    private DateTimeOffset _lastScanAt;
    private CancellationTokenSource? _cts;
    private Thread? _workerThread;
    private bool _disposed;

    public event Action<TrackedProgram>? ProgramOpened;
    public event Action<TrackedProgram>? ProgramClosed;

    public ProgramTracker(Func<int?>? getIgnoredPid = null, Func<bool>? isUserAfk = null)
    {
        _getIgnoredPid = getIgnoredPid;
        _isUserAfk = isUserAfk;

        if (OperatingSystem.IsLinux() &&
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE")))
        {
            _hyprctlPath = FindExecutableInPath("hyprctl");
        }
    }

    public void Start(CancellationToken cancellationToken)
    {
        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_workerThread is not null)
                throw new InvalidOperationException("O rastreador de programas já foi iniciado.");

            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _lastScanAt = DateTimeOffset.Now;
        }

        // Captura síncrona inicial para marcar os programas já abertos antes da sessão
        ScanOnce(isInitialScan: true);

        lock (_syncLock)
        {
            if (_disposed || _cts is null)
                return;

            var token = _cts.Token;
            _workerThread = new Thread(() => MonitorLoop(token))
            {
                IsBackground = true,
                Name = "ProgramTrackerThread"
            };
            _workerThread.Start();
        }
    }

    public IReadOnlyList<TrackedProgram> GetSnapshot()
    {
        lock (_syncLock)
        {
            return _history
                .OrderByDescending(p => p.IsRunning)
                .ThenByDescending(p => p.ActiveTime)
                .ThenBy(p => p.StartedAt)
                .ToList();
        }
    }

    private void MonitorLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (token.WaitHandle.WaitOne(PollIntervalMs))
                break;

            ScanOnce(isInitialScan: false);
        }
    }

    private void ScanOnce(bool isInitialScan)
    {
        int? ignoredPid = _getIgnoredPid?.Invoke();
        bool isUserAfk = _isUserAfk?.Invoke() ?? false;

        Dictionary<string, ProcessSample> currentSamples = CaptureRunningPrograms(ignoredPid);
        ActiveWindowSample? activeWindow = !isInitialScan && !isUserAfk
            ? CaptureActiveWindow(ignoredPid)
            : null;

        List<TrackedProgram> newlyOpened = [];
        List<TrackedProgram> newlyClosed = [];
        DateTimeOffset now = DateTimeOffset.Now;

        lock (_syncLock)
        {
            TimeSpan delta = now - _lastScanAt;
            _lastScanAt = now;
            if (delta < TimeSpan.Zero)
                delta = TimeSpan.Zero;
            else if (delta > MaxDeltaClamp)
                delta = MaxDeltaClamp;

            foreach (var (key, sample) in currentSamples)
            {
                if (_activePrograms.TryGetValue(key, out TrackedProgram? existing))
                {
                    existing.UpdateMetadata(sample.Pid, sample.WindowTitle);
                    continue;
                }

                var tracked = new TrackedProgram(
                    sample.DisplayName,
                    sample.WindowTitle,
                    sample.Pid,
                    sample.StartedAt,
                    wasOpenAtSessionStart: isInitialScan);

                _activePrograms[key] = tracked;
                _history.Add(tracked);

                if (!isInitialScan)
                    newlyOpened.Add(tracked);
            }

            if (!isInitialScan &&
                !isUserAfk &&
                activeWindow is not null &&
                _activePrograms.TryGetValue(activeWindow.Key, out TrackedProgram? focusedProgram))
            {
                focusedProgram.AddActiveTime(delta);
                if (!string.IsNullOrWhiteSpace(activeWindow.WindowTitle))
                    focusedProgram.UpdateMetadata(focusedProgram.Pid, activeWindow.WindowTitle);
            }

            List<string> closedKeys = _activePrograms.Keys
                .Where(k => !currentSamples.ContainsKey(k))
                .ToList();

            foreach (string key in closedKeys)
            {
                TrackedProgram closed = _activePrograms[key];
                closed.MarkClosed(now);
                _activePrograms.Remove(key);

                if (!isInitialScan)
                    newlyClosed.Add(closed);
            }
        }

        foreach (TrackedProgram opened in newlyOpened)
            ProgramOpened?.Invoke(opened);

        foreach (TrackedProgram closed in newlyClosed)
            ProgramClosed?.Invoke(closed);
    }

    private Dictionary<string, ProcessSample> CaptureRunningPrograms(int? ignoredPid)
    {
        if (OperatingSystem.IsWindows())
            return CaptureWindowsPrograms(ignoredPid);

        if (OperatingSystem.IsLinux())
        {
            if (_hyprctlPath is not null)
                return CaptureHyprlandPrograms(_hyprctlPath, ignoredPid);

            return CaptureLinuxProcPrograms(ignoredPid);
        }

        return new Dictionary<string, ProcessSample>(StringComparer.OrdinalIgnoreCase);
    }

    private ActiveWindowSample? CaptureActiveWindow(int? ignoredPid)
    {
        if (OperatingSystem.IsWindows())
            return CaptureWindowsActiveWindow(ignoredPid);

        if (OperatingSystem.IsLinux() && _hyprctlPath is not null)
            return CaptureHyprlandActiveWindow(_hyprctlPath, ignoredPid);

        return null;
    }

    private static Dictionary<string, ProcessSample> CaptureWindowsPrograms(int? ignoredPid)
    {
        var result = new Dictionary<string, ProcessSample>(StringComparer.OrdinalIgnoreCase);
        int selfPid = Environment.ProcessId;

        foreach (Process proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (proc.Id == selfPid || proc.Id == ignoredPid)
                        continue;

                    if (proc.MainWindowHandle == IntPtr.Zero ||
                        string.IsNullOrWhiteSpace(proc.MainWindowTitle))
                    {
                        continue;
                    }

                    string name = proc.ProcessName;
                    DateTimeOffset startedAt = new DateTimeOffset(proc.StartTime);
                    string title = proc.MainWindowTitle.Trim();

                    if (!result.TryGetValue(name, out ProcessSample? existing) ||
                        startedAt < existing.StartedAt)
                    {
                        result[name] = new ProcessSample(name, name, title, proc.Id, startedAt);
                    }
                }
                catch
                {
                    // Processos protegidos ou encerrados durante a varredura são ignorados
                }
            }
        }

        return result;
    }

    private static ActiveWindowSample? CaptureWindowsActiveWindow(int? ignoredPid)
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return null;

            _ = GetWindowThreadProcessId(hwnd, out uint pidUint);
            int pid = (int)pidUint;
            if (pid <= 0 || pid == Environment.ProcessId || pid == ignoredPid)
                return null;

            using Process proc = Process.GetProcessById(pid);
            return new ActiveWindowSample(proc.ProcessName, proc.MainWindowTitle.Trim());
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, ProcessSample> CaptureHyprlandPrograms(string hyprctlPath, int? ignoredPid)
    {
        var result = new Dictionary<string, ProcessSample>(StringComparer.OrdinalIgnoreCase);
        string? json = RunCommandStdout(hyprctlPath, "clients", "-j");
        if (string.IsNullOrWhiteSpace(json))
            return result;

        int selfPid = Environment.ProcessId;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return result;

            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                bool mapped = item.TryGetProperty("mapped", out JsonElement mappedProp) && mappedProp.GetBoolean();
                if (!mapped)
                    continue;

                int pid = item.TryGetProperty("pid", out JsonElement pidProp) ? pidProp.GetInt32() : 0;
                if (pid <= 0 || pid == selfPid || pid == ignoredPid)
                    continue;

                string windowClass = item.TryGetProperty("class", out JsonElement clsProp)
                    ? (clsProp.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(windowClass))
                    continue;

                string title = item.TryGetProperty("title", out JsonElement titleProp)
                    ? (titleProp.GetString() ?? string.Empty).Trim()
                    : string.Empty;

                DateTimeOffset startedAt = TryGetProcessStartTime(pid);
                string displayName = FormatAppDisplayName(windowClass);

                if (!result.TryGetValue(windowClass, out ProcessSample? existing) ||
                    startedAt < existing.StartedAt)
                {
                    result[windowClass] = new ProcessSample(
                        windowClass,
                        displayName,
                        string.IsNullOrWhiteSpace(title) ? displayName : title,
                        pid,
                        startedAt);
                }
            }
        }
        catch
        {
            // Ignora respostas parciais durante troca rápida de janelas
        }

        return result;
    }

    private static ActiveWindowSample? CaptureHyprlandActiveWindow(string hyprctlPath, int? ignoredPid)
    {
        string? json = RunCommandStdout(hyprctlPath, "activewindow", "-j");
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            int pid = root.TryGetProperty("pid", out JsonElement pidProp) ? pidProp.GetInt32() : 0;
            if (pid <= 0 || pid == Environment.ProcessId || pid == ignoredPid)
                return null;

            string windowClass = root.TryGetProperty("class", out JsonElement clsProp)
                ? (clsProp.GetString() ?? string.Empty).Trim()
                : string.Empty;
            if (string.IsNullOrWhiteSpace(windowClass))
                return null;

            string title = root.TryGetProperty("title", out JsonElement titleProp)
                ? (titleProp.GetString() ?? string.Empty).Trim()
                : string.Empty;

            return new ActiveWindowSample(windowClass, title);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, ProcessSample> CaptureLinuxProcPrograms(int? ignoredPid)
    {
        var result = new Dictionary<string, ProcessSample>(StringComparer.OrdinalIgnoreCase);
        int selfPid = Environment.ProcessId;
        int? currentUid = ReadProcessUid("/proc/self/status");
        if (currentUid is null)
            return result;

        foreach (string procDir in Directory.EnumerateDirectories("/proc"))
        {
            string dirName = Path.GetFileName(procDir);
            if (!int.TryParse(dirName, out int pid) || pid == selfPid || pid == ignoredPid)
                continue;

            try
            {
                if (ReadProcessUid(Path.Combine(procDir, "status")) != currentUid)
                    continue;

                if (!HasGraphicalDisplayEnvironment(Path.Combine(procDir, "environ")))
                    continue;

                string exeName = ResolveLinuxExecutableName(procDir);
                if (string.IsNullOrWhiteSpace(exeName) || IsLinuxIgnoredProcess(exeName))
                    continue;

                DateTimeOffset startedAt = TryGetProcessStartTime(pid);
                if (!result.TryGetValue(exeName, out ProcessSample? existing) ||
                    startedAt < existing.StartedAt)
                {
                    result[exeName] = new ProcessSample(exeName, exeName, exeName, pid, startedAt);
                }
            }
            catch
            {
                // Processos encerrados durante a varredura são ignorados
            }
        }

        return result;
    }

    private static bool IsLinuxIgnoredProcess(string exeName)
    {
        if (LinuxIgnoredProcesses.Contains(exeName))
            return true;

        return exeName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
               exeName.StartsWith("python", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatAppDisplayName(string windowClass)
    {
        if (!windowClass.Contains('.') ||
            windowClass.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return windowClass;
        }

        string? lastSegment = windowClass
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault();

        return string.IsNullOrWhiteSpace(lastSegment) ? windowClass : lastSegment;
    }

    private static DateTimeOffset TryGetProcessStartTime(int pid)
    {
        try
        {
            using Process proc = Process.GetProcessById(pid);
            return new DateTimeOffset(proc.StartTime);
        }
        catch
        {
            return DateTimeOffset.Now;
        }
    }

    private static int? ReadProcessUid(string statusPath)
    {
        if (!File.Exists(statusPath))
            return null;

        foreach (string line in File.ReadLines(statusPath))
        {
            if (!line.StartsWith("Uid:", StringComparison.Ordinal))
                continue;

            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && int.TryParse(parts[1], out int uid))
                return uid;

            return null;
        }

        return null;
    }

    private static bool HasGraphicalDisplayEnvironment(string environPath)
    {
        byte[] bytes = File.ReadAllBytes(environPath);
        string text = Encoding.UTF8.GetString(bytes);
        foreach (string entry in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.StartsWith("WAYLAND_DISPLAY=", StringComparison.Ordinal) ||
                entry.StartsWith("DISPLAY=", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolveLinuxExecutableName(string procDir)
    {
        try
        {
            string exeLink = Path.Combine(procDir, "exe");
            string? target = new FileInfo(exeLink).LinkTarget;
            if (!string.IsNullOrWhiteSpace(target))
            {
                string cleaned = target.Replace(" (deleted)", string.Empty, StringComparison.Ordinal);
                string fileName = Path.GetFileName(cleaned);
                if (!string.IsNullOrWhiteSpace(fileName))
                    return fileName;
            }
        }
        catch
        {
            // Fallback para /proc/<pid>/comm
        }

        string commPath = Path.Combine(procDir, "comm");
        return File.Exists(commPath) ? File.ReadAllText(commPath).Trim() : string.Empty;
    }

    private static string? RunCommandStdout(string fileName, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            using Process? process = Process.Start(psi);
            if (process is null)
                return null;

            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(1500))
                process.Kill(entireProcessTree: true);

            return process.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindExecutableInPath(string commandName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir, commandName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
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
