using System.Diagnostics;
using System.Text;

namespace AfkNotifier.Services;

public sealed class VideoAlertPlayer : IDisposable
{
    private static readonly string[] SupportedExtensions = [".mp4", ".mkv", ".webm"];

    private readonly string _videosDirectory;
    private readonly object _syncLock = new();
    private Process? _playerProcess;
    private string? _tempDirectory;
    private string? _lastFailureReason;
    private bool _disposed;

    /// <summary>Motivo da última falha ao abrir o vídeo (null quando o player iniciou).</summary>
    public string? LastFailureReason
    {
        get
        {
            lock (_syncLock)
                return _lastFailureReason;
        }
    }

    public int? ActiveProcessId
    {
        get
        {
            lock (_syncLock)
            {
                try
                {
                    return _playerProcess is { HasExited: false } p ? p.Id : null;
                }
                catch
                {
                    return null;
                }
            }
        }
    }

    public VideoAlertPlayer(string videosDirectory)
    {
        _videosDirectory = videosDirectory;
    }

    public string? StartRandomVideo()
    {
        string? videoPath = PickRandomVideoPath();
        if (videoPath is null)
        {
            lock (_syncLock)
                _lastFailureReason = "nenhum vídeo encontrado em videos/";
            return null;
        }

        Stop();

        lock (_syncLock)
        {
            if (_disposed)
                return null;

            _lastFailureReason = null;

            Process? process = OperatingSystem.IsWindows()
                ? StartWindowsPlayer(videoPath)
                : OperatingSystem.IsLinux()
                    ? StartLinuxPlayer(videoPath)
                    : null;

            _playerProcess = process;

            if (process is null)
            {
                _lastFailureReason ??= "nenhum player de vídeo disponível";
                return null;
            }
        }

        return Path.GetFileName(videoPath);
    }

    public void Stop()
    {
        Process? processToKill;
        string? tempDirToDelete;
        lock (_syncLock)
        {
            processToKill = _playerProcess;
            _playerProcess = null;
            tempDirToDelete = _tempDirectory;
            _tempDirectory = null;
        }

        if (processToKill is not null)
        {
            try
            {
                if (!processToKill.HasExited)
                {
                    processToKill.Kill(entireProcessTree: true);
                    processToKill.WaitForExit(1500);
                }
            }
            catch
            {
                // Processo já encerrado externamente
            }
            finally
            {
                processToKill.Dispose();
            }
        }

        DeleteTempDirectory(tempDirToDelete);
    }

    private static void DeleteTempDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                    return;

