using System.Net;
using System.Text;
using System.Text.Json;
using AfkNotifier.Models;

namespace AfkNotifier.Services;

public sealed class EmailService : IDisposable
{
    private const string WebAppUrl =
        "https://script.google.com/macros/s/AKfycbxMGzilvnR_zYNGkYV30K0NGLrRiTJ4-FkLkkeapu7l1tmBb4yeIDYJpEDZ-mKLEo4v/exec";

    private const string RelayToken =
        "cosntante de aletoreadade. agua mole, pedra dura, tanto bate ate que fura";

    private readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    public Task<(bool Success, string Detail)> SendProlongedAfkAlertAsync(
        string recipientEmail,
        AfkInterval interval,
        int emailAlertDelaySeconds,
        CancellationToken cancellationToken = default)
    {
        string subject = $"[AFK Notifier] Alerta de inatividade ({FormatDuration(interval.Duration)})";
        string htmlBody = BuildProlongedAlertHtml(interval, emailAlertDelaySeconds);
        return SendAsync(recipientEmail, subject, htmlBody, cancellationToken);
    }

    public Task<(bool Success, string Detail)> SendSessionReportAsync(
        string recipientEmail,
        DateTimeOffset sessionStartedAt,
        DateTimeOffset sessionEndedAt,
        int videoDelaySeconds,
        int emailAlertDelaySeconds,
        IReadOnlyList<AfkInterval> intervals,
        IReadOnlyList<TrackedProgram> programs,
        CancellationToken cancellationToken = default)
    {
        string subject = $"[AFK Notifier] Relatório da Sessão ({sessionStartedAt:dd/MM/yyyy HH:mm})";
        string htmlBody = BuildSessionReportHtml(
            recipientEmail,
            sessionStartedAt,
            sessionEndedAt,
            videoDelaySeconds,
            emailAlertDelaySeconds,
            intervals,
            programs);

        return SendAsync(recipientEmail, subject, htmlBody, cancellationToken);
    }

