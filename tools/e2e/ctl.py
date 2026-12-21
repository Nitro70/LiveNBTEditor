"""Real-server controller for the app's end to end test (app/LiveNBT.Tests/RealServerE2ETests.cs).

Runs a headless Minecraft 26.4.1 dedicated server with the LiveNBT agent built from this repo, joins
a bot player "Botty" (bot.py, offline mode), and serves a small HTTP API on 127.0.0.1 so the test can
run console commands and move the player and the server:

  POST /cmd          {"cmd": "...", "pattern": "regex", "timeout": 10} -> {"match": str|null, "groups": [...]}
  POST /bot/leave    POST /bot/join     GET /bot/summary?since=<epoch seconds>
  POST /server/restart   (stop and start on the same world: a new server instance, so a new session)
  POST /quit

Usage (Java 25 on PATH or LIVENBT_JAVA; the agent jar built with gradlew shadowJar in mod/):
  python tools/e2e/ctl.py [work-dir]
then, in app/:
  LIVENBT_E2E=127.0.0.1:25811:e2e-token LIVENBT_E2E_CTL=http://127.0.0.1:25899 \
    dotnet test LiveNBT.Tests --filter FullyQualifiedName~RealServerE2ETests
The server jar is downloaded from Mojang into the work dir on first use and checked by SHA-1.
"""
import hashlib, http.server, json, os, pathlib, re, shutil, subprocess, sys, tempfile, threading, time, urllib.parse, urllib.request

HERE = pathlib.Path(__file__).resolve().parent
REPO = HERE.parent.parent
WORK = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else pathlib.Path(tempfile.gettempdir()) / "livenbt-e2e"
SRV = WORK / "server"
LOG = WORK / "server.log"
AGENT = WORK / "agent.jar"   # a copy, so rebuilding the agent is not blocked by the running server
JAVA = os.environ.get("LIVENBT_JAVA", "java")
SERVER_URL = "https://piston-data.mojang.com/v1/objects/20079a472e74225dc17f924ae69eb7710b372f58/server.jar"
SERVER_SHA1 = "20079a472e74225dc17f924ae69eb7710b372f58"
WS_PORT, MC_PORT, TOKEN, CTL_PORT = 25811, 25877, "e2e-token", 25899

sys.path.insert(0, str(HERE))
import bot as botmod  # noqa: E402

state: dict = {"proc": None, "bot": None, "log": None, "starts": 0}
lock = threading.Lock()


def built_agent():
    jars = sorted((REPO / "mod" / "build" / "libs").glob("livenbt-agent-*.jar"), key=lambda p: p.stat().st_mtime)
    if not jars:
        raise SystemExit("Build the agent first: cd mod && ./gradlew --no-daemon shadowJar")
    return jars[-1]


def setup():
    SRV.mkdir(parents=True, exist_ok=True)
    jar = SRV / "server.jar"
    if not jar.exists() or hashlib.sha1(jar.read_bytes()).hexdigest() != SERVER_SHA1:
        urllib.request.urlretrieve(SERVER_URL, jar)
    shutil.rmtree(SRV / "world", ignore_errors=True)   # a fresh flat world every run
    (SRV / "eula.txt").write_text("eula=true\n")
    (SRV / "server.properties").write_text(
        f"server-port={MC_PORT}\nonline-mode=false\nlevel-type=minecraft\\:flat\nspawn-protection=0\n"
        "network-compression-threshold=-1\nwhite-list=false\nenforce-whitelist=false\n")
    (SRV / "config").mkdir(exist_ok=True)
    (SRV / "config" / "livenbt.json").write_text(json.dumps({"bind": "127.0.0.1", "port": WS_PORT, "token": TOKEN}))
    shutil.copyfile(built_agent(), AGENT)


def log_text():
    return LOG.read_text(errors="replace") if LOG.exists() else ""


def start_server():
    mode = "a" if state["starts"] else "w"
    start = len(log_text()) if mode == "a" else 0
    state["log"] = open(LOG, mode)
    state["starts"] += 1
    p = subprocess.Popen([JAVA, "-Xmx2G", f"-javaagent:{AGENT}", "-jar", "server.jar", "nogui"],
                         cwd=SRV, stdin=subprocess.PIPE, stdout=state["log"], stderr=subprocess.STDOUT)
    state["proc"] = p
    deadline = time.time() + 300
    while time.time() < deadline:
        if p.poll() is not None:
            raise RuntimeError(f"server exited {p.returncode}")
        if "Done (" in log_text()[start:]:
            return
        time.sleep(1)
    raise TimeoutError("server did not finish starting")


def stop_server():
    p = state["proc"]
    if p and p.poll() is None:
        p.stdin.write(b"stop\n"); p.stdin.flush()
        try: p.wait(90)
        except subprocess.TimeoutExpired: p.kill()
    if state["log"]:
        state["log"].close()


def bot_join():
    state["bot"] = botmod.Bot("127.0.0.1", MC_PORT, "Botty").join()


def bot_leave():
    if state["bot"]:
        state["bot"].leave()
        state["bot"] = None


def console(cmd, pattern, timeout=10):
    with lock:
        start = len(log_text())
        p = state["proc"]
        p.stdin.write((cmd + "\n").encode()); p.stdin.flush()
        rx = re.compile(pattern)
        deadline = time.time() + timeout
        while time.time() < deadline:
            m = rx.search(log_text()[start:])
            if m:
                return {"match": m.group(0), "groups": list(m.groups())}
            time.sleep(0.1)
        return {"match": None, "groups": [], "log": log_text()[start:][-2000:]}


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, format, *args):  # noqa: A002 (the base class names it so)
        pass

    def reply(self, obj, code=200):
        b = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(b)))
        self.end_headers()
        self.wfile.write(b)

    def body(self):
        n = int(self.headers.get("Content-Length") or 0)   # send a sized body, not a chunked one
        return json.loads(self.rfile.read(n) or b"{}")

    def do_GET(self):
        u = urllib.parse.urlparse(self.path)
        if u.path == "/bot/summary":
            since = float(urllib.parse.parse_qs(u.query).get("since", ["0"])[0])
            b = state["bot"]
            return self.reply(b.summary(since) if b else {"error": "bot not connected"})
        if u.path == "/health":
            return self.reply({"ok": True, "bot": state["bot"] is not None})
        self.reply({"error": "unknown"}, 404)

    def do_POST(self):
        try:
            if self.path == "/cmd":
                b = self.body()
                return self.reply(console(b["cmd"], b.get("pattern", "."), b.get("timeout", 10)))
            if self.path == "/bot/leave":
                bot_leave(); return self.reply({"ok": True})
            if self.path == "/bot/join":
                bot_join(); return self.reply({"ok": True})
            if self.path == "/server/restart":
                bot_leave(); stop_server(); start_server(); bot_join()
                return self.reply({"ok": True})
            if self.path == "/quit":
                self.reply({"ok": True})
                threading.Thread(target=shutdown, daemon=True).start()
                return
        except Exception as e:  # noqa: BLE001 (reported to the caller)
            return self.reply({"error": repr(e)}, 500)
        self.reply({"error": "unknown"}, 404)


def shutdown():
    bot_leave(); stop_server()
    srv.shutdown()


if __name__ == "__main__":
    setup()
    start_server()
    bot_join()
    print(f"READY: ws://127.0.0.1:{WS_PORT} token {TOKEN}, controller http://127.0.0.1:{CTL_PORT}", flush=True)
    srv = http.server.ThreadingHTTPServer(("127.0.0.1", CTL_PORT), Handler)
    srv.serve_forever()
    print("BYE", flush=True)
