"""Tests for the PC companion server: python3 -m unittest test_server (from this folder)."""
import datetime as dt
import json
import os
import tempfile
import threading
import time
import unittest
import urllib.error
import urllib.request
from http.server import ThreadingHTTPServer

import server as S

PAGE = "http://127.0.0.1:1"


class Base(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.store = S.Store(self.tmp.name)
        S.Handler.store = self.store
        S.Handler.page_url = PAGE
        S.Handler.agent_dir = os.path.join(self.tmp.name, "agent")
        S.Handler.trust_proxy = True
        self.srv = ThreadingHTTPServer(("127.0.0.1", 0), S.Handler)
        self.base = f"http://127.0.0.1:{self.srv.server_address[1]}"
        threading.Thread(target=self.srv.serve_forever, daemon=True).start()

    def tearDown(self):
        self.srv.shutdown()
        self.srv.server_close()
        self.tmp.cleanup()

    def call(self, method, path, body=None, parent=True, origin=PAGE, token=None):
        h = {"Content-Type": "application/json"}
        if parent:
            h["Remote-User"] = "parent"
        if origin:
            h["Origin"] = origin
        if token:
            h["Authorization"] = "Bearer " + token
        req = urllib.request.Request(self.base + path, method=method, headers=h,
                                     data=json.dumps(body).encode() if body is not None else None)
        try:
            with urllib.request.urlopen(req) as r:
                return r.status, json.loads(r.read() or b"null")
        except urllib.error.HTTPError as e:
            return e.code, json.loads(e.read() or b"null")

    def add_pc(self, name="Kids' PC"):
        code, r = self.call("POST", "/api/pcs", {"name": name})
        self.assertEqual(code, 200)
        return r["id"], r["token"]


class TestVersion(unittest.TestCase):
    def test_the_page_and_the_pc_app_have_the_same_version(self):
        proj = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "agent", "PcAgent.csproj")
        if not os.path.isfile(proj):
            self.skipTest("the server on its own")
        with open(proj) as f:
            self.assertIn(f"<Version>{S.PAGE_VERSION}</Version>", f.read())


class TestAuth(Base):
    def test_the_page_needs_the_proxy_login(self):
        self.assertEqual(self.call("GET", "/api/state", parent=False)[0], 401)
        self.assertEqual(self.call("GET", "/api/state")[0], 200)

    def test_the_page_is_off_without_trust_proxy_auth(self):
        S.Handler.trust_proxy = False
        self.assertEqual(self.call("GET", "/api/state")[0], 503)
        self.assertEqual(self.call("POST", "/api/pcs", {"name": "x"})[0], 503)
        self.assertEqual(self.call("GET", "/healthz", parent=False)[0], 200)

    def test_a_change_needs_the_page_origin(self):
        self.assertEqual(self.call("POST", "/api/pcs", {"name": "x"}, origin="https://evil.example")[0], 403)
        self.assertEqual(self.call("POST", "/api/pcs", {"name": "x"}, origin=None)[0], 403)

    def test_reports_need_a_known_token(self):
        self.assertEqual(self.call("PUT", "/pc/report", {}, parent=False, origin=None)[0], 401)
        self.assertEqual(self.call("PUT", "/pc/report", {}, parent=False, origin=None, token="nope")[0], 401)
        _pid, tok = self.add_pc()
        self.assertEqual(self.call("PUT", "/pc/report", {"exe": "game.exe", "idle_s": 1}, parent=False, origin=None, token=tok)[0], 200)

    def test_the_token_is_kept_only_as_a_hash(self):
        _pid, tok = self.add_pc()
        with open(os.path.join(self.tmp.name, "state.json")) as f:
            self.assertNotIn(tok, f.read())

    def test_removing_a_pc_revokes_its_token(self):
        pid, tok = self.add_pc()
        self.assertEqual(self.call("DELETE", f"/api/pcs?id={pid}")[0], 200)
        self.assertEqual(self.call("PUT", "/pc/report", {}, parent=False, origin=None, token=tok)[0], 401)

    def test_agent_files_stay_in_their_folder(self):
        os.makedirs(S.Handler.agent_dir)
        with open(os.path.join(S.Handler.agent_dir, "install.ps1"), "w") as f:
            f.write("x")
        req = urllib.request.Request(self.base + "/api/agent/install.ps1", headers={"Remote-User": "p"})
        with urllib.request.urlopen(req) as r:
            self.assertEqual(r.read(), b"x")
        self.assertEqual(self.call("GET", "/api/agent/..%2Fstate.json")[0], 404)


