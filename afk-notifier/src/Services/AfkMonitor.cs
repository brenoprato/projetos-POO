using System.Text;
using AfkNotifier.Idle;
using AfkNotifier.Models;

namespace AfkNotifier.Services;

public sealed class AfkMonitor : IDisposable
{
    private readonly string _recipientEmail;
    private readonly int _videoDelaySeconds;
    private readonly int _emailAlertDelaySeconds;
    private readonly string _logFilePath;

    private readonly IIdleDetector _idleDetector;
    private readonly VideoAlertPlayer _videoPlayer;
    private readonly ProgramTracker _programTracker;
    private readonly EmailService _emailService;

    private readonly CancellationTokenSource _sessionCts = new();
    private readonly object _stateLock = new();
    private readonly object _logLock = new();
    private readonly List<AfkInterval> _intervals = [];

    private DateTimeOffset _sessionStartedAt;
    private AfkInterval? _currentInterval;
    private CancellationTokenSource? _currentAlertCts;
    private bool _started;
    private bool _finished;
    private bool _disposed;

    public string LogFilePath => _logFilePath;

    private bool IsCurrentlyAfk
    {
        get
        {
            lock (_stateLock)
                return _currentInterval is not null;
        }
    }

    public AfkMonitor(
        string recipientEmail,
        int videoDelaySeconds,
        int emailAlertDelaySeconds,
        string videosDirectory,
        string logsDirectory,
        IIdleDetector idleDetector)
    {
        _recipientEmail = recipientEmail;
        _videoDelaySeconds = videoDelaySeconds;
        _emailAlertDelaySeconds = emailAlertDelaySeconds;
        _idleDetector = idleDetector;

        Directory.CreateDirectory(logsDirectory);
        _logFilePath = Path.Combine(
            logsDirectory,
            $"afk_session_{DateTimeOffset.Now:yyyyMMdd_HHmmss}.log");

        _videoPlayer = new VideoAlertPlayer(videosDirectory);
        _programTracker = new ProgramTracker(
            getIgnoredPid: () => _videoPlayer.ActiveProcessId,
            isUserAfk: () => IsCurrentlyAfk);
        _emailService = new EmailService();
    }

    public void Start()
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
                return;

