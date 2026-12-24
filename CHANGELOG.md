# Changelog

What changed for the people using it. Versions are the PC app's (`agent/PcAgent.csproj`) and match the release tags.

## Unreleased

- With two or more PCs, the Today tab starts with one line per PC: who, what, and the time left. Tap it for the card.
- "Now playing" counts from the start of the session, not from before it.
- The app's rules moved into `core/`, with tests; warnings now fail the build, and the server is linted. No change
  in how it behaves.

## 0.8.6 (2026-12-16)

- The countdown pill stays until the end of the time to save; the screen is no longer covered in its last minute.
- The tray menu and the status window no longer close by themselves during the time to save.

## 0.8.5 and earlier

The first public release. See the README for what it does.