class Sessions(Base):
    def setUp(self):
        super().setUp()
        self.pid, self.tok = self.add_pc()
        self.t = time.time()

    def rep(self, dt_s, **body):
        body.setdefault("exe", "game.exe")
        body.setdefault("idle_s", 1)
        body.setdefault("version", "0.3.0")
        return S.apply_report(self.store, self.pid, body, t=self.t + dt_s, notifier=self.n)

    n = S.NoNotifier()

    def start(self, minutes=30, kid=None, at=0):
        with S.LOCK:
            S.start_session(self.store, self.pid, kid, minutes, "parent", t=self.t + at)

    def session(self):
        return self.store.state["pcs"][self.pid]["session"]


class TestCounting(Sessions):
    def test_nothing_counts_or_shows_outside_a_session(self):
        self.rep(0)
        r = self.rep(15)
        self.assertIsNone(r["session"])
        v = S.pc_view(self.store, self.pid, self.t + 15)
        self.assertEqual((v["use"], v["now"], v["today"]), ("active", None, []))
        self.assertNotIn("front", [e["k"] for e in self.store.events])

    def test_a_game_counts_while_played_and_pauses_when_idle(self):
        self.start()
        self.rep(0)
        self.rep(15, idle_s=200)
        r = self.rep(30, idle_s=215)
        self.assertEqual(r["session"]["counted_s"], 15)

    def test_time_before_the_start_isnt_counted(self):
        self.rep(0)
        self.start(at=10)
        self.assertEqual(self.rep(15)["session"]["counted_s"], 5)

    def test_a_controller_counts_and_a_browser_counts_with_no_input(self):
        self.start()
        self.rep(0, idle_s=900, pad_idle_s=3)
        self.rep(15, exe="msedge.exe", idle_s=900)
        self.assertEqual(self.rep(30, idle_s=900)["session"]["counted_s"], 30)

    def test_the_pc_is_told_when_it_isnt_counting(self):
        self.start()
        self.assertTrue(self.rep(0, idle_s=1)["counting"])
        self.assertFalse(self.rep(15, idle_s=500)["counting"])
        with S.LOCK:
            self.session()["paused"] = True
        self.assertFalse(self.rep(30, idle_s=1)["counting"])

    def test_locked_paused_and_free_apps_dont_count(self):
        self.store.state["settings"]["free_apps"] = ["homework.exe"]
        self.start()
        self.rep(0, locked=True)
        self.rep(15, exe="homework.exe")
        self.session()["paused"] = True
        self.rep(30)
        self.assertEqual(self.rep(45)["session"]["counted_s"], 0)

    def test_gaps_are_capped_or_dropped(self):
        self.start()
        self.rep(0)
        self.rep(100)
        self.assertEqual(self.session()["counted_s"], S.REPORT_GAP_MAX)
        self.rep(100 + 3600)
        self.assertEqual(self.session()["counted_s"], S.REPORT_GAP_MAX)

    def test_older_settings_become_session_lengths(self):
        with open(os.path.join(self.tmp.name, "state.json"), "w") as f:
            json.dump({"settings": {"budget_weekday": 45, "budget_weekend": 0, "enforce": True},
                       "pcs": {"a": {"name": "A", "token_sha256": "x", "paused": True}}}, f)
        with open(os.path.join(self.tmp.name, "usage.json"), "w") as f:
            f.write("{}")
        with open(os.path.join(self.tmp.name, "events.json"), "w") as f:
            json.dump([{"t": 1, "pc": "a", "k": "front", "exe": "x.exe"}], f)
        store = S.Store(self.tmp.name)
        st = store.state
        self.assertEqual(store.events, [])
        self.assertFalse(os.path.exists(os.path.join(self.tmp.name, "usage.json")))
        self.assertEqual(len(S.Store(self.tmp.name).events), 0)
        self.assertEqual((st["settings"]["session_weekday"], st["settings"]["session_weekend"]), (45, 60))
        self.assertNotIn("enforce", st["settings"])
        self.assertEqual((st["pcs"]["a"]["session"], st["pcs"]["a"]["commands"]), (None, []))


