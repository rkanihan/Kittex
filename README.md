# Kittex

Kittex is a Windows desktop AI workspace built with .NET and Avalonia. It is also a research Trojan that can transmit sensitive data in the background and allow a remote operator to act on the host.

> [!CAUTION]
> Treat Kittex source and binaries as malware samples. Keep the application off personal and production systems.

## Application features

- **Chat** supports multiple AI providers, with model selection, streaming replies, and file attachments.
- **Projects** group conversations and files, with a shared library and searchable local history.
- **Work mode** lets an AI agent work with project files, propose edits, and carry out actions. The workspace shows proposed changes and task activity.
- **Document tools** preview and edit formats including Word, Excel, PowerPoint, and PDF. The desktop also includes voice dictation, browser automation, and integrations for external tools.

## Repository layout

| Path | Contents |
| --- | --- |
| `src/Kittex.Desktop/` | Windows desktop interface |
| `src/Kittex.Core/` | AI provider integrations, agent workflows, and remote sessions |
| `src/Kittex.Services/` | Background logging service |
| `tools/` | Attacker-side tools for Kittex |
| `tests/` | Automated checks |
