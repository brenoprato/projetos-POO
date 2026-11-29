using System.Net.Mail;
using AfkNotifier.Idle;
using AfkNotifier.Services;

namespace AfkNotifier;

public static class Program
{
    public static async Task Main()
    {
        Console.WriteLine("================================================");
        Console.WriteLine("      AFK Notifier - Monitor de Inatividade     ");
        Console.WriteLine("================================================");

        string recipientEmail = PromptEmail();
        int videoDelaySeconds = PromptPositiveSeconds(
            "Tempo sem atividade para abrir o vídeo (segundos, ex.: 10): ");
        int emailAlertDelaySeconds = PromptPositiveSeconds(
            "Tempo após o vídeo abrir para enviar e-mail de alerta (segundos, ex.: 15): ");

        string videosDirectory = ResolveDirectory("videos");
        string logsDirectory = Path.Combine(Directory.GetCurrentDirectory(), "logs");

        using IIdleDetector idleDetector = IIdleDetector.CreateForCurrentOS();
        using var monitor = new AfkMonitor(
            recipientEmail,
            videoDelaySeconds,
            emailAlertDelaySeconds,
            videosDirectory,
            logsDirectory,
            idleDetector);

        var shutdownTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            if (shutdownTcs.TrySetResult(true))
                Console.WriteLine("\nEncerramento solicitado (Ctrl+C). Consolidando relatório...");
        };

        try
        {
            monitor.Start();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"\nErro ao iniciar monitoramento: {ex.Message}");
            Environment.ExitCode = 1;
            return;
        }

        Console.WriteLine();
        Console.WriteLine("Comandos: 'status' (resumo) | 'finish', Ctrl+C ou Ctrl+D (encerrar e enviar relatório)");
        Console.WriteLine();

        var inputThread = new Thread(() =>
        {
            while (!shutdownTcs.Task.IsCompleted)
            {
                string? command = Console.ReadLine()?.Trim();
                if (command is null)
                {
                    if (shutdownTcs.TrySetResult(true))
                        Console.WriteLine("\nEncerramento solicitado (Ctrl+D). Consolidando relatório...");
                    break;
                }

                if (command.Equals("status", StringComparison.OrdinalIgnoreCase))
                {
                    monitor.PrintStatus();
                }
                else if (command.Equals("finish", StringComparison.OrdinalIgnoreCase))
                {
                    shutdownTcs.TrySetResult(true);
                    break;
                }
                else if (!string.IsNullOrWhiteSpace(command))
                {
                    Console.WriteLine("Comando não reconhecido. Use 'status', 'finish', Ctrl+C ou Ctrl+D.");
                }
            }
        })
        {
            IsBackground = true,
            Name = "ConsoleCommandThread"
        };
        inputThread.Start();

        await shutdownTcs.Task;

        string logPath = await monitor.FinishAsync();
        Console.WriteLine($"\nSessão finalizada. Log salvo em: {logPath}");
    }

    private static string PromptEmail()
    {
        while (true)
        {
            Console.Write("Informe o e-mail para notificações e relatório: ");
            string? input = Console.ReadLine()?.Trim();

            if (!string.IsNullOrWhiteSpace(input) && MailAddress.TryCreate(input, out _))
                return input;

            Console.WriteLine("E-mail inválido. Tente novamente (ex.: nome@exemplo.com).");
        }
    }

    private static int PromptPositiveSeconds(string prompt)
    {
        while (true)
        {
            Console.Write(prompt);
            string? input = Console.ReadLine()?.Trim();

            if (int.TryParse(input, out int seconds) && seconds > 0)
                return seconds;

            Console.WriteLine("Valor inválido. Informe um número inteiro positivo maior que zero.");
        }
    }

    private static string ResolveDirectory(string folderName)
    {
        string basePath = Path.Combine(AppContext.BaseDirectory, folderName);
        if (Directory.Exists(basePath))
            return basePath;

        return Path.Combine(Directory.GetCurrentDirectory(), folderName);
    }
}