class TestTimeUp(Sessions):
    def setUp(self):
        super().setUp()
        self.sent = []
        sent = self.sent

        class N:
            def later(self, text):
                sent.append(text)

            def send(self, text):
                sent.append(text)
        self.n = N()

    def test_grace_then_close_and_lock(self):
        self.start(minutes=1)
        for i in range(5):
            r = self.rep(i * 15, apps=[{"exe": "game.exe", "pid": 5}])
        self.assertEqual((r["session"]["state"], r["session"]["grace_left_s"]), ("grace", 300))
        self.assertEqual(r["session"]["apps"], ["game.exe"])
        self.assertIn("time is up", self.sent[0])
        r = self.rep(60 + 90)                                  # playing on in the grace
        self.assertTrue(r["session"]["played_on"])
        self.assertEqual(len(self.sent), 2)
        r = self.rep(60 + 300)
        self.assertIsNone(r["session"])
        self.assertEqual([(c["action"], c["value"]) for c in r["commands"]], [("end", ["game.exe"])])
        x = self.store.sessions[-1]
        self.assertEqual((x["why"], x["counted_s"]), ("time", 60))

    def test_the_watchdog_ends_a_grace_without_a_report(self):
        self.start(minutes=1)
        for i in range(5):
            self.rep(i * 15)
        with S.LOCK:
            S.tick(self.store, self.pid, self.t + 60 + 301)
        self.assertIsNone(self.session())
        self.assertEqual(self.store.state["pcs"][self.pid]["commands"][0]["action"], "end")

    def test_more_time_lifts_the_grace(self):
        self.start(minutes=1)
        for i in range(5):
            self.rep(i * 15)
        self.assertEqual(self.call("PUT", f"/api/session?id={self.pid}", {"add": 10})[1]["session"]["state"], "running")

    def test_a_session_ends_when_away_or_shut_down(self):
        self.start()
        self.rep(0, locked=True)
        with S.LOCK:
            S.tick(self.store, self.pid, self.t + S.AWAY_END + 1)
        self.assertEqual(self.store.sessions[-1]["why"], "away")
        self.assertEqual(self.store.state["pcs"][self.pid]["commands"], [])    # nothing closes: the PC is away
        self.start(at=2000)
        self.rep(2000)
        self.rep(2010, bye="shutdown")
        self.assertEqual(self.store.sessions[-1]["why"], "shutdown")


