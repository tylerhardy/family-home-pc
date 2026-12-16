# Contributing

Thanks for wanting to help.

- **Bugs and ideas:** open an issue. Say which Windows version, which app version (in the tray menu), and what you
  expected to happen.
- **Security problems:** don't open an issue; see [SECURITY.md](SECURITY.md).
- **Code:** open an issue first, so we can agree on the change before you spend time on it. Pull requests are
  accepted only from contributors who have signed a contributor license agreement, which lets the project keep
  choosing its license. We'll send it when a pull request is on the way.

## Working on it

| What | Where | Check |
|---|---|---|
| The server and the parent page | `server/` (Python standard library only) | `cd server && python3 -m unittest test_server`, `ruff check server` |
| The app's rules, no Windows needed | `core/` | `dotnet test tests` |
| The Windows app | `agent/` | `dotnet publish agent/PcAgent.csproj -c Release -o out` |

Warnings fail the build. Add a test with any change to `core/` or the server. The app's windows and its Windows
calls can only be tested on a real PC: say in the pull request what you tried there.
