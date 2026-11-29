# 💤 AFK Notifier — Sistema de Notificação de Inatividade (POO)

Trabalho prático da disciplina de **Programação Orientada a Objetos (POO)** — **Universidade Federal de São Paulo (Unifesp)**.

O projeto implementa um **Monitor de Inatividade (AFK Notifier)** ético e multiplataforma em **C# (.NET 10)** (aplicação Console), utilizando chamadas diretas à API do sistema operacional no **Windows** (`user32.dll`), um wrapper mínimo em C com **libwayland-client + `ext-idle-notify-v1`** no **Linux (Wayland)** e envio de alertas/relatórios por e-mail via **Google Apps Script Relay**.

---

## 📌 1. Visão Geral do Projeto

- **Linguagem & Plataforma**: C# (.NET 10 — aplicativo Console).
- **Detecção Ética de Inatividade** (sem captura de teclas, textos ou senhas):
  - **Windows**: P/Invoke direto em `user32.dll` (`GetLastInputInfo`) — **zero dependências extras**.
  - **Linux (Wayland)**: wrapper nativo mínimo em C (`native/libidle_wayland.so`) usando `libwayland-client` e o protocolo `ext-idle-notify-v1`, compilado automaticamente pelo `.csproj` somente em ambiente Linux.
- **Aviso Visual e Sonoro (Vídeo em Janela)**: ao atingir o tempo de inatividade configurado, sorteia um vídeo `.mp4` de `videos/` e o reproduz continuamente em janela até que o usuário mexa o mouse ou aperte qualquer tecla.
- **Rastreamento de Programas e Janela Ativa**: acompanha em tempo real quais aplicativos gráficos estão abertos, desde quando estão em execução (`Process.StartTime`) e quanto tempo o usuário permaneceu focado em cada janela (`ActiveTime`), pausando a contagem durante períodos AFK.
- **Log e Notificações por E-mail**:
  - Gera um arquivo de log detalhado em `logs/afk_session_YYYYMMDD_HHMMSS.log`.
  - Dispara um **e-mail de alerta imediato** caso o usuário continue inativo pelo tempo adicional configurado após a abertura do vídeo (uma vez por episódio).
  - Envia o **relatório HTML consolidado** ao encerrar a sessão via `finish`, `Ctrl+C` ou `Ctrl+D`.

---

## 🔀 2. Fluxo Lógico de Execução

```mermaid
flowchart TD
    Start(["Iniciar Aplicacao Console"]) --> Prompt["Solicitar email, tempo para video (V s) e atraso do alerta (A s)"]
    Prompt --> Validate{"Entrada valida?"}
    Validate -- "Nao" --> Prompt
    Validate -- "Sim" --> Init["Criar IIdleDetector do SO e instanciar AfkMonitor"]
    Init --> Spawn["Iniciar threads paralelas de monitoramento e log"]

    Spawn --> ConsoleLoop["Fluxo Console: aguardar comando, Ctrl+C ou Ctrl+D"]
    ConsoleLoop --> CmdCheck{"Entrada recebida"}
    CmdCheck -- "status" --> PrintStatus["Exibir resumo parcial da sessao no console"] --> ConsoleLoop
    CmdCheck -- "finish / Ctrl+C / Ctrl+D" --> StopAll["Parar detector, tracker e eventual janela de video"]

    Spawn --> ProgLoop["Fluxo ProgramTracker: varrer janelas e foco a cada 1 s"]
    ProgLoop --> ProgDiff{"Mudanca de programa ou foco ativo?"}
    ProgDiff -- "Aberto / Fechado" --> LogProg["Registrar evento no log com StartTime ou tempo em foco"] --> ProgLoop
    ProgDiff -- "Janela ativa e nao AFK" --> AddFocus["Acumular ActiveTime no aplicativo em foco"] --> ProgLoop

    Spawn --> IdleLoop["Fluxo IdleDetector: monitorar teclado e mouse"]
    IdleLoop --> CheckIdle{"Sem entrada por V s?"}
    CheckIdle -- "Nao" --> IdleLoop
    CheckIdle -- "Sim" --> EnterAfk["Entrar em estado AFK e registrar StartedAt"]
    EnterAfk --> PlayVideo["Sortear video de videos/ e abrir janela em loop"]
    PlayVideo --> AfkWait["Aguardar movimento de mouse ou tecla"]
    AfkWait --> CheckAlert{"Passaram A s com video aberto e alerta pendente?"}
    CheckAlert -- "Sim" --> SendAlert["Enviar e-mail de alerta imediato via Google Apps Script"] --> AfkWait
    CheckAlert -- "Nao" --> CheckResume{"Usuario mexeu mouse ou teclou?"}
    CheckResume -- "Nao" --> AfkWait
    CheckResume -- "Sim" --> CloseVideo["Fechar janela de video imediatamente"]
    CloseVideo --> SaveInterval["Registrar EndedAt e duracao do intervalo AFK no log"] --> IdleLoop

    StopAll --> ClosePending["Fechar intervalo AFK aberto se houver"]
    ClosePending --> Consolidate["Gravar resumo consolidado no arquivo .log"]
    Consolidate --> SendFinal["Enviar relatorio HTML consolidado por e-mail via Google Apps Script"]
    SendFinal --> FinishNode(["Exibir caminho do log e encerrar"])
```