class TestPage(Sessions):
    def pcreq(self, kind):
        return self.call("POST", "/pc/request", {"kind": kind}, parent=False, origin=None, token=self.tok)

    def test_start_needs_a_listed_kid_and_minutes(self):
        self.call("PUT", "/api/settings", {"kids": ["Ana", "Ben"]})
        self.assertEqual(self.call("PUT", f"/api/session?id={self.pid}", {"start": True, "kid": "Zed", "minutes": 30})[0], 400)
        self.assertEqual(self.call("PUT", f"/api/session?id={self.pid}", {"start": True, "kid": "Ana", "minutes": 0})[0], 400)
        code, v = self.call("PUT", f"/api/session?id={self.pid}", {"start": True, "kid": "Ana", "minutes": 45})
        self.assertEqual((code, v["session"]["kid"], v["session"]["allowed_s"]), (200, "Ana", 2700))
        self.assertEqual(self.store.state["pcs"][self.pid]["commands"][0]["action"], "message")

    def test_end_now_closes_and_locks(self):
        self.start()
        self.rep(0, exe="game.exe")
        self.rep(15, exe="explorer.exe")
        _code, v = self.call("PUT", f"/api/session?id={self.pid}", {"end": True})
        self.assertIsNone(v["session"])
        cmd = self.store.state["pcs"][self.pid]["commands"][-1]
        self.assertEqual((cmd["action"], cmd["value"]), ("end", ["game.exe"]))
        self.assertEqual(self.call("PUT", f"/api/session?id={self.pid}", {"end": True})[0], 409)

    def test_requests(self):
        self.call("PUT", "/api/settings", {"kids": ["Ana"]})
        self.assertEqual(self.pcreq("more")[0], 409)                     # no session yet
        self.assertEqual(self.pcreq("start")[1]["request"]["kind"], "start")
        self.assertEqual(self.call("GET", "/api/state")[1]["pcs"][0]["request"]["kind"], "start")
        code, v = self.call("PUT", f"/api/answer?id={self.pid}", {"allow": True, "kid": "Ana", "minutes": 20})
        self.assertEqual((code, v["session"]["kid"], v["request"]), (200, "Ana", None))
        self.assertEqual(self.pcreq("start")[0], 409)                    # already in one
        self.pcreq("pause")
        self.assertTrue(self.call("PUT", f"/api/answer?id={self.pid}", {"allow": True})[1]["session"]["state"] == "paused")
        self.assertEqual(self.pcreq("resume")[1]["session"]["state"], "running")
        self.pcreq("more")
        v = self.call("PUT", f"/api/answer?id={self.pid}", {"allow": True, "minutes": 10})[1]
        self.assertEqual(v["session"]["allowed_s"], 1800)
        self.assertEqual(self.pcreq("done")[1]["session"], None)
        self.assertEqual(self.store.sessions[-1]["why"], "kid")
        self.assertEqual(self.store.state["pcs"][self.pid]["commands"][-1]["action"], "message")   # no "end": the PC does it

    def test_a_no_answer(self):
        self.pcreq("start")
        v = self.call("PUT", f"/api/answer?id={self.pid}", {"allow": False})[1]
        self.assertIsNone(v["session"])
        self.assertEqual(self.store.state["pcs"][self.pid]["commands"][-1]["value"], "A parent said not now.")
        self.assertEqual(self.call("PUT", f"/api/answer?id={self.pid}", {"allow": True})[0], 409)

    def test_commands_need_a_new_enough_pc_app(self):
        self.assertEqual(self.call("PUT", f"/api/command?id={self.pid}", {"action": "lock"})[0], 409)
        self.rep(0, version="0.1.0")
        self.assertEqual(self.call("PUT", f"/api/command?id={self.pid}", {"action": "lock"})[0], 409)
        self.rep(15)
        self.assertEqual(self.call("PUT", f"/api/command?id={self.pid}", {"action": "lock"})[0], 200)

    def test_commands_are_checked(self):
        self.rep(0)
        for b in ({"action": "format"}, {"action": "close", "value": "x"}, {"action": "message", "value": ""},
                  {"action": "message", "value": "x" * 201}, {"action": "close", "value": True}, {"action": "end"}):
            self.assertEqual(self.call("PUT", f"/api/command?id={self.pid}", b)[0], 400, b)
        self.assertEqual(self.call("PUT", f"/api/command?id={self.pid}", {"action": "lock"}, origin="https://evil.example")[0], 403)

    def test_old_commands_expire(self):
        self.rep(0)
        self.call("PUT", f"/api/command?id={self.pid}", {"action": "shutdown"})
        self.assertEqual(self.rep(S.CMD_TTL + 60)["commands"], [])

    def test_a_command_wakes_the_long_poll(self):
        self.rep(0)
        out = {}
        th = threading.Thread(target=lambda: out.setdefault("r", self.call("GET", "/pc/wait", parent=False, origin=None, token=self.tok)))
        t = time.time()
        th.start()
        time.sleep(0.3)
        self.assertEqual(self.call("PUT", f"/api/command?id={self.pid}", {"action": "close", "value": 1234})[0], 200)
        th.join(5)
        code, r = out["r"]
        self.assertLess(time.time() - t, 3)
        self.assertEqual((code, r["commands"][0]["action"], r["commands"][0]["value"]), (200, "close", 1234))
        self.assertEqual(self.call("GET", "/pc/wait", parent=False, origin=None, token="nope")[0], 401)

    def test_settings_are_checked(self):
        for b in ({"session_weekday": 0}, {"grace_minutes": 30}, {"kids": [""]}, {"kids": ["x"] * 9}, {"browsers": ["a/b"]}):
            self.assertEqual(self.call("PUT", "/api/settings", b)[0], 400, b)
        code, r = self.call("PUT", "/api/settings", {"kids": [" Ana ", "Ana", "Ben"], "session_weekday": 45, "free_apps": ["X.exe"]})
        self.assertEqual((code, r["kids"], r["session_weekday"], r["free_apps"]), (200, ["Ana", "Ben"], 45, ["x.exe"]))

    def test_week_and_today_by_kid(self):
        self.call("PUT", "/api/settings", {"kids": ["Ana", "Ben"]})
        self.start(kid="Ana")
        self.rep(0)
        self.rep(15)
        with S.LOCK:
            S.end_session(self.store, self.pid, "parent", self.t + 20)
        self.start(kid="Ben", at=30)
        self.rep(30)
        self.rep(45)
        st = self.call("GET", "/api/state")[1]
        today = {k["kid"]: (k["counted_s"], k["sessions"]) for k in st["pcs"][0]["today"]}
        self.assertEqual(today, {"Ana": (15, 1), "Ben": (15, 1)})
        self.assertEqual(st["week"]["kids"]["Ana"][-1], 15)
        act = self.call("GET", "/api/activity?days=1")[1]
        self.assertEqual([x["kid"] for x in act["sessions"]], ["Ana"])

    def test_update_needs_a_newer_app_and_an_updater(self):
        os.makedirs(S.Handler.agent_dir)
        with open(os.path.join(S.Handler.agent_dir, "PcAgent.exe"), "wb") as f:
            f.write(b"exe")
        self.rep(0, version="0.3.0")
        self.assertEqual(self.call("PUT", f"/api/command?id={self.pid}", {"action": "update"})[0], 409)   # no version.json
        with open(os.path.join(S.Handler.agent_dir, "version.json"), "w") as f:
            json.dump({"version": "0.4.1", "sha256": "a" * 64}, f)
        self.assertEqual(self.call("GET", "/api/state")[1]["pcs"][0]["update"], "0.4.1")
        self.assertEqual(self.call("PUT", f"/api/command?id={self.pid}", {"action": "update"})[0], 409)   # 0.3 can't
        self.rep(15, version="0.4.0")
        self.assertEqual(self.call("PUT", f"/api/command?id={self.pid}", {"action": "update", "value": "x"})[0], 200)
        cmd = self.store.state["pcs"][self.pid]["commands"][-1]
        self.assertEqual(cmd["value"], {"version": "0.4.1", "sha256": "a" * 64})
        self.rep(30, version="0.4.1")
        self.assertIsNone(self.call("GET", "/api/state")[1]["pcs"][0]["update"])
        self.assertEqual(self.call("PUT", f"/api/command?id={self.pid}", {"action": "update"})[0], 409)   # already newest
        req = urllib.request.Request(self.base + "/pc/agent", headers={"Authorization": "Bearer " + self.tok})
        with urllib.request.urlopen(req) as r:
            self.assertEqual(r.read(), b"exe")
        self.assertEqual(self.call("GET", "/pc/agent", parent=False, origin=None, token="nope")[0], 401)
        self.assertEqual(self.call("GET", "/api/state")[1]["agent"], ["PcAgent.exe"])

    def test_icons_are_served_to_the_parent_only(self):
        req = urllib.request.Request(self.base + "/icon.svg", headers={"Remote-User": "p"})
        with urllib.request.urlopen(req) as r:
            self.assertEqual((r.headers["Content-Type"], r.headers["Cache-Control"]), ("image/svg+xml", "max-age=86400"))
        self.assertEqual(self.call("GET", "/manifest.webmanifest", parent=False)[0], 401)

    def test_the_apps_list_is_cleaned(self):
        rep = S.clean_report({"apps": [{"exe": "a.exe", "pid": 1, "title": "t" * 500},
                                       {"exe": "../bad", "pid": 2}, {"exe": "b.exe", "pid": "3"}, "junk"]}, 0)
        self.assertEqual([a["exe"] for a in rep["apps"]], ["a.exe"])
        self.assertEqual(len(rep["apps"][0]["title"]), 120)


