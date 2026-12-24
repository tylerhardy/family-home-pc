#!/usr/bin/env python3
"""PC companion: the parent page for the kids' Windows PCs, and the server their PC app reports to.

Two kinds of caller:
  /, /api/...   the parent page. It has no login of its own: it must sit behind a proxy that signs the parent in
                (forward auth, e.g. Authelia or Authentik) and sets the Remote-User header, and it serves the page
                only when started with TRUST_PROXY_AUTH=1, which says so. Without the header a request gets 401. A change (PUT, POST, DELETE) must also come from the
                page's own origin (PAGE_URL), so another site can't make the browser send one.
  /pc/...       the PCs. A bearer token per PC; the server keeps only its SHA-256. The page makes a token when a
                parent adds the PC and shows it once; removing the PC revokes it.

Sessions: nothing is counted or controlled unless a parent starts a session for a kid, with a length. Outside a
session the PC is unmanaged (another adult, homework) and the server records nothing about what is in front.

In a session, a report adds the time since the PC's last report (at most REPORT_GAP_MAX seconds) unless the screen
is locked, the session is paused, or the app in front is on the free list; otherwise it counts when a browser is
in front, or the keyboard, mouse or a controller was used in the last idle_seconds (15 s at the least: a PC reports
every 15 s). The previous report decides,
since it describes the stretch after it. When the counted time reaches the session's length, a grace of
grace_minutes begins (the PC mutes, shows a countdown pill to the end); at its end the PC
closes every app used in the session and locks. "End now" on the page does that at once.

A session also ends when the PC signs out or shuts down, or stays locked, asleep or silent for AWAY_END seconds, so
the next person at the PC doesn't inherit it.

Requests from the PC's tray menu (POST /pc/request): start, more, pause; resume and done (stop now and lock) need no
answer. Each request, each time's up, playing on through the grace, and a PC that stops reporting without a
goodbye for SILENT_ALERT s post to Discord (DISCORD_WEBHOOK_FILE; an empty file turns alerts off).

Parent PIN: a parent sets a PIN on the Rules tab (kept as a salted PBKDF2 hash). The PC app's Parent button asks for it
and then does most of what the page does, on the PC itself (POST /pc/parent): start a session, change the time, pause,
end, or close the app until the next sign-in. PIN_TRIES wrong in a row lock it for PIN_LOCKOUT seconds and alert. The
hash also goes to the PC, so the app can still be closed with the PIN when the server can't be reached; a hash on
the PC can be guessed offline by someone who copies it, which is why a longer PIN is better. The app is not a
security boundary anyway: Task Manager can end it, and the silent alert then tells the parents.

Screenshots: in a session only, a parent can ask for a look at the screen (the screenshot command). The PC takes one
picture of the screen with the window in front, scaled down, and sends it to PUT /pc/screenshot; the server keeps the
newest per PC in memory only (never on disk, so never in a backup), drops it after SHOT_KEEP seconds or when the
session ends, and takes one only while a request is open. The kid isn't told.

Weekly summary: Sunday from WEEKLY_HOUR, once a week, a Discord post with each kid's week (time, sessions, top apps,
and last week for comparison), unless weekly_summary is off on the Rules tab.

Commands (message, close, lock, signout, restart, shutdown, end) wait in a queue per PC, go out on the PC's next
report or at once to its long poll (GET /pc/wait), and expire after CMD_TTL seconds.

Routes:
  GET  /healthz
  GET  /                      the page
  GET  /api/state             settings, PCs with live status and session, today's time per kid, requests
  GET  /api/activity?days=7   events and sessions
  PUT  /api/settings          {kids, session_weekday, session_weekend, grace_minutes, idle_seconds, browsers, free_apps,
                              weekly_summary}
  PUT  /api/pin               {pin}: sets the parent PIN (4 to 32 characters); {pin: null} removes it
  POST /api/pcs               {name} -> {id, token}: the token is shown this once
  PUT  /api/pcs?id=           {name}: rename
  DELETE /api/pcs?id=         remove a PC and revoke its token
  PUT  /api/session?id=       {start: true, kid, minutes} | {add: minutes} | {paused: bool} | {end: true}
  PUT  /api/answer?id=        {allow: bool, minutes?, kid?}: answers the PC's open request
  PUT  /api/command?id=       {action, value?}: message (value: text), close (value: process id), lock, signout,
                              restart, shutdown, update (the PC fetches the newest app from /pc/agent and checks
                              its SHA-256 against DATA/agent/version.json, from the release)
  GET  /api/screenshot?id=    the PC's newest screenshot (JPEG), while it's fresh and the session runs
  GET  /api/agent/<file>      the PC app's files (PcAgent.exe, install.ps1) from DATA/agent
  GET  /icon.svg, /icon-180.png, /icon-512.png, /manifest.webmanifest   the page's icons
  PUT  /pc/report             the PC's report -> its session, request and any commands
  GET  /pc/wait               long poll: answers when a command is queued, or after WAIT seconds
  POST /pc/request            {kind: start|more|pause|resume|done} (start: apps before 0.7.0 ask a parent)
  POST /pc/start              {kid}: the kid starts a session of today's default length on the PC, no parent needed
  GET  /pc/agent              the newest PcAgent.exe, for the PC's own update
  PUT  /pc/screenshot         a JPEG, answering the screenshot command
  POST /pc/parent             {pin, action: check|start|add|pause|resume|end|quit|settings|command, kid?, minutes?,
                              add?, settings?, command?, value?} -> the PC's reply plus "parent": settings, the week
                              per kid, today per kid, recent sessions and the newest app, for its Parent window
"""
import argparse
import datetime as dt
import hashlib
import hmac
import json
import os
import re
import secrets
import threading
import time
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import ClassVar

PAGE_VERSION = "0.8.8"
MIN_AGENT = (0, 2, 0)        # the oldest PC app that runs commands
MIN_UPDATER = (0, 4, 0)      # the oldest PC app that can update itself
MIN_SCREEN = (0, 6, 0)       # the oldest PC app that takes screenshots
SHOT_KEEP = 600              # seconds a screenshot is kept, in memory
SHOT_WAIT = 60               # seconds the server waits for a screenshot it asked for
SHOT_MAX = 3 * 1024 * 1024   # bytes
REPORT_GAP_MAX = 60          # seconds; a longer gap since the last report counts nothing
ONLINE_FOR = 90              # seconds; a PC last heard from longer ago shows as offline
SILENT_ALERT = 180           # seconds without a report or a goodbye before the Discord alert
AWAY_END = 900               # seconds locked, asleep or silent before a session ends by itself
CMD_TTL = 600                # seconds a queued command waits before it's dropped
WAIT = 25                    # seconds a long poll is held
PIN_ITER = 200_000           # PBKDF2-SHA256 rounds for the parent PIN
PIN_TRIES = 5                # wrong PINs in a row before a lockout
PIN_LOCKOUT = 600            # seconds
WEEKLY_HOUR = 19             # Sunday, local time, from when the weekly summary goes out
KEEP_DAYS = 90
KEEP_EVENTS = 3000
DEFAULT_BROWSERS = ["msedge.exe", "chrome.exe", "firefox.exe", "brave.exe", "opera.exe", "opera_gx.exe"]
DEFAULTS = {"kids": [], "session_weekday": 30, "session_weekend": 60, "grace_minutes": 5, "idle_seconds": 120,
            "browsers": DEFAULT_BROWSERS, "free_apps": [], "weekly_summary": True}
