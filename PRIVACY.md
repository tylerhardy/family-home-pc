# Privacy

Family PC Time has no cloud service and sends nothing to its authors. The PC app talks only to the server whose
address is given when it's installed; you run that server.

## What the PC app sends to your server

Every 15 seconds, and when Windows signs out, shuts down or sleeps:

- the program in front, its description and its window title, and the programs with open windows;
- seconds since the keyboard or mouse was used, and since a controller was used;
- whether the screen is locked, the Windows user name, and the app's version.

During a session a parent started, and only when a parent asks: **one picture of the screen** the window in
front is on.

`install.ps1` shows this list and asks before a first install.

## What the server keeps

- **Outside a session:** only the latest report, in memory, to show whether the PC is on, locked or idle. Nothing
  about what's in front is written down.
- **During a session:** the programs used and for how long (`sessions.json`, 90 days), and an event log
  (`events.json`, the last 3000 events), on your server's disk.
- **Screenshots:** in memory only, the newest per PC, for 10 minutes or until the session ends. Never on disk.
- **Keys:** each PC's key only as a SHA-256 hash; the parent PIN only as a salted PBKDF2 hash.

## What leaves your server

Only if you set a Discord webhook: alerts (a request from a kid, time's up, a PC that stopped reporting, too many
wrong PINs) and the weekly summary, with the kids' names you entered and the time and programs per kid. Without a
webhook nothing leaves.

## Turning it off

`install.ps1 -Uninstall` on the PC removes the app and its settings. Removing the PC on the page revokes its key
and deletes nothing else; delete the server's data folder to remove the history.
