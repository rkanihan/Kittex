# Kittex

Kittex is a kitten-themed desktop workspace for AI conversations and project work. The current Windows build opens a local demo chat that runs offline without a provider account. Conversations and drafts are saved locally; replies can be stopped, copied, or regenerated, and conversations can be searched, renamed, and deleted. The app also supports named OpenAI and Anthropic API profiles with Windows credential storage and links to the bundled development plan and checklist.

**[Read the full development plan](docs/development-plan.html)** for the provider access matrix, architecture, milestones, acceptance checks, performance targets and first sprint. Open the HTML file locally to read or print it.

To use an API account, add a named OpenAI or Anthropic profile and enter its API key and model ID. You can validate the key and list models, select a discovered model, or enter a model ID manually. For an Anthropic key that spans workspaces, supply the optional workspace ID. You can attach supported PNG, JPEG, GIF or WebP images, PDFs, and UTF-8 text files; Kittex explains unsupported inputs before sending and previews any context or earlier attachments that a newly selected model cannot accept. Switching billing accounts or continuing with omitted attachments requires review. Provider-reported usage and the account, model and attachments associated with each turn are kept with the conversation. API billing applies; the local demo remains available without an account. Offline core, attachment, model-switch, oversized-context, fragmented-stream and multi-provider fixture checks passed. Live OpenAI and Anthropic response verification and live multi-provider acceptance remain open.

## Run from source

Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). Run the following from the repository root.

```sh
dotnet restore Kittex.slnx --locked-mode
dotnet build Kittex.slnx --configuration Release --no-restore
dotnet run --project src/Kittex.Desktop --configuration Release --no-build
```

On the Windows machine used for initial setup, a verified SDK is also available in the ignored `.dotnet` directory. To use it with these commands in PowerShell, prepend it to the path for the current terminal session.

```powershell
$env:PATH = "$(Resolve-Path .dotnet);$env:PATH"
```

The private GitHub origin is `rkanihan/Kittex`. The first [hosted Windows CI run](https://github.com/rkanihan/Kittex/actions/runs/45483867936) passed. The preliminary measurement script is [eng/Measure-ChatBaseline.ps1](eng/Measure-ChatBaseline.ps1).

## Build a standalone Windows copy

```sh
dotnet restore Kittex.slnx --locked-mode
dotnet publish src/Kittex.Desktop --configuration Release --runtime win-x64 --self-contained true --no-restore --output artifacts/win-x64
```

Launch `artifacts/win-x64/Kittex.exe`. Keep the output directory together. It contains the runtime, native libraries, font license and the plan opened by the app. This is an unsigned local development build.

## Project layout

| Location | Purpose |
| --- | --- |
| `Kittex.slnx`, `global.json` | Desktop solution and .NET 10 SDK selection |
| `src/Kittex.Desktop/` | Avalonia chat window, Windows credential storage, local art and resources |
| `src/Kittex.Core/` | Conversation storage, provider contracts and adapters |
| `tests/Kittex.Core.Checks/` | Local history and provider fixture checks |
| `docs/development-plan.html` | Canonical development plan, copied into build and publish output |

Windows 11 x64 is the first tested target. The roadmap schedules account connections, chat and work modes, artifact editing, integrations and computer control. The first chat milestone has local history and a cancellable demo; multi-provider acceptance remains in progress.