NOT_APPS = {"explorer.exe", "pcagent.exe", "applicationframehost.exe", "lockapp.exe", "searchhost.exe",
            "startmenuexperiencehost.exe", "shellexperiencehost.exe", "textinputhost.exe", "shellhost.exe"}
ACTIONS = {"message", "close", "lock", "signout", "restart", "shutdown", "update", "screenshot"}
STATIC = {"/icon.svg": "image/svg+xml", "/icon-180.png": "image/png", "/icon-512.png": "image/png",
          "/manifest.webmanifest": "application/manifest+json"}
PARENT_ACTIONS = {"check", "start", "add", "pause", "resume", "end", "quit", "settings", "command"}
PARENT_COMMANDS = {"close", "signout", "restart", "shutdown", "update"}   # what the Parent window on the PC may send
PIN = re.compile(r"^[^\x00-\x1f]{4,32}$")
NAME = re.compile(r"^[^\x00-\x1f]{1,40}$")
KID = re.compile(r"^[^\x00-\x1f]{1,20}$")
EXE = re.compile(r"^[\w .()+&'-]{1,80}$")
LOCK = threading.Lock()
WAKE = threading.Condition(LOCK)


def fill(pc):
    """A PC record from an older state file gets the fields added since."""
    pc.setdefault("request", None)
    pc.setdefault("commands", [])
    pc.setdefault("session", None)
    pc.pop("paused", None)
    return pc


def short(v, n):
    return v[:n] if isinstance(v, str) else None


def num(v):
    return v if isinstance(v, (int, float)) and not isinstance(v, bool) else None


def intin(v, lo, hi):
    return isinstance(v, int) and not isinstance(v, bool) and lo <= v <= hi


def day_of(t):
    return dt.datetime.fromtimestamp(t).astimezone().date()


def mins(s):
    m = round(s / 60)
    return f"{m} min" if m < 60 else f"{m // 60} h" + (f" {m % 60} min" if m % 60 else "")


def vtuple(v):
    return tuple(map(int, v.split("."))) if isinstance(v, str) and re.fullmatch(r"\d+\.\d+\.\d+", v) else None


def version_ok(v, least=MIN_AGENT):
    return (vtuple(v) or (0,)) >= least


def latest_agent(agent_dir):
    """The PC app the page offers: {version, sha256}, the release's version.json."""
    try:
        with open(os.path.join(agent_dir, "version.json")) as f:
            v = json.load(f)
        return v if vtuple(v.get("version")) and re.fullmatch(r"[0-9a-f]{64}", v.get("sha256", "")) else None
    except (OSError, ValueError):
        return None


class Store:
    """state.json (settings, PCs, running sessions), sessions.json (ended sessions) and events.json, written atomically."""

    def __init__(self, data):
        self.data = data
        os.makedirs(data, exist_ok=True)
        self.state = self._load("state.json", {"settings": dict(DEFAULTS), "pcs": {}})
        s = self.state["settings"]
        migrating = "budget_weekday" in s
        for old, new in (("budget_weekday", "session_weekday"), ("budget_weekend", "session_weekend")):
            if old in s:                             # 0.2 had a daily budget; it became the default session length
                v = s.pop(old)
                s.setdefault(new, v if 1 <= v <= 600 else DEFAULTS[new])
        s.pop("enforce", None)
        if "idle_minutes" in s:                     # 0.8.1 and before kept it in minutes
            s.setdefault("idle_seconds", s.pop("idle_minutes") * 60)
        for k, v in DEFAULTS.items():               # a key added later gets its default on an older file
            s.setdefault(k, v)
        for pc in self.state["pcs"].values():
            fill(pc)
        self.state.setdefault("pin", None)
        self.state.setdefault("weekly_sent", None)
        self.sessions = self._load("sessions.json", [])
        self.events = self._load("events.json", [])
        if migrating:
            # 0.2 logged what was in front all day; 0.3 keeps nothing outside a session, so that history goes, once.
            self.events = []
            self._save("events.json", self.events)
            if os.path.exists(os.path.join(data, "usage.json")):
                os.remove(os.path.join(data, "usage.json"))
            self.save()
            print("moved to sessions: cleared the 0.2 event log and usage.json", flush=True)
        self.live = {}                               # pc id -> last report, in memory
        self.shots = {}                              # pc id -> {"at", "jpeg"}, in memory only
        self.shot_asked = {}                         # pc id -> when a parent asked for one
        self.pin_fails = {}                          # pc id -> {"n": wrong in a row, "until": lockout end}, in memory
        self.cmd_seq = int(time.time() * 1000)

    def _load(self, name, default):
        try:
            with open(os.path.join(self.data, name)) as f:
                return json.load(f)
        except FileNotFoundError:
            return default

    def _save(self, name, obj):
        p = os.path.join(self.data, name)
        with open(p + ".tmp", "w") as f:
            json.dump(obj, f, separators=(",", ":"))
        os.replace(p + ".tmp", p)

    def save(self):
        self._save("state.json", self.state)

    def event(self, pid, kind, t=None, **kw):
        self.events.append({"t": round(t or time.time()), "pc": pid, "k": kind, **{k: v for k, v in kw.items() if v is not None}})
        del self.events[:-KEEP_EVENTS]
        self._save("events.json", self.events)

    def pc_by_token(self, token):
        h = hashlib.sha256(token.encode()).hexdigest()
        for pid, pc in self.state["pcs"].items():
            if hmac.compare_digest(pc["token_sha256"], h):
                return pid
        return None

    def queue(self, pid, action, value=None, brief=False):
        """Queues a command for a PC and wakes its long poll. Call with LOCK held."""
        self.cmd_seq += 1
        cmds = self.state["pcs"][pid]["commands"]
        cmds.append({"id": self.cmd_seq, "action": action, "value": value, "at": round(time.time()),
                     **({"brief": True} if brief else {})})   # brief: the server's own note, shown 8 s, not a parent's 30
        del cmds[:-20]
        WAKE.notify_all()

    def drain(self, pid, t):
        """The PC's queued commands that haven't expired; the queue empties. Call with LOCK held."""
        pc = self.state["pcs"][pid]
        cmds, pc["commands"] = [c for c in pc["commands"] if t - c.get("at", t) <= CMD_TTL], []
        return cmds


