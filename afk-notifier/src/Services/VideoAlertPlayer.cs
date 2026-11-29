using System.Diagnostics;
using System.Text;

namespace AfkNotifier.Services;

public sealed class VideoAlertPlayer : IDisposable
{
    private static readonly string[] SupportedExtensions = [".mp4", ".mkv", ".webm"];

    private readonly string _videosDirectory;
    private readonly object _syncLock = new();
    private Process? _playerProcess;
    private bool _disposed;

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
            return null;

        Stop();

        lock (_syncLock)
        {
            if (_disposed)
                return null;

            Process? process = OperatingSystem.IsWindows()
                ? StartWindowsPlayer(videoPath)
                : OperatingSystem.IsLinux()
                    ? StartLinuxPlayer(videoPath)
                    : null;

            _playerProcess = process;
        }

        return Path.GetFileName(videoPath);
    }

    public void Stop()
    {
        Process? processToKill;
        lock (_syncLock)
        {
            processToKill = _playerProcess;
            _playerProcess = null;
        }

        if (processToKill is null)
            return;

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

    private static Process? StartWindowsPlayer(string videoPath)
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

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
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

    private static Process? StartLinuxPlayer(string videoPath)
    {
        string fullPath = Path.GetFullPath(videoPath);

        if (FindExecutableInPath("mpv") is string mpvPath)
        {
            var psi = CreateBaseStartInfo(mpvPath);
            psi.ArgumentList.Add("--no-terminal");
            psi.ArgumentList.Add("--loop=inf");
            psi.ArgumentList.Add("--ontop");
            psi.ArgumentList.Add("--stop-screensaver=no");
            psi.ArgumentList.Add("--force-window=yes");
            psi.ArgumentList.Add("--title=AFK Notifier");
            psi.ArgumentList.Add(fullPath);
            return StartSilentProcess(psi);
        }

        if (FindExecutableInPath("vlc") is string vlcPath)
        {
            var psi = CreateBaseStartInfo(vlcPath);
            psi.ArgumentList.Add("--loop");
            psi.ArgumentList.Add("--video-on-top");
            psi.ArgumentList.Add("--no-disable-screensaver");
            psi.ArgumentList.Add("--no-video-title-show");
            psi.ArgumentList.Add(fullPath);
            return StartSilentProcess(psi);
        }

        if (FindExecutableInPath("ffplay") is string ffplayPath)
        {
            var psi = CreateBaseStartInfo(ffplayPath);
            psi.ArgumentList.Add("-loop");
            psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("-window_title");
            psi.ArgumentList.Add("AFK Notifier");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("quiet");
            psi.ArgumentList.Add(fullPath);
            return StartSilentProcess(psi);
        }

        return null;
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
