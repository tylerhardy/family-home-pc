# Security

Please report a vulnerability privately through GitHub's **Report a vulnerability** (the Security tab), not in a
public issue. I'll answer within a week.

What the design relies on, so you can judge a report against it:

- The parent page has no login of its own. It must sit behind a proxy that signs parents in and sets
  `Remote-User`, and it answers only with `TRUST_PROXY_AUTH=1`. Changes must also carry the page's `Origin`.
- `/pc/` is for the PCs, each with its own random key (stored hashed); removing a PC revokes it.
- The PC app runs as the signed-in Windows user and isn't a security boundary: that user can end it, and can
  read its key from `%LOCALAPPDATA%\PcCompanion`.