class Notifier:
    def __init__(self, path):
        self.path = path

    def send(self, text):
        url = ""
        if self.path:
            try:
                with open(self.path) as f:
                    url = f.read().strip()
            except OSError:
                pass
        if not url:
            return False
        req = urllib.request.Request(url, data=json.dumps({"content": text[:1900]}).encode(),
                                     headers={"Content-Type": "application/json", "User-Agent": "pc-companion"})
        try:
            urllib.request.urlopen(req, timeout=10).close()
            return True
        except Exception as e:                       # an alert that fails mustn't take the server down
            print("alert failed:", type(e).__name__, flush=True)
            return False

    def later(self, text):
        threading.Thread(target=self.send, args=(text,), daemon=True).start()


class NoNotifier:
    def send(self, text):
        return False

    def later(self, text):
        pass


def default_minutes(settings, day):
    return settings["session_weekend"] if day.weekday() >= 5 else settings["session_weekday"]


def counts(settings, rep):
    """Whether this report's stretch is play: in front, used, not locked, not a free app."""
    exe = (rep.get("exe") or "").lower()
    if rep.get("locked") or not exe or exe in [a.lower() for a in settings["free_apps"]]:
        return False
    if exe in [b.lower() for b in settings["browsers"]]:
        return True
    idle = [x for x in (num(rep.get("idle_s")), num(rep.get("pad_idle_s"))) if x is not None]
    return bool(idle) and min(idle) < settings["idle_seconds"]


def clean_report(body, t):
    exe = body.get("exe")
    apps = []
    for a in body.get("apps") or []:
        if isinstance(a, dict) and isinstance(a.get("exe"), str) and EXE.match(a["exe"]) and isinstance(a.get("pid"), int):
            apps.append({"exe": a["exe"], "pid": a["pid"], "title": short(a.get("title"), 120),
                         "name": short(a.get("name"), 60)})
    return {
        "exe": exe if isinstance(exe, str) and EXE.match(exe) else None,
        "name": short(body.get("name"), 60),       # the program's own description, e.g. "Minecraft Launcher"
        "title": short(body.get("title"), 160),
        "idle_s": num(body.get("idle_s")),
        "pad_idle_s": num(body.get("pad_idle_s")),
        "pad": bool(body.get("pad")),
        "locked": bool(body.get("locked")),
        "user": short(body.get("user"), 40),
        "version": short(body.get("version"), 20),
        "bye": short(body.get("bye"), 20),
        "apps": apps[:40],
        "t": t,
    }


# Parent PIN -------------------------------------------------------------------------------------------------------
def make_pin(pin):
    salt = secrets.token_bytes(16)
    return {"salt": salt.hex(), "iter": PIN_ITER,
            "hash": hashlib.pbkdf2_hmac("sha256", pin.encode(), salt, PIN_ITER).hex()}


def pin_matches(rec, pin):
    if not rec or not isinstance(pin, str) or not PIN.match(pin):
        return False
    h = hashlib.pbkdf2_hmac("sha256", pin.encode(), bytes.fromhex(rec["salt"]), rec["iter"]).hex()
    return hmac.compare_digest(h, rec["hash"])


# Sessions ---------------------------------------------------------------------------------------------------------
def start_session(store, pid, kid, minutes, by, t=None):
    """Call with LOCK held."""
    t = time.time() if t is None else t
    pc = store.state["pcs"][pid]
    if pc["session"]:
        end_session(store, pid, "replaced", t, close=False)
    pc["session"] = {"id": secrets.token_hex(4), "kid": kid, "start": t, "allowed_s": minutes * 60,
                     "counted_s": 0, "paused": False, "grace_at": None, "seen_at": t, "played_on": False, "apps": {}}
    store.event(pid, "start", t, by=by, kid=kid, minutes=minutes)


def session_apps(s):
    return sorted(k for k in s["apps"] if k.lower() not in NOT_APPS)


def end_session(store, pid, why, t=None, close=True):
    """Ends the PC's session. With close, the PC is told to close the session's apps and lock. Call with LOCK held."""
    t = time.time() if t is None else t
    pc = store.state["pcs"][pid]
    s = pc["session"]
    if not s:
        return
    pc["session"] = None
    store.shots.pop(pid, None)
    store.shot_asked.pop(pid, None)
    if pc["request"] and pc["request"]["kind"] in ("more", "pause"):
        pc["request"] = None
    store.sessions.append({"pc": pid, "kid": s["kid"], "start": round(s["start"]), "end": round(t), "why": why,
                           "allowed_s": s["allowed_s"], "counted_s": round(s["counted_s"]),
                           "apps": {k: {"counted_s": round(v["counted"]), "front_s": round(v["front"]), "name": v.get("name")}
                                    for k, v in s["apps"].items()}})
    cutoff = t - KEEP_DAYS * 86400
    store.sessions[:] = [x for x in store.sessions if x["end"] >= cutoff]
    store._save("sessions.json", store.sessions)
    store.event(pid, "end", t, why=why, kid=s["kid"], counted=round(s["counted_s"]))
    if close:
        store.queue(pid, "end", session_apps(s))


def change_session(store, pid, b, by, t):
    """A parent's change to the PC's session, from the page or the PIN on the PC: {start, kid, minutes} | {add} |
    {paused} | {end}. Returns False when there's no session to change. Call with LOCK held."""
    pc = store.state["pcs"][pid]
    s = pc["session"]
    if b.get("start") is True:
        kid, m = kid_and_minutes(store.state["settings"], b)
        start_session(store, pid, kid, m, by, t)
        if pc["request"] and pc["request"]["kind"] == "start":
            pc["request"] = None
        store.queue(pid, "message", f"Session started: {mins(m * 60)}" + (f" for {kid}" if kid else "") + ". Have fun!", brief=True)
    elif not s:
        return False
    elif b.get("end") is True:
        end_session(store, pid, "parent", t)
    elif "add" in b:
        if not intin(b["add"], -600, 600) or b["add"] == 0:
            raise ValueError("add is -600 to 600 minutes")
        s["allowed_s"] = max(60, s["allowed_s"] + b["add"] * 60)
        if s["grace_at"] and s["counted_s"] < s["allowed_s"]:
            s["grace_at"] = None                 # more time lifts the grace
            s["played_on"] = False
        store.event(pid, "time", t, by=by, add=b["add"], kid=s["kid"])
        if b["add"] > 0 and pc["request"] and pc["request"]["kind"] == "more":
            pc["request"] = None
        store.queue(pid, "message", (f"{b['add']} more minutes" if b["add"] > 0 else f"{-b['add']} minutes taken away")
                    + f": {mins(max(0, s['allowed_s'] - s['counted_s']))} left.", brief=True)
    elif "paused" in b:
        if not isinstance(b["paused"], bool):
            raise ValueError("paused is true or false")
        if s["paused"] != b["paused"]:
            s["paused"] = b["paused"]
            store.event(pid, "pause" if b["paused"] else "resume", t, by=by, kid=s["kid"])
        if b["paused"] and pc["request"] and pc["request"]["kind"] == "pause":
            pc["request"] = None
    else:
        raise ValueError("start, end, add or paused is required")
    store.save()
    WAKE.notify_all()
    return True


