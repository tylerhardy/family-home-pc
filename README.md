# Family Home PC

Part of **Family Home Screen**, with [Family Home TV](https://github.com/tylerhardy/family-home-tv): the house rules, sent from a
parent's phone to each screen in the home.

Timed sessions for kids on a shared Windows PC, run from a parent page on your phone.

A parent presses **Start** on the page, picks the kid and a length, and unlocks the PC. Time counts only while
the kid is playing: a game pauses after a couple of minutes with no keyboard, mouse or controller input, and a
browser counts the whole time it's in front. When time is up, the sound mutes, a countdown pill sits on top (it can be dragged aside, not closed)
until the end; then the games used in the session close and the PC locks. **Outside a session
nothing is counted, recorded or controlled**, so another adult or homework on the same Windows account is left alone.

It's two parts you run yourself, with no cloud service:

- **The server** (`server/`): one Python file, standard library only, and the parent page. It needs a proxy in
  front that signs parents in (see [Install](#install)).
- **The PC app** (`agent/`): a small tray app for Windows 10 and 11 (C#, .NET 8), one per PC, that reports to
  your server and carries out its commands. Its rules (what a session's end closes, the tray icon, the offline PIN)
  live in `core/`, with nothing from Windows in them, and are tested in `tests/`.

## What it does

**On the page** (four tabs: Today, Activity, Rules, PCs)
- Start a session per kid with a length (defaults for weekdays and weekends), add or take away time, pause,
  **End now** (close the session's games and lock).
- See what's playing, for how long and whether it's counting; **look at the screen** during a session.
- Answer the kids' requests (start, more time, a pause), close a program, send a message, lock, sign out,
  restart or shut down the PC.
- A week per kid, the sessions, an event log; alerts and a Sunday summary to Discord (optional).
- Update each PC's app with a button.

**On the PC**
- A tray icon with the minutes left, warnings at 5 and 1 minutes, a window with the time as a ring, and buttons
  for a kid to start their own session (today's default length) or ask a parent for more time or a pause; a **PC time** shortcut on the desktop.
- **Parent** in that window: with the parent PIN set on the page, most of the page right on the PC: the session
  (start, change the time, pause, end), close a program, the rules, each kid's time, update, lock, sign out,
  restart, shut down, or close the app until the next sign-in.

## What it doesn't do

- It can't unlock the PC: a parent unlocks it as usual (in person or by remote desktop).
- It isn't a security boundary. The app runs as the signed-in user, so Task Manager can end it; if it stops
  reporting without a goodbye, the page and Discord say so. Use it with kids, not against a determined teenager.
- Time is counted on the server, so a PC off the network doesn't run its session down.
- A game in exclusive fullscreen can draw over the countdown pill, and can come out black in a screenshot.

## Install

**Server.** Copy `server/` (or `server.zip` from a release) to a machine that runs Docker, and start it with
[`docker-compose.example.yml`](server/docker-compose.example.yml). Then:

1. Put it behind your reverse proxy with forward auth (Authelia, Authentik, oauth2-proxy...) on `/` and `/api/`,
   so the proxy signs parents in and sets `Remote-User`. Leave `/pc/` without it: each PC has its own key.
   The page answers only with `TRUST_PROXY_AUTH=1`, which says such a proxy is in front. **Never expose it
   without one**: the page has no login of its own.
2. Set `PAGE_URL` to the page's address. Changes must come from that origin.
3. Put the release's `PcAgent.exe`, `install.ps1` and `version.json` in `data/agent/`; the page offers them.

Tests: `cd server && python3 -m unittest test_server`. The app's: `dotnet test tests`. Lint: `ruff check server`.

**Each PC.** Signed in as the account the kids use:

1. On the page's PCs tab, add the PC and copy the line it shows (its key is shown once).
2. Download `PcAgent.exe` and `install.ps1` from that tab into one folder, open PowerShell there and run the line.
   It installs the .NET 8 Desktop Runtime with `winget` if it's missing, copies the app to
   `%LOCALAPPDATA%\PcCompanion`, starts it at every sign-in, and puts **PC time** on the desktop.
3. `install.ps1 -Uninstall` removes the app, its task, its shortcut and its settings.

Windows 11's **Smart App Control** blocks unsigned apps it doesn't know. Releases aren't code-signed yet (see
[Code signing policy](#code-signing-policy)); until they are, Smart App Control has to be off on the PC.

**Build it yourself.** `dotnet publish agent/PcAgent.csproj -c Release -o out` (Windows, or Linux with the .NET 8
SDK: the project sets `EnableWindowsTargeting`).

## Privacy

See [PRIVACY.md](PRIVACY.md). In short: the PC app talks only to the server you set up, and the server keeps
what's in front only during a session; screenshots stay in its memory for 10 minutes at most.

## Code signing policy

Releases are built from this repository by [GitHub Actions](.github/workflows/release.yml) on a version tag.
They aren't code-signed yet: an application to the [SignPath Foundation](https://signpath.org) for free signing
of open-source projects is planned. Each release lists SHA-256 sums for its files.

- Committers and reviewers: [@tylerhardy](https://github.com/tylerhardy)
- Approvers: [@tylerhardy](https://github.com/tylerhardy)

## Contributing

Bug reports and ideas are welcome as issues. Before writing code, open an issue first: see
[CONTRIBUTING.md](CONTRIBUTING.md).

## License

[MIT](LICENSE).