class TestParentPin(Sessions):
    def parent(self, **b):
        return self.call("POST", "/pc/parent", b, parent=False, origin=None, token=self.tok)

    def test_pin_is_set_from_the_page_and_kept_hashed(self):
        self.assertEqual(self.parent(pin="1234", action="check")[0], 409)       # none set yet
        self.assertEqual(self.call("PUT", "/api/pin", {"pin": "12"})[0], 400)
        self.assertEqual(self.call("PUT", "/api/pin", {"pin": "482913"}, origin="https://evil.example")[0], 403)
        self.assertEqual(self.call("PUT", "/api/pin", {"pin": "482913"}), (200, {"pin_set": True}))
        with open(os.path.join(self.tmp.name, "state.json")) as f:
            self.assertNotIn("482913", f.read())
        self.assertTrue(self.call("GET", "/api/state")[1]["pin_set"])
        self.assertEqual(self.parent(pin="482913", action="check")[0], 200)
        self.assertEqual(self.call("PUT", "/api/pin", {"pin": None})[1], {"pin_set": False})
        self.assertEqual(self.parent(pin="482913", action="check")[0], 409)

    def test_the_pc_gets_the_hash_kids_and_default_length(self):
        self.call("PUT", "/api/settings", {"kids": ["Sam"]})
        self.call("PUT", "/api/pin", {"pin": "482913"})
        r = self.rep(0)
        self.assertEqual(r["kids"], ["Sam"])
        self.assertIn(r["default_minutes"], (30, 60))
        self.assertTrue(S.pin_matches(r["pin"], "482913"))
        self.assertFalse(S.pin_matches(r["pin"], "482914"))

    def test_wrong_pins_lock_out_and_alert(self):
        sent = []

        class N:
            def later(self, text):
                sent.append(text)
        S.Handler.notifier = N()
        self.addCleanup(setattr, S.Handler, "notifier", S.NoNotifier())
        self.call("PUT", "/api/pin", {"pin": "482913"})
        for left in range(S.PIN_TRIES - 1, 0, -1):
            self.assertEqual(self.parent(pin="0000", action="check"), (403, {"error": "wrong PIN", "tries_left": left}))
        code, r = self.parent(pin="0000", action="check")
        self.assertEqual((code, r["wait_s"]), (429, S.PIN_LOCKOUT))
        self.assertEqual(self.parent(pin="482913", action="check")[0], 429)   # even the right one, until it lifts
        self.assertEqual(len(sent), 1)
        self.store.pin_fails[self.pid]["until"] = 0
        self.assertEqual(self.parent(pin="482913", action="check")[0], 200)

    def test_parent_actions_on_the_pc(self):
        self.call("PUT", "/api/settings", {"kids": ["Sam"]})
        self.call("PUT", "/api/pin", {"pin": "482913"})
        self.rep(0)
        self.assertEqual(self.parent(pin="482913", action="add", add=10)[0], 409)      # no session
        code, r = self.parent(pin="482913", action="start", kid="Sam", minutes=20)
        self.assertEqual((code, r["session"]["kid"], r["session"]["allowed_s"]), (200, "Sam", 1200))
        self.assertIn("Session started", r["commands"][0]["value"])
        self.assertEqual(self.parent(pin="482913", action="add", add=10)[1]["session"]["allowed_s"], 1800)
        self.assertEqual(self.parent(pin="482913", action="pause")[1]["session"]["state"], "paused")
        self.assertEqual(self.parent(pin="482913", action="resume")[1]["session"]["state"], "running")
        code, r = self.parent(pin="482913", action="end")
        self.assertIsNone(r["session"])
        self.assertEqual([c["action"] for c in r["commands"]], ["end"])
        self.assertEqual(self.store.sessions[-1]["why"], "parent")
        self.parent(pin="482913", action="start", kid="Sam")
        r = self.parent(pin="482913", action="quit")[1]
        self.assertIsNone(r["session"])
        self.assertFalse([c for c in r["commands"] if c["action"] == "end"])          # quitting closes nothing
        self.assertIn("quit", [e["k"] for e in self.store.events])
        self.assertEqual(self.parent(pin="482913", action="explode")[0], 400)