---

## 💻 3. Arquitetura POO e Estrutura de Arquivos

O projeto segue o princípio de **uma classe/interface por arquivo**, separando modelos de domínio, detectores de plataforma (polimorfismo via `IIdleDetector`) e serviços de monitoramento, mídia e notificação:

```mermaid
classDiagram
    direction TB

    class Program {
        +Main() Task
        -PromptEmail() string
        -PromptPositiveSeconds(string prompt) int
        -ResolveDirectory(string folderName) string
    }

    class AfkInterval {
        +DateTimeOffset StartedAt
        +DateTimeOffset? EndedAt
        +string? VideoPlayed
        +bool ProlongedAlertSent
        +bool IsActive
        +TimeSpan Duration
        +SetVideoPlayed(string? videoName) void
        +MarkProlongedAlertSent() void
        +Finish(DateTimeOffset endedAt) void
    }

    class TrackedProgram {
        +string Name
        +string WindowTitle
        +int Pid
        +DateTimeOffset StartedAt
        +DateTimeOffset? ClosedAt
        +bool WasOpenAtSessionStart
        +TimeSpan ActiveTime
        +bool IsRunning
        +UpdateMetadata(int pid, string windowTitle) void
        +AddActiveTime(TimeSpan delta) void
        +MarkClosed(DateTimeOffset closedAt) void
    }

    class IIdleDetector {
        <<interface>>
        +string BackendName
        +event Action IdleStarted
        +event Action IdleResumed
        +Start(int thresholdSeconds, CancellationToken ct) void
        +CreateForCurrentOS()$ IIdleDetector
        +Dispose() void
    }

    class WindowsIdleDetector {
        -Thread? _workerThread
        -GetLastInputInfo(ref LASTINPUTINFO plii)$ bool
        +Start(int thresholdSeconds, CancellationToken ct) void
        +Dispose() void
    }

    class LinuxWaylandIdleDetector {
        -IntPtr _handle
        -Thread? _workerThread
        +Start(int thresholdSeconds, CancellationToken ct) void
        +Dispose() void
    }

    class VideoAlertPlayer {
        -string _videosDirectory
        -Process? _playerProcess
        +int? ActiveProcessId
        +StartRandomVideo() string?
        +Stop() void
        +Dispose() void
    }

    class ProgramTracker {
        -List~TrackedProgram~ _history
        -Thread? _workerThread
        +event Action~TrackedProgram~ ProgramOpened
        +event Action~TrackedProgram~ ProgramClosed
        +Start(CancellationToken ct) void
        +GetSnapshot() IReadOnlyList~TrackedProgram~
        +Dispose() void
    }

    class EmailService {
        -string WebAppUrl
        -string RelayToken
        -HttpClient _httpClient
        +SendProlongedAfkAlertAsync(string to, AfkInterval interval, int emailAlertDelaySeconds, CancellationToken ct) Task
        +SendSessionReportAsync(string to, DateTimeOffset start, DateTimeOffset end, int videoDelaySeconds, int emailAlertDelaySeconds, IReadOnlyList~AfkInterval~ intervals, IReadOnlyList~TrackedProgram~ programs, CancellationToken ct) Task
        +Dispose() void
    }

    class AfkMonitor {
        -IIdleDetector _idleDetector
        -VideoAlertPlayer _videoPlayer
        -ProgramTracker _programTracker
        -EmailService _emailService
        -List~AfkInterval~ _intervals
        +string LogFilePath
        +Start() void
        +PrintStatus() void
        +FinishAsync() Task~string~
        +Dispose() void
    }

    Program ..> IIdleDetector : cria via fabrica
    Program ..> AfkMonitor : instancia
    AfkMonitor *-- IIdleDetector : composicao
    AfkMonitor *-- VideoAlertPlayer : composicao
    AfkMonitor *-- ProgramTracker : composicao
    AfkMonitor *-- EmailService : composicao
    AfkMonitor *-- "0..*" AfkInterval : gerencia
    WindowsIdleDetector ..|> IIdleDetector : implementa
    LinuxWaylandIdleDetector ..|> IIdleDetector : implementa
    ProgramTracker *-- "0..*" TrackedProgram : rastreia
    EmailService ..> AfkInterval : formata HTML
    EmailService ..> TrackedProgram : formata HTML
```

### Estrutura de Diretórios