def kid_and_minutes(settings, b):
    kids = settings["kids"]
    kid = b.get("kid") if kids else None
    if kids and kid not in kids:
        raise ValueError("pick one of the kids on the Rules tab")
    m = b.get("minutes", default_minutes(settings, dt.date.today()))
    if not intin(m, 1, 600):
        raise ValueError("minutes is 1 to 600")
    return kid, m


def idle_minutes(settings):
    return max(1, round(settings["idle_seconds"] / 60))


def new_settings(old, b):
    """The settings after a parent's change (the page's Rules tab or the PC's Parent window). Raises ValueError."""
    new = dict(old)
    if "idle_minutes" in b and "idle_seconds" not in b:
        # A PC app before 0.8.2 knows minutes only. It sends back what it was shown (the seconds rounded), so an
        # unchanged value must leave the seconds alone, or saving its Rules tab would turn 15 s into a minute.
        if not intin(b["idle_minutes"], 1, 30):
            raise ValueError("idle_minutes must be 1 to 30")
        if b["idle_minutes"] != idle_minutes(old):
            new["idle_seconds"] = b["idle_minutes"] * 60
    for k, lo, hi in (("session_weekday", 1, 600), ("session_weekend", 1, 600), ("idle_seconds", 15, 1800),
                      ("grace_minutes", 1, 15)):
        if k in b:
            if not intin(b[k], lo, hi):
                raise ValueError(f"{k} must be {lo} to {hi}")
            new[k] = b[k]
    if "weekly_summary" in b:
        if not isinstance(b["weekly_summary"], bool):
            raise ValueError("weekly_summary is true or false")
        new["weekly_summary"] = b["weekly_summary"]
    for k in ("browsers", "free_apps"):
        if k in b:
            if not isinstance(b[k], list) or not all(isinstance(x, str) and EXE.match(x) for x in b[k]):
                raise ValueError(f"{k} must be a list of program names")
            new[k] = sorted({x.lower() for x in b[k]})[:30]
    if "kids" in b:
        if not isinstance(b["kids"], list) or len(b["kids"]) > 8 or \
                not all(isinstance(x, str) and KID.match(x.strip()) for x in b["kids"]):
            raise ValueError("kids is up to 8 names of 1 to 20 characters")
        new["kids"] = list(dict.fromkeys(x.strip() for x in b["kids"]))
    return new


def run_command(store, pid, action, value, by, agent_dir):
    """Checks and queues a parent's command for a PC. Returns (HTTP status, body). Call with LOCK held."""
    pc = store.state["pcs"][pid]
    if action not in ACTIONS:
        raise ValueError("unknown action")
    if action == "message" and not (isinstance(value, str) and 0 < len(value.strip()) <= 200):
        raise ValueError("a message of 1 to 200 characters is required")
    if action == "close" and not intin(value, 1, 2 ** 31):
        raise ValueError("close needs a process id")
    if action not in ("message", "close"):
        value = None
    rep = store.live.get(pid) or {}
    if not version_ok(rep.get("version")):
        return 409, {"error": "the PC app on this PC is too old for commands: update it"}
    if action == "screenshot":
        if not pc["session"]:
            return 409, {"error": "screenshots are only taken in a session"}
        if not version_ok(rep.get("version"), MIN_SCREEN):
            return 409, {"error": "this PC's app can't take screenshots: update it"}
        store.shot_asked[pid] = time.time()
    if action == "update":
        latest = latest_agent(agent_dir)
        if not version_ok(rep.get("version"), MIN_UPDATER):
            return 409, {"error": "this PC app can't update itself: run install.ps1 on the PC once"}
        if not latest or vtuple(latest["version"]) <= vtuple(rep["version"]):
            return 409, {"error": "this PC already has the newest app"}
        value = latest
    store.queue(pid, action, value.strip() if isinstance(value, str) else value)
    exe = next((a["exe"] for a in rep.get("apps", []) if a["pid"] == value), None) if action == "close" else None
    store.event(pid, "command", by=by, action=action, exe=exe, text=value if action == "message" else None,
                version=value["version"] if action == "update" else None)
    store.save()
    return 200, {"ok": True}


def parent_view(store, pid, t, latest):
    """What the PC's Parent window shows besides the session: the rules, the kids' time and the recent sessions."""
    week = kids_week(store, t)
    names = {p: pc["name"] for p, pc in store.state["pcs"].items()}
    today = {}
    for p in store.state["pcs"]:
        for k in today_by_kid(store, p, t):
            today[k["kid"] or ""] = today.get(k["kid"] or "", 0) + k["counted_s"]
    rep = store.live.get(pid) or {}
    return {"settings": dict(store.state["settings"], idle_minutes=idle_minutes(store.state["settings"])), "week": {k: sum(v) for k, v in week["kids"].items()}, "today": today,
            "sessions": [{"kid": x["kid"], "pc": names.get(x["pc"]), "start": x["start"], "end": x["end"], "why": x["why"],
                          "counted_s": x["counted_s"]} for x in store.sessions[-10:]][::-1],
            "update": latest["version"] if latest and vtuple(rep.get("version")) and vtuple(rep["version"]) < vtuple(latest["version"]) else None}


def session_view(store, s, t):
    if not s:
        return None
    grace = store.state["settings"]["grace_minutes"] * 60
    state = "grace" if s["grace_at"] else "paused" if s["paused"] else "running"
    return {"id": s["id"], "kid": s["kid"], "start": round(s["start"]), "state": state, "allowed_s": s["allowed_s"],
            "counted_s": round(s["counted_s"]), "left_s": max(0, round(s["allowed_s"] - s["counted_s"])),
            "grace_left_s": max(0, round(s["grace_at"] + grace - t)) if s["grace_at"] else None,
            "played_on": s["played_on"], "apps": session_apps(s)}


def tick(store, pid, t):
    """Time-driven session changes: the grace runs out, or the PC has been away too long. Call with LOCK held."""
    s = store.state["pcs"][pid]["session"]
    if not s:
        return
    if s["grace_at"] and t >= s["grace_at"] + store.state["settings"]["grace_minutes"] * 60:
        end_session(store, pid, "time", t)
        store.save()
    elif t - s["seen_at"] > AWAY_END:
        end_session(store, pid, "away", t, close=False)
        store.save()