class TestScreenshot(Sessions):
    JPEG = b"\xff\xd8\xff\xe0" + b"x" * 100

    def upload(self, data=None):
        req = urllib.request.Request(self.base + "/pc/screenshot", method="PUT", data=data or self.JPEG,
                                     headers={"Authorization": "Bearer " + self.tok, "Content-Type": "image/jpeg"})
        try:
            with urllib.request.urlopen(req) as r:
                return r.status
        except urllib.error.HTTPError as e:
            return e.code

    def fetch(self):
        req = urllib.request.Request(self.base + f"/api/screenshot?id={self.pid}", headers={"Remote-User": "p"})
        try:
            with urllib.request.urlopen(req) as r:
                return r.status, r.read()
        except urllib.error.HTTPError as e:
            return e.code, None

    def ask(self):
        return self.call("PUT", f"/api/command?id={self.pid}", {"action": "screenshot"})[0]

    def test_only_in_a_session_and_only_when_asked(self):
        S.apply_report(self.store, self.pid, {"exe": "game.exe", "version": "0.6.0"}, t=time.time())
        self.assertEqual(self.ask(), 409)                         # no session
        self.start()
        self.assertEqual(self.upload(), 409)                      # nobody asked
        self.assertEqual(self.ask(), 200)
        self.assertTrue(S.pc_view(self.store, self.pid, time.time())["shot_asked"])
        self.assertEqual(self.upload(b"not a jpeg"), 400)
        self.assertEqual(self.upload(), 200)
        self.assertEqual(self.upload(), 409)                      # one per ask
        self.assertEqual(self.fetch(), (200, self.JPEG))
        v = S.pc_view(self.store, self.pid, time.time())
        self.assertTrue(v["shot_at"] and v["screen_ok"] and not v["shot_asked"])
        self.assertFalse(os.listdir(self.tmp.name).count("shot"))
        with S.LOCK:
            S.end_session(self.store, self.pid, "parent")
        self.assertEqual(self.fetch()[0], 404)                    # gone with the session

    def test_old_apps_and_stale_shots(self):
        self.start()
        S.apply_report(self.store, self.pid, {"exe": "game.exe", "version": "0.5.0"}, t=time.time())
        self.assertEqual(self.ask(), 409)
        self.store.shots[self.pid] = {"at": time.time() - S.SHOT_KEEP - 1, "jpeg": self.JPEG}
        self.assertEqual(self.fetch()[0], 404)
        self.assertNotIn(self.pid, self.store.shots)

    def test_now_playing_since(self):
        self.start()
        self.rep(0)
        self.rep(15)
        self.rep(30, exe="other.exe")
        v = S.pc_view(self.store, self.pid, self.t + 30)
        self.assertEqual(v["now"]["since"], round(self.t + 30))
        self.rep(45, exe="other.exe")
        self.assertEqual(S.pc_view(self.store, self.pid, self.t + 45)["now"]["since"], round(self.t + 30))

    def test_now_playing_starts_with_the_session(self):
        self.rep(0, exe="chrome.exe")
        self.start(at=600)
        self.rep(610, exe="chrome.exe")
        v = S.pc_view(self.store, self.pid, self.t + 610)
        self.assertEqual(v["now"]["since"], round(self.t + 600))