```text
afk-notifier/
├── .gitignore                          # Ignora bin/, obj/, logs/, libidle_wayland.so e gen/
├── AfkNotifier.sln                     # Solução do Visual Studio Community
├── AfkNotifier.csproj                  # Projeto .NET 10 (build condicional do .so apenas no Linux)
├── Program.cs                          # Ponto de entrada, prompts iniciais e saída (finish/Ctrl+C/Ctrl+D)
├── proposta_atv.pdf                    # Enunciado da atividade acadêmica
├── README.md                           # Documentação do projeto
├── videos/                             # Vídeos .mp4 sorteados ao detectar AFK
├── native/
│   ├── ext-idle-notify-v1.xml          # Especificação oficial do protocolo Wayland
│   ├── idle_wayland.c                  # Wrapper mínimo em C (libwayland-client + ext-idle-notify-v1)
│   └── build_linux.sh                  # Script de compilação da biblioteca compartilhada .so
└── src/
    ├── Models/
    │   ├── AfkInterval.cs              # Intervalo de inatividade (início, fim, vídeo e flag de alerta)
    │   └── TrackedProgram.cs           # Programa monitorado (nome, PID, StartTime real e tempo em foco)
    ├── Idle/
    │   ├── IIdleDetector.cs            # Interface polimórfica + fábrica por sistema operacional
    │   ├── WindowsIdleDetector.cs      # Implementação Windows via user32.dll!GetLastInputInfo
    │   └── LinuxWaylandIdleDetector.cs # Implementação Linux via P/Invoke em libidle_wayland.so
    └── Services/
        ├── VideoAlertPlayer.cs         # Sorteio e janela de vídeo em loop (WPF no Win / mpv no Linux)
        ├── ProgramTracker.cs           # Monitoramento contínuo de janelas e tempo em foco (Win/Linux)
        ├── EmailService.cs             # Geração de HTML e envio HTTPS via Google Apps Script Relay
        └── AfkMonitor.cs               # Orquestrador, timer de alerta, gravação de log e consolidação
```

---

## 📧 4. Envio de E-mails via Google Apps Script Relay

Para permitir que múltiplos usuários executem o projeto imediatamente **sem expor senhas de app ou credenciais IMAP pessoais no código-fonte** (e mantendo **zero pacotes NuGet externos**), o `EmailService` realiza requisições `POST` JSON via `HttpClient` + `System.Text.Json` para um micro-relay publicado no **Google Apps Script**:

- O serviço no Google valida um token compartilhado temporário (`token`) no corpo JSON e chama `MailApp.sendEmail({ to, subject, htmlBody, name: "AFK Notifier" })` — utilizando apenas a permissão restrita de envio (`script.send_mail`), sem qualquer acesso de leitura à caixa de entrada.
- O `HttpClient` padrão do .NET acompanha automaticamente o redirecionamento `302 Found` do Google Apps Script até a resposta JSON (`{ "ok": true, "remainingQuota": ... }`).
- Se o usuário permanecer inativo pelo atraso configurado após o vídeo abrir, um alerta imediato é enviado; ao encerrar com **`finish`**, **`Ctrl+C`** ou **`Ctrl+D`**, o relatório HTML consolidado completo é enviado ao destinatário informado.

---

## ▶️ 5. Como Compilar e Executar

### Windows (Setup Zero)

**Pré-requisitos**: apenas [.NET 10 SDK](https://dotnet.microsoft.com/download) (ou Visual Studio Community abrindo `AfkNotifier.sln`). Nenhuma ferramenta C ou player externo precisa ser instalado — o Windows utiliza `user32.dll` (`GetLastInputInfo`, `GetForegroundWindow`, `GetWindowThreadProcessId`) e **WPF `MediaElement`** nativo para exibir o vídeo em janela.

```powershell
cd afk-notifier
dotnet run
```

### Linux (Wayland)

**Pré-requisitos** *(exigidos apenas no Linux)*:
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Ferramentas nativas (`gcc`, `wayland-scanner` e cabeçalhos `wayland-client`):
  - **Arch / CachyOS**: `sudo pacman -S gcc wayland wayland-protocols mpv`
  - **Ubuntu / Debian**: `sudo apt install gcc libwayland-dev wayland-protocols mpv`
- Um reprodutor de vídeo no `PATH`: **`mpv`** (recomendado), `vlc` ou `ffplay`.
- No compositor **Hyprland**, utiliza `hyprctl` (`clients -j` / `activewindow -j`) para rastrear janelas gráficas e tempo em foco; em outros ambientes Linux usa `/proc/<pid>` com filtro de processos de sistema.

Ao executar `dotnet build` ou `dotnet run` no Linux, o `AfkNotifier.csproj` compila automaticamente `native/libidle_wayland.so` via `native/build_linux.sh` caso ainda não exista:

```bash
cd afk-notifier
dotnet run
```

### Comandos Disponíveis Durante a Execução

1. Ao iniciar, informe:
   - O **e-mail de destino**;
   - O **tempo sem atividade para abrir o vídeo** (em segundos);
   - O **tempo após o vídeo abrir para enviar e-mail de alerta** (em segundos).
2. Durante o monitoramento em background:
   - `status` — exibe um resumo parcial da sessão atual (tempo decorrido, episódios AFK e programas mais usados);
   - `finish`, `Ctrl+C` ou `Ctrl+D` — encerra o monitoramento, fecha eventual vídeo em reprodução, grava o resumo consolidado em `logs/afk_session_*.log` e envia o relatório final por e-mail.