                Directory.Delete(path, recursive: true);
                return;
            }
            catch when (attempt < 2)
            {
                // Aguarda brevemente o Edge liberar handles após o Kill
                Thread.Sleep(100);
            }
            catch
            {
                return;
            }
        }
    }

    private string? PickRandomVideoPath()
    {
        if (!Directory.Exists(_videosDirectory))
            return null;

        string[] files = Directory
            .EnumerateFiles(_videosDirectory)
            .Where(f => SupportedExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .ToArray();

        if (files.Length == 0)
            return null;

        return files[Random.Shared.Next(files.Length)];
    }

    // Ordem no Windows: mpv -> vlc -> ffplay -> Microsoft Edge (--app) -> WPF MediaElement.
    // O WPF fica por último porque depende do Windows Media Player legado (wmp.dll),
    // ausente em instalações recentes do Windows 11 (MediaFailed: InvalidWmpVersionException).
    private Process? StartWindowsPlayer(string videoPath)
    {
        string fullPath = Path.GetFullPath(videoPath);
        var attempts = new List<string>();

        if (StartCommonExternalPlayer(fullPath, isLinux: false, attempts) is Process external)
            return external;

        if (FindEdgeExecutable() is string edgePath)
        {
            Process? edge = StartEdgePlayer(edgePath, fullPath, attempts);
            if (edge is not null)
                return edge;
        }

        if (File.Exists(Path.Combine(Environment.SystemDirectory, "wmp.dll")))
        {
            Process? wpf = StartWpfPlayer(fullPath);
            if (wpf is not null)
                return wpf;
            attempts.Add("WPF falhou ao iniciar");
        }
        else
        {
            attempts.Add("WPF indisponível (Windows Media Player legado ausente)");
        }

        _lastFailureReason = attempts.Count > 0
            ? "nenhum player funcionou: " + string.Join("; ", attempts)
            : "nenhum player de vídeo disponível";
        return null;
    }

    private Process? StartLinuxPlayer(string videoPath)
    {
        string fullPath = Path.GetFullPath(videoPath);
        var attempts = new List<string>();

        if (StartCommonExternalPlayer(fullPath, isLinux: true, attempts) is Process external)
            return external;

        _lastFailureReason = attempts.Count > 0
            ? "nenhum player funcionou: " + string.Join("; ", attempts)
            : "nenhum player encontrado no PATH (instale mpv, vlc ou ffplay)";
        return null;
    }

    private static Process? StartCommonExternalPlayer(string fullPath, bool isLinux, List<string> attempts)
    {
        string? mpvPath = isLinux
            ? FindExecutableInPath("mpv")
            : FindWindowsExecutable("mpv.exe", @"mpv\mpv.exe");
        if (mpvPath is not null)
        {
            var args = new List<string> { "--no-terminal", "--loop=inf", "--ontop" };
            if (isLinux)
                args.Add("--stop-screensaver=no");
            args.Add("--force-window=yes");
            args.Add("--title=AFK Notifier");
            args.Add(fullPath);
            if (TryStartWithArgs(mpvPath, args, "mpv", attempts) is Process p)
                return p;
        }

        string? vlcPath = isLinux
            ? FindExecutableInPath("vlc")
            : FindWindowsExecutable("vlc.exe", @"VideoLAN\VLC\vlc.exe");
        if (vlcPath is not null)
        {
            var args = new List<string> { "--loop", "--video-on-top" };
            if (isLinux)
                args.Add("--no-disable-screensaver");
            args.Add("--no-video-title-show");
            args.Add(fullPath);
            if (TryStartWithArgs(vlcPath, args, "vlc", attempts) is Process p)
                return p;
        }

        string? ffplayPath = isLinux
            ? FindExecutableInPath("ffplay")
            : FindWindowsExecutable("ffplay.exe", @"ffmpeg\bin\ffplay.exe");
        if (ffplayPath is not null)
        {
            var args = new List<string>
            {
                "-loop", "0", "-window_title", "AFK Notifier", "-loglevel", "quiet", fullPath
            };
            if (TryStartWithArgs(ffplayPath, args, "ffplay", attempts) is Process p)
                return p;
        }

        return null;
    }

    private static Process? TryStartWithArgs(
        string fileName,
        IEnumerable<string> args,
        string label,
        List<string> attempts)
    {
        ProcessStartInfo psi = CreateBaseStartInfo(fileName);
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        return StartAndVerify(psi, label, attempts);
    }

    private Process? StartEdgePlayer(string edgePath, string videoPath, List<string> attempts)
    {
        string workDir = Path.Combine(Path.GetTempPath(), "afk-notifier-" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(workDir);
            string pagePath = Path.Combine(workDir, "player.html");
            File.WriteAllText(pagePath, BuildEdgePlayerHtml(new Uri(videoPath).AbsoluteUri), new UTF8Encoding(false));

            var args = new[]
            {
                "--app=" + new Uri(pagePath).AbsoluteUri,
                // Perfil descartável: garante processo próprio (que podemos encerrar) em vez de
                // delegar a janela a uma instância do Edge já aberta.
                "--user-data-dir=" + Path.Combine(workDir, "profile"),
                "--autoplay-policy=no-user-gesture-required",
                "--no-first-run",
                "--no-default-browser-check",
                "--disable-extensions",
                "--window-size=960,540"
            };

            Process? process = TryStartWithArgs(edgePath, args, "Edge", attempts);
            if (process is null)
            {
                DeleteTempDirectory(workDir);
                return null;
            }

            _tempDirectory = workDir;
            return process;
        }
        catch (Exception ex)
        {
            attempts.Add($"Edge: {ex.Message}");
            DeleteTempDirectory(workDir);
            return null;
        }
    }

    private static string BuildEdgePlayerHtml(string videoUri) => $$"""
        <!doctype html>
        <html><head><meta charset="utf-8"><title>AFK Notifier - Aviso de Inatividade</title>
        <style>html,body{margin:0;height:100%;background:#000;overflow:hidden}video{width:100%;height:100%;object-fit:contain}</style>
        </head><body>
        <video id="v" src="{{videoUri}}" autoplay loop playsinline></video>
        <script>
        const v = document.getElementById('v');
        const base = 'AFK Notifier - Aviso de Inatividade';
        v.addEventListener('error', () => document.title = base + ' [erro ' + (v.error ? v.error.code : '?') + ']');
        v.addEventListener('timeupdate', () => document.title = base + ' [tocando ' + v.currentTime.toFixed(0) + 's]');
        v.play().catch(e => document.title = base + ' [bloqueado: ' + e.name + ']');
        </script></body></html>
        """;

    // Inicia o processo e descarta o candidato se ele morrer logo (arquivo/codec inválido, delegação a outra instância etc.)
    private static Process? StartAndVerify(ProcessStartInfo psi, string label, List<string> attempts)
    {
        Process? process = StartSilentProcess(psi);
        if (process is null)
        {
            attempts.Add($"{label} não iniciou");
            return null;
        }

        try
        {
            if (process.WaitForExit(800))
            {
                attempts.Add($"{label} encerrou imediatamente (código {process.ExitCode})");
                process.Dispose();
                return null;
            }
        }
        catch
        {
            // Segue em frente: o processo está rodando
        }

        return process;
    }

    private static string? FindWindowsExecutable(string exeName, string relativeProgramPath)
    {
        if (FindExecutableInPath(exeName) is string fromPath)
            return fromPath;

        string? localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        string?[] roots =
        [
            Environment.GetEnvironmentVariable("ProgramFiles"),
            Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            localAppData is not null ? Path.Combine(localAppData, "Programs") : null
        ];

        foreach (string? root in roots)
        {
            if (string.IsNullOrEmpty(root))
                continue;

            string candidate = Path.Combine(root, relativeProgramPath);
            if (File.Exists(candidate))
                return candidate;
        }

        string? winGetLinks = localAppData is not null
            ? Path.Combine(localAppData, "Microsoft", "WinGet", "Links", exeName)
            : null;
        return winGetLinks is not null && File.Exists(winGetLinks) ? winGetLinks : null;
    }

    private static string? FindEdgeExecutable()
    {
        string? localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        string?[] roots =
        [
            Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            Environment.GetEnvironmentVariable("ProgramFiles"),
            localAppData
        ];

        foreach (string? root in roots)
        {
            if (string.IsNullOrEmpty(root))
                continue;

            string candidate = Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static Process? StartWpfPlayer(string videoPath)
    {
        string escapedPath = Path.GetFullPath(videoPath).Replace("'", "''");
        string psScript = $@"
Add-Type -AssemblyName PresentationFramework
$window = New-Object System.Windows.Window
$window.Title = 'AFK Notifier - Aviso de Inatividade'
$window.Width = 960
$window.Height = 540
$window.Topmost = $true
$window.WindowStartupLocation = 'CenterScreen'
$window.Background = 'Black'

$media = New-Object System.Windows.Controls.MediaElement
$media.LoadedBehavior = 'Manual'
$media.UnloadedBehavior = 'Manual'
$media.Stretch = 'Uniform'
$media.Volume = 1.0
$media.Source = [Uri]::new('{escapedPath}')
$media.Add_MediaEnded({{
    $media.Position = [TimeSpan]::Zero
    $media.Play()
}})

$window.Content = $media
$window.Add_Loaded({{ $media.Play() }})
[void]$window.ShowDialog()
";

        string encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));

        var psi = CreateBaseStartInfo("powershell.exe");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-STA");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encodedCommand);

        return StartSilentProcess(psi);
    }

    private static ProcessStartInfo CreateBaseStartInfo(string fileName) => new()
    {
        FileName = fileName,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    private static Process? StartSilentProcess(ProcessStartInfo psi)
    {
        try
        {
            var process = Process.Start(psi);
            if (process is null)
                return null;

            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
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
        lock (_syncLock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Stop();
    }
}