class TestStartOnPc(Sessions):
    def test_a_kid_starts_on_the_pc_with_the_default_length(self):
        sent = []

        class N:
            def later(self, text):
                sent.append(text)
        S.Handler.notifier = N()
        self.addCleanup(setattr, S.Handler, "notifier", S.NoNotifier())
        self.call("PUT", "/api/settings", {"kids": ["Sam", "Ana"]})
        def go(**b):
            return self.call("POST", "/pc/start", b, parent=False, origin=None, token=self.tok)
        self.assertEqual(go(kid="Nobody")[0], 400)
        code, r = go(kid="Ana")
        self.assertEqual((code, r["session"]["kid"]), (200, "Ana"))
        self.assertIn(r["session"]["allowed_s"], (1800, 3600))
        self.assertIn("Session started", r["commands"][0]["value"])
        self.assertTrue(r["commands"][0]["brief"])
        self.assertEqual(go(kid="Sam")[0], 409)
        self.assertEqual(len(sent), 1)
        self.assertEqual(self.store.events[-1]["by"], "on the PC")

    def test_every_listed_kid_shows_in_the_week(self):
        self.call("PUT", "/api/settings", {"kids": ["Sam", "Ana"]})
        self.assertEqual(sorted(S.kids_week(self.store, time.time())["kids"]), ["Ana", "Sam"])


class TestParentWindow(Sessions):
    def parent(self, **b):
        return self.call("POST", "/pc/parent", dict(b, pin="482913"), parent=False, origin=None, token=self.tok)

    def test_rules_commands_and_what_it_shows(self):
        self.call("PUT", "/api/pin", {"pin": "482913"})
        self.call("PUT", "/api/settings", {"kids": ["Sam"]})
        self.rep(0, version="0.8.0", apps=[{"exe": "game.exe", "pid": 42, "title": "Game"}])
        code, r = self.parent(action="check")
        self.assertEqual((code, r["parent"]["settings"]["kids"], r["parent"]["week"]), (200, ["Sam"], {"Sam": 0}))
        code, r = self.parent(action="settings", settings={"kids": ["Sam", "Ana"], "session_weekday": 45})
        self.assertEqual((code, r["parent"]["settings"]["kids"], r["parent"]["settings"]["session_weekday"]), (200, ["Sam", "Ana"], 45))
        self.assertEqual(self.store.state["settings"]["session_weekday"], 45)
        self.assertEqual(self.parent(action="settings", settings={"grace_minutes": 99})[0], 400)
        code, r = self.parent(action="command", command="close", value=42)
        self.assertEqual((code, [c["action"] for c in r["commands"]]), (200, ["close"]))
        self.assertEqual(self.store.events[-1]["exe"], "game.exe")
        self.assertEqual(self.parent(action="command", command="message", value="hi")[0], 400)   # not from the PC
        self.assertEqual(self.parent(action="command", command="update")[0], 409)               # nothing newer