    private async Task<(bool Success, string Detail)> SendAsync(
        string to,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken)
    {
        try
        {
            string jsonPayload = JsonSerializer.Serialize(new
            {
                token = RelayToken,
                to,
                subject,
                htmlBody
            });

            using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await _httpClient.PostAsync(WebAppUrl, content, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
                return (false, $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");

            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("ok", out JsonElement okProp) && okProp.GetBoolean())
            {
                string quotaInfo = root.TryGetProperty("remainingQuota", out JsonElement quotaProp)
                    ? $"cota diária restante: {quotaProp.GetInt32()}"
                    : "envio confirmado";
                return (true, quotaInfo);
            }

            string error = root.TryGetProperty("error", out JsonElement errProp)
                ? errProp.GetString() ?? "Erro desconhecido do relay."
                : "Resposta inesperada do Google Apps Script.";

            return (false, error);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string BuildProlongedAlertHtml(AfkInterval interval, int emailAlertDelaySeconds)
    {
        string videoName = WebUtility.HtmlEncode(interval.VideoPlayed ?? "Nenhum vídeo disponível");

        return $@"
<div style=""font-family: Segoe UI, Arial, sans-serif; color: #1f2937; max-width: 640px;"">
  <h2 style=""color: #b45309; margin-bottom: 8px;"">Alerta de Inatividade (AFK Notifier)</h2>
  <p>Você permaneceu inativo por <strong>{FormatDuration(interval.Duration)}</strong> (alerta configurado para <strong>{emailAlertDelaySeconds}s</strong> após o início do vídeo).</p>
  <table style=""border-collapse: collapse; width: 100%; margin-top: 12px;"">
    <tr><td style=""padding: 6px 10px; border: 1px solid #d1d5db; background: #f9fafb;""><strong>Início do AFK</strong></td><td style=""padding: 6px 10px; border: 1px solid #d1d5db;"">{interval.StartedAt:dd/MM/yyyy HH:mm:ss}</td></tr>
    <tr><td style=""padding: 6px 10px; border: 1px solid #d1d5db; background: #f9fafb;""><strong>Duração até o alerta</strong></td><td style=""padding: 6px 10px; border: 1px solid #d1d5db;"">{FormatDuration(interval.Duration)}</td></tr>
    <tr><td style=""padding: 6px 10px; border: 1px solid #d1d5db; background: #f9fafb;""><strong>Vídeo exibido</strong></td><td style=""padding: 6px 10px; border: 1px solid #d1d5db;"">{videoName}</td></tr>
  </table>
  <p style=""margin-top: 14px; font-size: 13px; color: #6b7280;"">O monitoramento continua ativo até o encerramento com <code>finish</code>, <code>Ctrl+C</code> ou <code>Ctrl+D</code>.</p>
</div>";
    }

    private static string BuildSessionReportHtml(
        string recipientEmail,
        DateTimeOffset sessionStartedAt,
        DateTimeOffset sessionEndedAt,
        int videoDelaySeconds,
        int emailAlertDelaySeconds,
        IReadOnlyList<AfkInterval> intervals,
        IReadOnlyList<TrackedProgram> programs)
    {
        TimeSpan sessionDuration = sessionEndedAt - sessionStartedAt;
        TimeSpan totalAfk = TimeSpan.FromTicks(intervals.Sum(i => i.Duration.Ticks));
        int sentAlerts = intervals.Count(i => i.ProlongedAlertSent);

        var afkRows = new StringBuilder();
        if (intervals.Count == 0)
        {
            afkRows.Append(@"<tr><td colspan=""6"" style=""padding: 8px; border: 1px solid #d1d5db; text-align: center; color: #6b7280;"">Nenhum intervalo de inatividade registrado nesta sessão.</td></tr>");
        }
        else
        {
            int idx = 1;
            foreach (AfkInterval item in intervals)
            {
                string endStr = item.EndedAt?.ToString("dd/MM/yyyy HH:mm:ss") ?? "-";
                string video = WebUtility.HtmlEncode(item.VideoPlayed ?? "-");
                string alert = item.ProlongedAlertSent ? "Sim" : "Não";
                afkRows.Append($@"
    <tr>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;"">{idx++}</td>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;"">{item.StartedAt:HH:mm:ss}</td>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;"">{endStr}</td>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;"">{FormatDuration(item.Duration)}</td>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;"">{video}</td>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;"">{alert}</td>
    </tr>");
            }
        }

        var progRows = new StringBuilder();
        if (programs.Count == 0)
        {
            progRows.Append(@"<tr><td colspan=""5"" style=""padding: 8px; border: 1px solid #d1d5db; text-align: center; color: #6b7280;"">Nenhum programa gráfico detectado.</td></tr>");
        }
        else
        {
            foreach (TrackedProgram prog in programs)
            {
                string name = WebUtility.HtmlEncode(prog.Name);
                string titleHtml = !string.IsNullOrWhiteSpace(prog.WindowTitle) &&
                                   !prog.WindowTitle.Equals(prog.Name, StringComparison.OrdinalIgnoreCase)
                    ? $@"<br/><span style=""font-size: 12px; color: #6b7280;"">{WebUtility.HtmlEncode(prog.WindowTitle)}</span>"
                    : string.Empty;

                string status = prog.IsRunning
                    ? "<strong style=\"color: #047857;\">Em execução</strong>"
                    : $"Encerrado às {prog.ClosedAt:HH:mm:ss}";
                string origin = prog.WasOpenAtSessionStart ? "Aberto antes da sessão" : "Aberto durante a sessão";

                progRows.Append($@"
    <tr>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;""><strong>{name}</strong>{titleHtml}</td>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;"">{prog.Pid}</td>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;"">{prog.StartedAt:dd/MM/yyyy HH:mm:ss}<br/><span style=""font-size: 12px; color: #6b7280;"">{origin}</span></td>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;""><strong>{FormatDuration(prog.ActiveTime)}</strong></td>
      <td style=""padding: 6px 8px; border: 1px solid #d1d5db;"">{status}</td>
    </tr>");
            }
        }

        return $@"
<div style=""font-family: Segoe UI, Arial, sans-serif; color: #1f2937; max-width: 860px;"">
  <h2 style=""color: #1d4ed8; margin-bottom: 6px;"">Relatório Consolidado de Sessão — AFK Notifier</h2>
  <p style=""color: #4b5563; margin-top: 0;"">Destinatário: {WebUtility.HtmlEncode(recipientEmail)}</p>

  <h3 style=""margin-top: 18px;"">1. Resumo da Sessão</h3>
  <table style=""border-collapse: collapse; width: 100%;"">
    <tr><td style=""padding: 6px 10px; border: 1px solid #d1d5db; background: #f9fafb;""><strong>Início da sessão</strong></td><td style=""padding: 6px 10px; border: 1px solid #d1d5db;"">{sessionStartedAt:dd/MM/yyyy HH:mm:ss}</td></tr>
    <tr><td style=""padding: 6px 10px; border: 1px solid #d1d5db; background: #f9fafb;""><strong>Fim da sessão</strong></td><td style=""padding: 6px 10px; border: 1px solid #d1d5db;"">{sessionEndedAt:dd/MM/yyyy HH:mm:ss}</td></tr>
    <tr><td style=""padding: 6px 10px; border: 1px solid #d1d5db; background: #f9fafb;""><strong>Duração total monitorada</strong></td><td style=""padding: 6px 10px; border: 1px solid #d1d5db;"">{FormatDuration(sessionDuration)}</td></tr>
    <tr><td style=""padding: 6px 10px; border: 1px solid #d1d5db; background: #f9fafb;""><strong>Tempo para aviso em vídeo</strong></td><td style=""padding: 6px 10px; border: 1px solid #d1d5db;"">{videoDelaySeconds}s</td></tr>
    <tr><td style=""padding: 6px 10px; border: 1px solid #d1d5db; background: #f9fafb;""><strong>Tempo após vídeo para alerta por e-mail</strong></td><td style=""padding: 6px 10px; border: 1px solid #d1d5db;"">{emailAlertDelaySeconds}s</td></tr>
    <tr><td style=""padding: 6px 10px; border: 1px solid #d1d5db; background: #f9fafb;""><strong>Total de episódios AFK</strong></td><td style=""padding: 6px 10px; border: 1px solid #d1d5db;"">{intervals.Count} (Alertas enviados: {sentAlerts})</td></tr>
    <tr><td style=""padding: 6px 10px; border: 1px solid #d1d5db; background: #f9fafb;""><strong>Tempo total em inatividade</strong></td><td style=""padding: 6px 10px; border: 1px solid #d1d5db;"">{FormatDuration(totalAfk)}</td></tr>
  </table>

  <h3 style=""margin-top: 20px;"">2. Intervalos de Inatividade Detectados</h3>
  <table style=""border-collapse: collapse; width: 100%;"">
    <thead>
      <tr style=""background: #eff6ff; text-align: left;"">
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">#</th>
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">Início</th>
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">Retorno</th>
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">Duração</th>
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">Vídeo</th>
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">Alerta enviado</th>
      </tr>
    </thead>
    <tbody>{afkRows}</tbody>
  </table>

  <h3 style=""margin-top: 20px;"">3. Programas Monitorados e Tempo em Janela Ativa</h3>
  <table style=""border-collapse: collapse; width: 100%;"">
    <thead>
      <tr style=""background: #eff6ff; text-align: left;"">
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">Programa</th>
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">PID</th>
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">Aberto desde</th>
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">Tempo em foco</th>
        <th style=""padding: 6px 8px; border: 1px solid #d1d5db;"">Estado</th>
      </tr>
    </thead>
    <tbody>{progRows}</tbody>
  </table>
</div>";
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
        _httpClient.Dispose();
    }
}