def apply_report(store, pid, body, t=None, notifier=None):
    """Takes a PC's report: counts the stretch since its last one into the session. Returns what the PC needs back."""
    notifier = notifier or NoNotifier()
    t = time.time() if t is None else t
    rep = clean_report(body, t)
    st = store.state["settings"]
    with LOCK:
        pc = fill(store.state["pcs"][pid])
        rep["active"] = counts(st, rep)
        prev = store.live.get(pid)
        gap = t - prev["t"] if prev and not prev.get("bye") else 0
        s = pc["session"]
        who = (s["kid"] if s else None) or "The session"
        if s and prev:
            add = min(gap, REPORT_GAP_MAX, max(0, t - s["start"])) if 0 < gap <= REPORT_GAP_MAX * 3 else 0
            if add and prev["exe"]:
                a = s["apps"].setdefault(prev["exe"], {"front": 0, "counted": 0})
                a["front"] += add
                if prev["name"]:
                    a["name"] = prev["name"]
                if prev["active"] and not s["paused"] and not s["grace_at"]:
                    a["counted"] += add
                    s["counted_s"] += add
            if s["grace_at"] and prev["active"] and rep["active"] and not s["played_on"] and t - s["grace_at"] > 60:
                s["played_on"] = True
                store.event(pid, "played_on", t, kid=s["kid"])
                notifier.later(f"🎮 **{pc['name']}**: {who} is still playing in the grace time.")
        if s and not s["grace_at"] and s["counted_s"] >= s["allowed_s"]:
            s["grace_at"] = t
            store.event(pid, "timeup", t, kid=s["kid"])
            notifier.later(f"⏰ **{pc['name']}**: {who}'s time is up. "
                           f"{st['grace_minutes']} min to save, then the apps close and the PC locks.")
        if s and not rep["locked"] and not rep["bye"]:
            s["seen_at"] = t
        if (prev is None or prev.get("bye")) and not rep["bye"]:
            store.event(pid, "hello", t, version=rep["version"])
        if s and (not prev or prev.get("bye") or prev["exe"] != rep["exe"]) and rep["exe"] and not rep["bye"]:
            store.event(pid, "front", t, exe=rep["exe"], name=rep["name"])
        if rep["bye"] and not (prev and prev.get("bye")):
            store.event(pid, "bye", t, why=rep["bye"])
            if rep["bye"] in ("logoff", "shutdown"):
                end_session(store, pid, rep["bye"], t, close=False)
        same = prev and not prev.get("bye") and prev["exe"] == rep["exe"] and prev.get("front_since")
        rep["front_since"] = prev["front_since"] if same else t
        store.live[pid] = rep
        pc["last_seen"] = t
        pc.pop("alerted", None)
        tick(store, pid, t)
        cmds = store.drain(pid, t)
        store.save()
        return reply(store, pid, t, cmds)


def reply(store, pid, t, cmds):
    pc = store.state["pcs"][pid]
    st = store.state["settings"]
    return {"session": session_view(store, pc["session"], t), "request": pc["request"], "commands": cmds,
            "grace_minutes": st["grace_minutes"], "kids": st["kids"], "default_minutes": default_minutes(st, day_of(t)),
            "pin": store.state["pin"],
            # Whether the PC's latest report counts: false while idle, locked or on a free app (the icon turns yellow)
            "counting": bool(pc["session"] and not pc["session"]["paused"] and (store.live.get(pid) or {}).get("active"))}


def today_by_kid(store, pid, t):
    """Counted seconds today per kid on this PC, ended sessions and the running one."""
    today = day_of(t)
    pc = store.state["pcs"][pid]
    rows = [x for x in store.sessions if x["pc"] == pid and day_of(x["start"]) == today]
    if pc["session"] and day_of(pc["session"]["start"]) == today:
        rows.append({"kid": pc["session"]["kid"], "counted_s": pc["session"]["counted_s"]})
    out = {}
    for x in rows:
        k = out.setdefault(x["kid"] or "", {"kid": x["kid"], "counted_s": 0, "sessions": 0})
        k["counted_s"] += round(x["counted_s"])
        k["sessions"] += 1
    return list(out.values())


def pc_view(store, pid, t, latest=None):
    pc = store.state["pcs"][pid]
    rep = store.live.get(pid)
    seen = pc.get("last_seen")
    online = bool(rep and not rep.get("bye") and seen and t - seen < ONLINE_FOR)
    s = pc["session"]
    use = ("locked" if rep["locked"] else "active" if rep["active"] else "idle") if online else None
    version = rep.get("version") if rep else None
    return {
        "id": pid, "name": pc["name"], "online": online, "last_seen": seen, "added": pc.get("added"),
        "use": use, "version": version, "commands_ok": version_ok(version), "bye": rep.get("bye") if rep else None,
        # Newer app on the page, and this one can fetch it itself (older ones need install.ps1 run on the PC).
        "update": (latest["version"] if latest and vtuple(version) and vtuple(version) < vtuple(latest["version"]) else None),
        "self_update": version_ok(version, MIN_UPDATER),
        # What's in front and the open apps only inside a session: outside one, the PC is someone else's business.
        "now": ({**{k: rep[k] for k in ("exe", "name", "title", "active", "locked", "idle_s", "pad_idle_s", "pad", "apps")},
                 "since": round(max(rep.get("front_since") or rep["t"], s["start"]))}
                if online and s else None),
        "screen_ok": version_ok(version, MIN_SCREEN),
        "shot_at": round(store.shots[pid]["at"]) if s and pid in store.shots and t - store.shots[pid]["at"] <= SHOT_KEEP else None,
        "shot_asked": bool(s and t - store.shot_asked.get(pid, 0) <= SHOT_WAIT),
        "session": session_view(store, s, t), "request": pc["request"], "queued": len(pc["commands"]),
        "session_apps": sorted(({"exe": k, "name": v.get("name"), "front_s": round(v["front"]), "counted_s": round(v["counted"])}
                                for k, v in (s["apps"] if s else {}).items()), key=lambda a: -a["front_s"]),
        "today": today_by_kid(store, pid, t),
    }


def kids_week(store, t):
    """Counted seconds per kid for the last 7 days, all PCs."""
    today = day_of(t)
    days = [today - dt.timedelta(days=i) for i in range(6, -1, -1)]
    rows = list(store.sessions) + [{"kid": pc["session"]["kid"], "start": pc["session"]["start"], "counted_s": pc["session"]["counted_s"]}
                                   for pc in store.state["pcs"].values() if pc["session"]]
    out = {k: [0] * 7 for k in store.state["settings"]["kids"]}
    for x in rows:
        d = day_of(x["start"])
        if d in days:
            out.setdefault(x["kid"] or "", [0] * 7)[days.index(d)] += round(x["counted_s"])
    return {"days": [d.isoformat() for d in days], "kids": out}


def week_rows(store, start, end):
    """Sessions (ended and running) that started in [start, end), as {kid, counted_s, apps}."""
    rows = [x for x in store.sessions if start <= x["start"] < end]
    for pc in store.state["pcs"].values():
        s = pc["session"]
        if s and start <= s["start"] < end:
            rows.append({"kid": s["kid"], "counted_s": s["counted_s"],
                         "apps": {k: {"counted_s": v["counted"], "name": v.get("name")} for k, v in s["apps"].items()}})
    return rows