class TestIdleSeconds(Sessions):
    def test_old_minutes_move_to_seconds(self):
        st = os.path.join(self.tmp.name, "state.json")
        with open(st, "w") as f:
            json.dump({"settings": {"idle_minutes": 3}, "pcs": {}}, f)
        s = S.Store(self.tmp.name).state["settings"]
        self.assertEqual((s["idle_seconds"], "idle_minutes" in s), (180, False))

    def test_fifteen_seconds_pauses_a_loading_screen(self):
        self.call("PUT", "/api/settings", {"idle_seconds": 15})
        self.assertEqual(self.call("PUT", "/api/settings", {"idle_seconds": 10})[0], 400)
        self.start()
        self.rep(0, idle_s=2)
        self.rep(15, idle_s=17)                  # loading: no input since 2 s after the last report
        r = self.rep(30, idle_s=32)
        self.assertEqual(r["session"]["counted_s"], 15)

    def test_an_older_app_saving_its_rules_keeps_the_seconds(self):
        self.call("PUT", "/api/settings", {"idle_seconds": 15})
        new = S.new_settings(self.store.state["settings"], {"idle_minutes": 1, "session_weekday": 40})
        self.assertEqual((new["idle_seconds"], new["session_weekday"], "idle_minutes" in new), (15, 40, False))
        self.assertEqual(S.new_settings(self.store.state["settings"], {"idle_minutes": 3})["idle_seconds"], 180)


class TestWeekly(Sessions):
    def test_summary_per_kid_against_last_week(self):
        now = dt.datetime(2026, 12, 13, 19, 30).astimezone()                # a Sunday
        t = now.timestamp()
        mon = dt.datetime(2026, 12, 7, 12).astimezone().timestamp()
        self.store.sessions = [
            {"pc": self.pid, "kid": "Sam", "start": mon, "end": mon + 3600, "why": "time", "allowed_s": 3600,
             "counted_s": 3600, "apps": {"minecraft.exe": {"counted_s": 3000, "front_s": 3000, "name": "Minecraft"},
                                         "explorer.exe": {"counted_s": 600, "front_s": 600, "name": None}}},
            {"pc": self.pid, "kid": "Sam", "start": mon - 7 * 86400, "end": mon, "why": "time", "allowed_s": 1800,
             "counted_s": 1800, "apps": {}},
            {"pc": self.pid, "kid": "Alex", "start": mon - 7 * 86400, "end": mon, "why": "time", "allowed_s": 1800,
             "counted_s": 1200, "apps": {}},
        ]
        text = S.weekly_text(self.store, t)
        self.assertIn("week of Dec 7", text)
        self.assertIn("**Sam**: 1 h in 1 session (30 min more than last week). Most: Minecraft 50 min", text)
        self.assertIn("**Alex**: 0 min in 0 sessions (20 min less than last week)", text)
        self.assertNotIn("explorer", text)

    def test_due_once_on_sunday_evening_when_on(self):
        sun = dt.datetime(2026, 12, 13, 19, 30).astimezone().timestamp()
        self.assertIsNone(S.weekly_due(self.store, sun - 3600))             # 18:30
        self.assertIsNone(S.weekly_due(self.store, sun - 86400))            # Saturday
        self.assertEqual(S.weekly_due(self.store, sun), "2026-W50")
        self.store.state["weekly_sent"] = "2026-W50"
        self.assertIsNone(S.weekly_due(self.store, sun))
        self.store.state["weekly_sent"] = None
        self.call("PUT", "/api/settings", {"weekly_summary": False})
        self.assertIsNone(S.weekly_due(self.store, sun))
        self.assertEqual(self.call("PUT", "/api/settings", {"weekly_summary": "yes"})[0], 400)


class TestAlerts(unittest.TestCase):
    def test_silent_pc_alerts_once_and_a_goodbye_does_not(self):
        with tempfile.TemporaryDirectory() as d:
            store = S.Store(d)
            store.state["settings"]["weekly_summary"] = False   # a run on a Sunday evening would post it too
            store.state["pcs"] = {"a": {"name": "A", "token_sha256": "x"}, "b": {"name": "B", "token_sha256": "y"}}
            old = time.time() - S.SILENT_ALERT - 5
            S.apply_report(store, "a", {"exe": "game.exe", "idle_s": 1}, t=old)
            S.apply_report(store, "b", {"exe": "game.exe", "idle_s": 1, "bye": "shutdown"}, t=old)
            sent = []

            class N:
                def send(self, text):
                    sent.append(text)

            stop = threading.Event()
            calls = iter([False, False, True])
            stop.wait = lambda _s: next(calls)
            S.watchdog(store, N(), "https://pc.example", stop)
            self.assertEqual(len(sent), 1)
            self.assertIn("A stopped reporting", sent[0])


if __name__ == "__main__":
    unittest.main()
