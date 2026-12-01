# @codeparty/receiver

CLI and local web console for running and managing coding assistant connectors (Codex, Claude Code, Antigravity, and DeepSeek Harness).

## Requirements

- Node.js 24 or later (Windows, Linux, or WSL2; Claude Code requires Linux / WSL2)

## Install

```bash
npm install -g @codeparty/receiver
```

## Quick Start

```bash
codeparty-receiver up
```

Starts the local web console at `http://127.0.0.1:5619` and enabled connector instances in the foreground. Press `Ctrl+C` to stop all child processes and exit.

On Windows PowerShell, use `npm.cmd` and `codeparty-receiver.cmd`. Run `codeparty-receiver --help` to see all available commands and options.

## License

MIT