def weekly_text(store, t):
    """The weekly summary: Monday 00:00 of this week to now, against the whole week before."""
    today = day_of(t)
    monday = today - dt.timedelta(days=today.weekday())
    def at(d):
        return dt.datetime.combine(d, dt.time()).astimezone().timestamp()

    this, prev = week_rows(store, at(monday), t), week_rows(store, at(monday - dt.timedelta(days=7)), at(monday))
    kids = list(dict.fromkeys([x["kid"] or "" for x in this + prev]))
    if not kids:
        return f"📊 **PC time, week of {monday:%b %-d}**: no sessions this week or last."
    lines = [f"📊 **PC time, week of {monday:%b %-d}**"]
    for kid in sorted(kids, key=lambda k: (k == "", k.lower())):
        mine = [x for x in this if (x["kid"] or "") == kid]
        total = sum(x["counted_s"] for x in mine)
        before = sum(x["counted_s"] for x in prev if (x["kid"] or "") == kid)
        apps = {}
        for x in mine:
            for exe, a in (x.get("apps") or {}).items():
                if exe.lower() not in NOT_APPS:
                    e = apps.setdefault(exe, [0, a.get("name") or exe])
                    e[0] += a["counted_s"]
        top = ", ".join(f"{n} {mins(c)}" for c, n in sorted(apps.values(), reverse=True)[:3] if c >= 60)
        diff = total - before
        cmp = "same as last week" if abs(diff) < 60 else f"{mins(abs(diff))} {'more' if diff > 0 else 'less'} than last week"
        lines.append(f"• **{kid or 'No name'}**: {mins(total)} in {len(mine)} session{'s' * (len(mine) != 1)} ({cmp})"
                     + (f". Most: {top}" if top else ""))
    return "\n".join(lines)


def weekly_due(store, t):
    """Sunday from WEEKLY_HOUR, once per ISO week, when it's on."""
    now = dt.datetime.fromtimestamp(t).astimezone()
    year, wk = now.isocalendar()[:2]
    week = f"{year}-W{wk:02d}"
    if store.state["settings"]["weekly_summary"] and now.weekday() == 6 and now.hour >= WEEKLY_HOUR \
            and store.state.get("weekly_sent") != week:
        return week
    return None


def watchdog(store, notifier, page_url, stop, every=5):
    while not stop.wait(every):
        t = time.time()
        week = weekly_due(store, t)
        if week:
            with LOCK:
                store.state["weekly_sent"] = week    # once, sent or not: a missing webhook mustn't retry every 5 s
                store.save()
                text = weekly_text(store, t)
            notifier.send(text + f"\n{page_url}")
        for pid, pc in list(store.state["pcs"].items()):
            with LOCK:
                if pid in store.state["pcs"]:
                    tick(store, pid, t)
            rep = store.live.get(pid)
            if not rep or rep.get("bye") or pc.get("alerted"):
                continue
            if t - rep["t"] > SILENT_ALERT:
                pc["alerted"] = True
                with LOCK:
                    store.event(pid, "silent", t)
                notifier.send(f"🖥️ **{pc['name']} stopped reporting** without signing out, shutting down or sleeping: "
                              f"the PC app may have been closed. {page_url}")