            _started = true;
            _sessionStartedAt = DateTimeOffset.Now;
        }

        LogEvent($"Sessão iniciada | Backend: {_idleDetector.BackendName}");
        LogEvent($"E-mail: {_recipientEmail} | Vídeo após {_videoDelaySeconds}s | Alerta por e-mail após +{_emailAlertDelaySeconds}s");

        _programTracker.ProgramOpened += OnProgramOpened;
        _programTracker.ProgramClosed += OnProgramClosed;
        _programTracker.Start(_sessionCts.Token);

        IReadOnlyList<TrackedProgram> initialPrograms = _programTracker.GetSnapshot();
        string openList = initialPrograms.Count == 0
            ? "nenhum"
            : string.Join(", ", initialPrograms.Select(p => p.Name));
        LogEvent($"Programas abertos detectados ({initialPrograms.Count}): {openList}");

        _idleDetector.IdleStarted += OnIdleStarted;
        _idleDetector.IdleResumed += OnIdleResumed;
        _idleDetector.Start(_videoDelaySeconds, _sessionCts.Token);
    }

    public void PrintStatus()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        int intervalCount;
        TimeSpan totalAfk;
        bool isAfk;

        lock (_stateLock)
        {
            intervalCount = _intervals.Count;
            totalAfk = TimeSpan.FromTicks(_intervals.Sum(i => i.Duration.Ticks));
            isAfk = _currentInterval is not null;
        }

        IReadOnlyList<TrackedProgram> programs = _programTracker.GetSnapshot();
        int runningCount = programs.Count(p => p.IsRunning);
        string topFocus = string.Join(
            ", ",
            programs.Where(p => p.ActiveTime.TotalSeconds >= 1)
                .Take(3)
                .Select(p => $"{p.Name} ({FormatDuration(p.ActiveTime)})"));

        Console.WriteLine();
        Console.WriteLine("=== Status Atual da Sessão ===");
        Console.WriteLine($"Estado atual     : {(isAfk ? "AFK (Inativo)" : "Ativo")}");
        Console.WriteLine($"Tempo de sessão  : {FormatDuration(now - _sessionStartedAt)}");
        Console.WriteLine($"Episódios AFK    : {intervalCount} (Tempo total AFK: {FormatDuration(totalAfk)})");
        Console.WriteLine($"Programas ativos : {runningCount} (Rastreados: {programs.Count})");
        if (!string.IsNullOrEmpty(topFocus))
            Console.WriteLine($"Mais usados      : {topFocus}");
        Console.WriteLine($"Arquivo de log   : {_logFilePath}");
        Console.WriteLine("==============================");
        Console.WriteLine();
    }

    public async Task<string> FinishAsync()
    {
        DateTimeOffset endedAt = DateTimeOffset.Now;
        List<AfkInterval> finalIntervals;

        lock (_stateLock)
        {
            if (_finished)
                return _logFilePath;

            _finished = true;
            _currentAlertCts?.Cancel();
            _currentAlertCts?.Dispose();
            _currentAlertCts = null;

            _videoPlayer.Stop();

            if (_currentInterval is not null)
            {
                _currentInterval.Finish(endedAt);
                LogEvent($"Intervalo AFK encerrado ao finalizar sessão | Duração: {FormatDuration(_currentInterval.Duration)}");
                _currentInterval = null;
            }

            finalIntervals = _intervals.ToList();
        }

        _sessionCts.Cancel();

        _idleDetector.IdleStarted -= OnIdleStarted;
        _idleDetector.IdleResumed -= OnIdleResumed;
        _programTracker.ProgramOpened -= OnProgramOpened;
        _programTracker.ProgramClosed -= OnProgramClosed;

        _idleDetector.Dispose();
        _programTracker.Dispose();

        IReadOnlyList<TrackedProgram> finalPrograms = _programTracker.GetSnapshot();
        LogEvent("Monitoramento encerrado. Consolidando relatório...");

        WriteConsolidatedSummaryToLog(endedAt, finalIntervals, finalPrograms);

        var (success, detail) = await _emailService.SendSessionReportAsync(
            _recipientEmail,
            _sessionStartedAt,
            endedAt,
            _videoDelaySeconds,
            _emailAlertDelaySeconds,
            finalIntervals,
            finalPrograms);

        if (success)
            LogEvent($"Relatório consolidado enviado para {_recipientEmail} ({detail}).");
        else
            LogEvent($"Aviso: falha ao enviar relatório por e-mail ({detail}). O log local foi salvo.");

        return _logFilePath;
    }

    private void OnIdleStarted()
    {
        AfkInterval interval;
        CancellationToken alertToken;
        string? videoPlayed;

        lock (_stateLock)
        {
            if (_finished || _currentInterval is not null)
                return;

            DateTimeOffset startedAt = DateTimeOffset.Now - TimeSpan.FromSeconds(_videoDelaySeconds);
            interval = new AfkInterval(startedAt);

            // Inicia o player dentro do lock de estado para impedir janela órfã se IdleResumed ocorrer logo em seguida
            videoPlayed = _videoPlayer.StartRandomVideo();
            interval.SetVideoPlayed(videoPlayed);

            _currentInterval = interval;
            _intervals.Add(interval);

            _currentAlertCts?.Cancel();
            _currentAlertCts?.Dispose();
            _currentAlertCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
            alertToken = _currentAlertCts.Token;
        }

        string videoLabel = videoPlayed ?? $"NÃO REPRODUZIDO ({_videoPlayer.LastFailureReason ?? "nenhum vídeo em videos/"})";
        LogEvent($"[AFK INICIADO] Inativo desde {interval.StartedAt:HH:mm:ss} | Vídeo: {videoLabel}");

        _ = ScheduleProlongedAlertAsync(interval, alertToken);
    }

    private void OnIdleResumed()
    {
        AfkInterval? finishedInterval;

        lock (_stateLock)
        {
            if (_finished || _currentInterval is null)
                return;

            _currentAlertCts?.Cancel();
            _currentAlertCts?.Dispose();
            _currentAlertCts = null;

            _videoPlayer.Stop();

            _currentInterval.Finish(DateTimeOffset.Now);
            finishedInterval = _currentInterval;
            _currentInterval = null;
        }

        LogEvent($"[AFK ENCERRADO] Atividade retomada | Duração: {FormatDuration(finishedInterval.Duration)}");
    }

    private async Task ScheduleProlongedAlertAsync(AfkInterval interval, CancellationToken alertToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(_emailAlertDelaySeconds), alertToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_finished || alertToken.IsCancellationRequested || _currentInterval != interval || !interval.IsActive || interval.ProlongedAlertSent)
                return;

            interval.MarkProlongedAlertSent();
        }

        LogEvent($"[ALERTA E-MAIL] Inatividade contínua após o vídeo ({_emailAlertDelaySeconds}s). Enviando aviso...");

        var (success, detail) = await _emailService.SendProlongedAfkAlertAsync(
            _recipientEmail,
            interval,
            _emailAlertDelaySeconds,
            _sessionCts.Token);

        if (success)
            LogEvent($"[ALERTA E-MAIL] Aviso enviado para {_recipientEmail} ({detail}).");
        else
            LogEvent($"[ALERTA E-MAIL] Falha ao enviar aviso ({detail}).");
    }

    private void OnProgramOpened(TrackedProgram prog)
    {
        LogEvent($"[PROGRAMA ABERTO] {prog.Name} (PID {prog.Pid}) — desde {prog.StartedAt:dd/MM/yyyy HH:mm:ss}");
    }

    private void OnProgramClosed(TrackedProgram prog)
    {
        LogEvent($"[PROGRAMA FECHADO] {prog.Name} (PID {prog.Pid}) — tempo em foco: {FormatDuration(prog.ActiveTime)}");
    }

    private void LogEvent(string message)
    {
        string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        lock (_logLock)
        {
            Console.WriteLine(line);
            File.AppendAllText(_logFilePath, line + Environment.NewLine, Encoding.UTF8);
        }
    }

    private void WriteConsolidatedSummaryToLog(
        DateTimeOffset endedAt,
        IReadOnlyList<AfkInterval> intervals,
        IReadOnlyList<TrackedProgram> programs)
    {
        TimeSpan totalAfk = TimeSpan.FromTicks(intervals.Sum(i => i.Duration.Ticks));
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("============================================================");
        sb.AppendLine("RESUMO CONSOLIDADO DA SESSÃO — AFK NOTIFIER");
        sb.AppendLine("============================================================");
        sb.AppendLine($"Início da sessão     : {_sessionStartedAt:dd/MM/yyyy HH:mm:ss}");
        sb.AppendLine($"Fim da sessão        : {endedAt:dd/MM/yyyy HH:mm:ss}");
        sb.AppendLine($"Duração monitorada   : {FormatDuration(endedAt - _sessionStartedAt)}");
        sb.AppendLine($"Vídeo / Alerta email : {_videoDelaySeconds}s / +{_emailAlertDelaySeconds}s após o vídeo");
        sb.AppendLine($"Episódios AFK        : {intervals.Count} (Tempo total AFK: {FormatDuration(totalAfk)})");
        sb.AppendLine();
        sb.AppendLine("--- Intervalos de Inatividade ---");

        if (intervals.Count == 0)
        {
            sb.AppendLine("Nenhum episódio AFK registrado.");
        }
        else
        {
            int idx = 1;
            foreach (AfkInterval item in intervals)
            {
                sb.AppendLine(
                    $"{idx++}. {item.StartedAt:HH:mm:ss} -> {item.EndedAt:HH:mm:ss} | " +
                    $"Duração: {FormatDuration(item.Duration)} | Vídeo: {item.VideoPlayed ?? "-"} | Alerta enviado: {(item.ProlongedAlertSent ? "Sim" : "Não")}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("--- Programas Monitorados e Tempo em Foco ---");
        if (programs.Count == 0)
        {
            sb.AppendLine("Nenhum programa gráfico detectado.");
        }
        else
        {
            foreach (TrackedProgram prog in programs)
            {
                string state = prog.IsRunning ? "Em execução" : $"Encerrado às {prog.ClosedAt:HH:mm:ss}";
                sb.AppendLine(
                    $"- {prog.Name} (PID {prog.Pid}) | Aberto desde: {prog.StartedAt:dd/MM/yyyy HH:mm:ss} | " +
                    $"Tempo em foco: {FormatDuration(prog.ActiveTime)} | {state}");
            }
        }
        sb.AppendLine("============================================================");

        lock (_logLock)
        {
            File.AppendAllText(_logFilePath, sb.ToString(), Encoding.UTF8);
        }
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours}h {duration.Minutes:D2}m {duration.Seconds:D2}s";
        if (duration.TotalMinutes >= 1)
            return $"{duration.Minutes}m {duration.Seconds:D2}s";
        return $"{Math.Max(0, (int)Math.Round(duration.TotalSeconds))}s";
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _currentAlertCts?.Cancel();
            _currentAlertCts?.Dispose();
            _currentAlertCts = null;
        }

        _sessionCts.Cancel();
        _videoPlayer.Dispose();
        _idleDetector.Dispose();
        _programTracker.Dispose();
        _emailService.Dispose();
        _sessionCts.Dispose();
    }
}
