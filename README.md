# Projetos — Programação Orientada a Objetos (POO)

Repositório destinado aos projetos desenvolvidos na disciplina de **Programação Orientada a Objetos (POO)** em **C# (.NET 10)** na **Universidade Federal de São Paulo (Unifesp)**.

## Projetos

| Projeto | Diretório | Descrição |
| --- | --- | --- |
| **Blackjack (21)** | [`blackjack/`](blackjack/) | Implementação do jogo de cartas Blackjack (21) com interface gráfica em **Raylib-cs**, aplicando encapsulamento, herança (`Dealer : Player`), associação, composição e sobrecarga de operadores. Veja os detalhes em [`blackjack/README.md`](blackjack/README.md). |
| **Pong (Tênis de Mesa)** | [`pong/`](pong/) | Implementação do jogo Pong com interface gráfica em **Raylib-cs**, estruturada com classes de domínio (`Ball`, `Paddle`, `Player`), componente de interface (`Button`) e loop de lógica em thread dedicada (`PongGame`). |
| **AFK Notifier** | [`afk-notifier/`](afk-notifier/) | Aplicação Console multiplataforma para monitoramento ético de inatividade (`user32.dll` no Windows e wrapper C com `libwayland-client` + `ext-idle-notify-v1` no Linux), alerta em janela de vídeo, rastreamento contínuo de programas e envio de relatórios por e-mail via Google Apps Script Relay. |

## Pré-requisitos

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Ambiente com suporte gráfico para execução da biblioteca **Raylib-cs** (`8.1.0`) nos projetos gráficos (`blackjack` e `pong`)
- No Linux, para o **AFK Notifier**: sessão Wayland com `ext-idle-notify-v1`, `gcc`, `wayland-scanner` (`wayland`) e `mpv` (ou `vlc`/`ffplay`)

## Como executar

Acesse o diretório do projeto desejado e execute com o .NET CLI:

```bash
# Exemplo: Blackjack
cd blackjack
dotnet run
```

```bash
# Exemplo: Pong
cd pong
dotnet run
```

```bash
# Exemplo: AFK Notifier
cd afk-notifier
dotnet run
```