class Handler(BaseHTTPRequestHandler):
    store: Store = None
    notifier = NoNotifier()
    page_url = ""
    agent_dir = ""
    trust_proxy = False
    server_version = "pc-companion"

    def log_message(self, fmt, *args):
        print(f"{self.command} {self.path.split('?')[0]}", flush=True)

    def send(self, code, obj=None, ctype="application/json", extra=None):
        body = b"" if obj is None else (obj if isinstance(obj, bytes) else json.dumps(obj).encode())
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        extra = dict(extra or {})
        self.send_header("Cache-Control", extra.pop("Cache-Control", "no-store"))
        self.send_header("X-Content-Type-Options", "nosniff")
        for k, v in extra.items():
            self.send_header(k, v)
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def body(self):
        n = int(self.headers.get("Content-Length") or 0)
        if n > 64 * 1024:
            raise ValueError("too large")
        raw = self.rfile.read(n) if n else b"{}"
        obj = json.loads(raw or b"{}")
        if not isinstance(obj, dict):
            raise ValueError("a JSON object is required")
        return obj

    NO_PROXY: ClassVar[dict] = {"error": "this server has no login of its own: put a proxy that signs parents in and sets Remote-User "
                         "in front of it, then start it with TRUST_PROXY_AUTH=1"}

    def parent_ok(self, changing):
        if not self.trust_proxy or not self.headers.get("Remote-User"):
            return False
        if changing:
            origin = self.headers.get("Origin")
            return bool(origin) and origin.rstrip("/") == self.page_url.rstrip("/")
        return True

    def pc_id(self):
        auth = self.headers.get("Authorization", "")
        return self.store.pc_by_token(auth[7:]) if auth.startswith("Bearer ") else None

    def route(self):
        u = urllib.parse.urlsplit(self.path)
        return u.path, urllib.parse.parse_qs(u.query)

    def do_GET(self):
        path, q = self.route()
        if path == "/healthz":
            return self.send(200, {"ok": True})
        if path == "/pc/wait":
            pid = self.pc_id()
            if not pid:
                return self.send(401, {"error": "token"})
            end = time.time() + WAIT
            out = None
            with WAKE:
                pc = self.store.state["pcs"].get(pid)
                while pc and not pc["commands"] and time.time() < end:
                    WAKE.wait(end - time.time())
                    pc = self.store.state["pcs"].get(pid)
                if pc:
                    t = time.time()
                    cmds = self.store.drain(pid, t)
                    if cmds:
                        self.store.save()
                    out = reply(self.store, pid, t, cmds)
            return self.send(200, out) if out else self.send(401, {"error": "token"})
        if path == "/pc/agent":
            pid = self.pc_id()
            if not pid:
                return self.send(401, {"error": "token"})
            with open(os.path.join(self.agent_dir, "PcAgent.exe"), "rb") as f:
                return self.send(200, f.read(), "application/octet-stream")
        if path.startswith("/pc/"):
            return self.send(404, {"error": "not found"})
        if not self.trust_proxy:
            return self.send(503, self.NO_PROXY)
        if not self.parent_ok(False):
            return self.send(401, {"error": "sign in through the page"})
        here = os.path.dirname(os.path.abspath(__file__))
        if path in STATIC:
            with open(os.path.join(here, path[1:]), "rb") as f:
                return self.send(200, f.read(), STATIC[path], {"Cache-Control": "max-age=86400"})
        if path == "/":
            with open(os.path.join(here, "index.html"), "rb") as f:
                return self.send(200, f.read(), "text/html; charset=utf-8",
                                 {"Content-Security-Policy": "default-src 'self'; style-src 'self' 'unsafe-inline'; "
                                  "script-src 'self' 'unsafe-inline'; img-src 'self' blob:; frame-ancestors 'none'"})
        if path == "/api/state":
            t = time.time()
            st = self.store.state
            latest = latest_agent(self.agent_dir)
            with LOCK:
                out = {"version": PAGE_VERSION, "settings": st["settings"], "pin_set": bool(st["pin"]),
                       "default_minutes": default_minutes(st["settings"], day_of(t)),
                       "pcs": [pc_view(self.store, pid, t, latest) for pid in st["pcs"]],
                       "latest_agent": latest["version"] if latest else None,
                       "week": kids_week(self.store, t),
                       "agent": sorted(f for f in os.listdir(self.agent_dir) if f.endswith((".exe", ".ps1")))
                       if os.path.isdir(self.agent_dir) else []}
            return self.send(200, out)
        if path == "/api/screenshot":
            pid = (q.get("id") or [""])[0]
            with LOCK:
                pc = self.store.state["pcs"].get(pid)
                shot = self.store.shots.get(pid)
                fresh = pc and pc["session"] and shot and time.time() - shot["at"] <= SHOT_KEEP
                if not fresh:
                    self.store.shots.pop(pid, None)
            if not fresh:
                return self.send(404, {"error": "no screenshot"})
            return self.send(200, shot["jpeg"], "image/jpeg")
        if path == "/api/activity":
            try:
                days = min(max(int((q.get("days") or ["7"])[0]), 1), KEEP_DAYS)
            except ValueError:
                days = 7
            since = time.time() - days * 86400
            names = {pid: pc["name"] for pid, pc in self.store.state["pcs"].items()}
            ev = [dict(e, pc_name=names.get(e["pc"])) for e in self.store.events if e["t"] >= since and e["pc"] in names]
            ss = [dict(x, pc_name=names.get(x["pc"])) for x in self.store.sessions if x["end"] >= since and x["pc"] in names]
            return self.send(200, {"events": ev[-500:], "sessions": ss[-200:]})
        m = re.fullmatch(r"/api/agent/([\w.-]+)", path)
        if m:
            f = os.path.join(self.agent_dir, m.group(1))
            if os.path.isfile(f) and os.path.dirname(os.path.realpath(f)) == os.path.realpath(self.agent_dir):
                with open(f, "rb") as fh:
                    return self.send(200, fh.read(), "application/octet-stream",
                                     {"Content-Disposition": f'attachment; filename="{m.group(1)}"'})
        return self.send(404, {"error": "not found"})

    do_HEAD = do_GET

    def changing(self):
        path, q = self.route()
        st = self.store.state
        try:
            if path.startswith("/pc/"):
                pid = self.pc_id()
                if not pid:
                    return self.send(401, {"error": "token"})
                if path == "/pc/screenshot" and self.command == "PUT":
                    n = int(self.headers.get("Content-Length") or 0)
                    if not 0 < n <= SHOT_MAX:
                        return self.send(413, {"error": "too large"})
                    jpeg = self.rfile.read(n)
                    if jpeg[:3] != b"\xff\xd8\xff":
                        raise ValueError("a JPEG is required")
                    t = time.time()
                    with LOCK:
                        if not st["pcs"][pid]["session"] or t - self.store.shot_asked.get(pid, 0) > SHOT_WAIT:
                            return self.send(409, {"error": "no screenshot was asked for"})
                        self.store.shot_asked.pop(pid, None)
                        self.store.shots[pid] = {"at": t, "jpeg": jpeg}
                    return self.send(200, {"ok": True})
                if path == "/pc/report" and self.command == "PUT":
                    return self.send(200, apply_report(self.store, pid, self.body(), notifier=self.notifier))
                if path == "/pc/start" and self.command == "POST":
                    b = self.body()
                    t = time.time()
                    with WAKE:
                        pc = st["pcs"][pid]
                        if pc["session"]:
                            return self.send(409, {"error": "a session is running", **reply(self.store, pid, t, [])})
                        kids = st["settings"]["kids"]
                        if kids and b.get("kid") not in kids:
                            raise ValueError("pick one of the kids")
                        change_session(self.store, pid, {"start": True, "kid": b.get("kid")}, "on the PC", t)
                        s = pc["session"]
                        self.notifier.later(f"▶️ **{s['kid'] or 'Someone'}** started a {mins(s['allowed_s'])} session on "
                                            f"{pc['name']}. {self.page_url}")
                        return self.send(200, reply(self.store, pid, t, self.store.drain(pid, t)))
                if path == "/pc/request" and self.command == "POST":
                    kind = self.body().get("kind")
                    if kind not in ("start", "more", "pause", "resume", "done"):
                        raise ValueError("kind is start, more, pause, resume or done")
                    with WAKE:
                        pc = st["pcs"][pid]
                        s = pc["session"]
                        t = time.time()
                        if (kind == "start") == bool(s):
                            return self.send(409, {"error": "not now", **reply(self.store, pid, t, [])})
                        if kind == "resume":
                            if s["paused"]:
                                s["paused"] = False
                                self.store.event(pid, "resume", by="the PC", kid=s["kid"])
                        elif kind == "done":
                            end_session(self.store, pid, "kid", t, close=False)   # the PC closes and locks itself
                        elif not (pc["request"] and pc["request"]["kind"] == kind):
                            pc["request"] = {"kind": kind, "at": round(t)}
                            self.store.event(pid, "asked", what=kind, kid=s["kid"] if s else None)
                            who = (s and s["kid"]) or "Someone"
                            self.notifier.later(f"🙋 **{who}** asks " + {"start": "to start a session", "more": "for more time",
                                                                         "pause": "to pause"}[kind]
                                                + f" on {pc['name']}: answer on the page. {self.page_url}")
                        self.store.save()
                        return self.send(200, reply(self.store, pid, t, []))
                if path == "/pc/parent" and self.command == "POST":
                    return self.parent_on_pc(pid, self.body())
                return self.send(404, {"error": "not found"})
            if not self.trust_proxy:
                return self.send(503, self.NO_PROXY)
            if not self.parent_ok(True):
                return self.send(401 if not self.headers.get("Remote-User") else 403, {"error": "not allowed"})
            by = self.headers.get("Remote-User")
            if path == "/api/settings" and self.command == "PUT":
                new = new_settings(st["settings"], self.body())
                with WAKE:
                    st["settings"] = new
                    self.store.save()
                return self.send(200, new)
            if path == "/api/pin" and self.command == "PUT":
                pin = self.body().get("pin")
                if pin is not None and not (isinstance(pin, str) and PIN.match(pin)):
                    raise ValueError("the PIN is 4 to 32 characters")
                with WAKE:
                    st["pin"] = make_pin(pin) if pin else None
                    self.store.pin_fails.clear()
                    self.store.save()
                return self.send(200, {"pin_set": bool(pin)})
            if path == "/api/pcs" and self.command == "POST":
                name = str(self.body().get("name", "")).strip()
                if not NAME.match(name):
                    raise ValueError("a name of 1 to 40 characters is required")
                token = secrets.token_urlsafe(32)
                pid = secrets.token_hex(4)
                with LOCK:
                    st["pcs"][pid] = fill({"name": name, "token_sha256": hashlib.sha256(token.encode()).hexdigest(),
                                           "added": time.time()})
                    self.store.save()
                return self.send(200, {"id": pid, "token": token})
            pid = (q.get("id") or [""])[0]
            if pid not in st["pcs"]:
                return self.send(404, {"error": "no such PC"})
            pc = st["pcs"][pid]
            if path == "/api/pcs" and self.command == "PUT":
                name = str(self.body().get("name", "")).strip()
                if not NAME.match(name):
                    raise ValueError("a name of 1 to 40 characters is required")
                with LOCK:
                    pc["name"] = name
                    self.store.save()
                return self.send(200, {"ok": True})
            if path == "/api/pcs" and self.command == "DELETE":
                with WAKE:
                    del st["pcs"][pid]
                    self.store.live.pop(pid, None)
                    self.store.save()
                    WAKE.notify_all()
                return self.send(200, {"ok": True})
            if path == "/api/session" and self.command == "PUT":
                b = self.body()
                t = time.time()
                with WAKE:
                    if not change_session(self.store, pid, b, by, t):
                        return self.send(409, {"error": "no session"})
                    out = pc_view(self.store, pid, t)
                return self.send(200, out)
            if path == "/api/answer" and self.command == "PUT":
                b = self.body()
                t = time.time()
                with WAKE:
                    r = pc["request"]
                    if not r:
                        return self.send(409, {"error": "no open request"})
                    allow = b.get("allow") is True
                    s = pc["session"]
                    if allow and r["kind"] == "start":
                        kid, m = kid_and_minutes(st["settings"], b)
                        start_session(self.store, pid, kid, m, by, t)
                        msg = f"Session started: {mins(m * 60)}" + (f" for {kid}" if kid else "") + ". Have fun!"
                    elif allow and r["kind"] == "more" and s:
                        m = b.get("minutes", 15)
                        if not intin(m, 1, 600):
                            raise ValueError("minutes is 1 to 600")
                        s["allowed_s"] += m * 60
                        if s["grace_at"] and s["counted_s"] < s["allowed_s"]:
                            s["grace_at"] = None
                            s["played_on"] = False
                        msg = f"More time: {mins(m * 60)}."
                    elif allow and r["kind"] == "pause" and s:
                        s["paused"] = True
                        msg = "The timer is paused."
                    else:
                        allow = False
                        msg = "A parent said not now."
                    pc["request"] = None
                    self.store.event(pid, "answer", by=by, what=r["kind"], allow=allow,
                                     minutes=b.get("minutes") if allow and r["kind"] in ("more", "start") else None)
                    self.store.queue(pid, "message", msg, brief=True)
                    self.store.save()
                    out = pc_view(self.store, pid, t)
                return self.send(200, out)
            if path == "/api/command" and self.command == "PUT":
                b = self.body()
                with WAKE:
                    code, out = run_command(self.store, pid, b.get("action"), b.get("value"), by, self.agent_dir)
                return self.send(code, out)
            return self.send(404, {"error": "not found"})
        except (ValueError, json.JSONDecodeError) as e:
            return self.send(400, {"error": str(e)})

    def parent_on_pc(self, pid, b):
        """The Parent button on the PC: the PIN, then one action. Wrong PINs in a row lock it for a while."""
        action = b.get("action")
        if action not in PARENT_ACTIONS:
            raise ValueError("unknown action")
        t = time.time()
        with WAKE:
            pc = self.store.state["pcs"][pid]
            if not self.store.state["pin"]:
                return self.send(409, {"error": "no parent PIN is set: set one on the page's Rules tab"})
            f = self.store.pin_fails.setdefault(pid, {"n": 0, "until": 0})
            if t < f["until"]:
                return self.send(429, {"error": "too many wrong PINs", "wait_s": round(f["until"] - t)})
            if not pin_matches(self.store.state["pin"], b.get("pin")):
                f["n"] += 1
                if f["n"] >= PIN_TRIES:
                    f["n"], f["until"] = 0, t + PIN_LOCKOUT
                    self.store.event(pid, "pin_locked", t)
                    self.notifier.later(f"🔒 **{pc['name']}**: {PIN_TRIES} wrong parent PINs in a row. "
                                        f"The Parent button is locked for {PIN_LOCKOUT // 60} min. {self.page_url}")
                    return self.send(429, {"error": "too many wrong PINs", "wait_s": PIN_LOCKOUT})
                return self.send(403, {"error": "wrong PIN", "tries_left": PIN_TRIES - f["n"]})
            f["n"] = 0
            by = "PIN on " + pc["name"]
            if action == "settings":
                with_new = new_settings(self.store.state["settings"], b.get("settings") or {})
                self.store.state["settings"] = with_new
                self.store.event(pid, "settings", t, by=by)
                self.store.save()
            elif action == "command":
                if b.get("command") not in PARENT_COMMANDS:
                    raise ValueError("unknown command")
                code, out = run_command(self.store, pid, b["command"], b.get("value"), by, self.agent_dir)
                if code != 200:
                    return self.send(code, out)
            elif action == "quit":
                end_session(self.store, pid, "parent", t, close=False)
                self.store.event(pid, "quit", t, by=by)
                self.store.save()
            elif action != "check":
                change = {"start": {"start": True, "kid": b.get("kid"), "minutes": b.get("minutes")},
                          "add": {"add": b.get("add")}, "pause": {"paused": True}, "resume": {"paused": False},
                          "end": {"end": True}}[action]
                if action == "start" and change["minutes"] is None:
                    del change["minutes"]
                if not change_session(self.store, pid, change, by, t):
                    return self.send(409, {"error": "no session", **reply(self.store, pid, t, [])})
            out = reply(self.store, pid, t, self.store.drain(pid, t))
            out["parent"] = parent_view(self.store, pid, t, latest_agent(self.agent_dir))
            return self.send(200, out)

    do_PUT = do_POST = do_DELETE = changing


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=8766)
    ap.add_argument("--data", default="data")
    a = ap.parse_args()
    store = Store(a.data)
    Handler.store = store
    Handler.notifier = Notifier(os.environ.get("DISCORD_WEBHOOK_FILE"))
    Handler.page_url = os.environ.get("PAGE_URL", f"http://127.0.0.1:{a.port}")
    Handler.agent_dir = os.path.join(a.data, "agent")
    Handler.trust_proxy = os.environ.get("TRUST_PROXY_AUTH") == "1"
    print("TRUST_PROXY_AUTH=1: the proxy in front must sign in every page request" if Handler.trust_proxy else
          "TRUST_PROXY_AUTH isn't 1: the parent page is off (503); only the PCs' /pc/ routes answer", flush=True)
    stop = threading.Event()
    threading.Thread(target=watchdog, args=(store, Handler.notifier, Handler.page_url, stop), daemon=True).start()
    srv = ThreadingHTTPServer((os.environ.get("BIND", "0.0.0.0"), a.port), Handler)
    srv.daemon_threads = True
    print(f"listening on {srv.server_address[0]}:{a.port}, data in {a.data}", flush=True)
    srv.serve_forever()


if __name__ == "__main__":
    main()
