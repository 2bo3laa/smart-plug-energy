#!/usr/bin/env python3
"""Functional + performance evaluation of the Smart Plug Energy API.
Runs the API on localhost (CI runner), emulates the ESP32 node protocol
(announce / readings / command, X-Device-Key) and writes results.md / results.json.
Standard library only."""
import json, os, random, sqlite3, statistics, threading, time, urllib.error, urllib.request, platform, datetime

API = os.environ.get("API", "http://127.0.0.1:4000/api")
DB = os.environ.get("DB", "smart_energy.db")
OFFLINE_AFTER = float(os.environ.get("OFFLINE_AFTER", "6"))
RESULTS, PERF, NOTES = [], [], []

def call(method, path, body=None, token=None, key=None, timeout=15):
    data = None if body is None else json.dumps(body).encode()
    h = {"Content-Type": "application/json"}
    if token: h["Authorization"] = "Bearer " + token
    if key: h["X-Device-Key"] = key
    req = urllib.request.Request(API + path, data=data, headers=h, method=method)
    t = time.perf_counter()
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            st, raw = r.status, r.read()
    except urllib.error.HTTPError as e:
        st, raw = e.code, e.read()
    except Exception as e:
        return 0, {"error": str(e)}, (time.perf_counter() - t) * 1000
    ms = (time.perf_counter() - t) * 1000
    try: js = json.loads(raw) if raw else {}
    except Exception: js = {"raw": raw[:200].decode(errors="replace")}
    return st, js, ms

def check(tid, desc, ok, detail=""):
    RESULTS.append({"id": tid, "desc": desc, "ok": bool(ok), "detail": detail})
    print(("PASS " if ok else "FAIL ") + tid + " " + desc + " " + detail, flush=True)

def safe(name, fn):
    try: fn()
    except Exception as e:
        check(name, "section crashed", False, repr(e))

def reading(e, p=60.0, v=228.2, i=0.27, pf=0.52):
    return {"voltage": v, "current": i, "power": p, "energy": e, "frequency": 50.0, "powerFactor": pf}

def stats(ts):
    s = sorted(ts)
    return {"avg": statistics.mean(s), "median": statistics.median(s),
            "p95": s[max(0, int(round(0.95 * len(s))) - 1)], "max": s[-1], "min": s[0]}

S = {}  # shared state

def wait_ready():
    for _ in range(120):
        st, _, _ = call("GET", "/tariff-tiers", timeout=3)
        if st in (200, 401): return True
        time.sleep(1)
    return False

def functional():
    email = f"eval{int(time.time())}@example.com"; pw = "Passw0rd!"
    S["email"], S["pw"] = email, pw
    st, js, _ = call("POST", "/auth/signup", {"name": "Eval User", "email": email, "password": pw})
    check("T01", "Sign up a new user returns 201 and a token", st == 201 and "token" in js, f"HTTP {st}")
    S["tok"] = js.get("token")
    st, _, _ = call("POST", "/auth/signup", {"name": "Eval User", "email": email, "password": pw})
    check("T02", "Duplicate e-mail is rejected (409)", st == 409, f"HTTP {st}")
    st, _, _ = call("POST", "/auth/signup", {"name": "X", "email": "weak" + email, "password": "123"})
    check("T03", "Password shorter than 6 characters is rejected (400)", st == 400, f"HTTP {st}")
    st, js, _ = call("POST", "/auth/login", {"email": email, "password": pw})
    check("T04", "Login with valid credentials returns a token", st == 200 and "token" in js, f"HTTP {st}")
    st, _, _ = call("POST", "/auth/login", {"email": email, "password": "wrong-password"})
    check("T05", "Login with a wrong password is rejected (401)", st == 401, f"HTTP {st}")
    st, _, _ = call("GET", "/devices")
    check("T06", "Protected endpoint without a token is rejected (401)", st == 401, f"HTTP {st}")
    tok = S["tok"]
    chip, secret = "A1B2C3D4E5F6", "eval-secret-123"
    st, js, _ = call("POST", "/devices/announce", {"chipId": chip, "secret": secret, "rssi": -55})
    check("T07", "Node announces itself (claimed = false)", st == 200 and js.get("claimed") is False, f"HTTP {st} {js}")
    st, js, _ = call("GET", "/devices/scan", token=tok)
    found = [f.get("tempId") for f in js.get("found", [])]
    check("T08", "Scan lists the announced plug", chip in found, f"HTTP {st}, found={found}")
    st, js, _ = call("POST", "/devices", {"name": "Eval Plug", "room": "Lab", "pairId": chip}, token=tok)
    did = (js.get("device") or {}).get("id"); S["did"] = did
    check("T09", "Device is added from the scan list (201)", st == 201 and did is not None, f"HTTP {st}")
    st, js, _ = call("POST", "/devices/announce", {"chipId": chip, "secret": secret, "rssi": -55})
    key = js.get("deviceKey"); S["key"] = key
    check("T10", "Node receives its deviceId and device key once claimed", js.get("claimed") is True and bool(key), f"HTTP {st}")
    did, key = S["did"], S["key"]
    st, _, _ = call("POST", f"/devices/{did}/readings", reading(1.000), key="wrong-key")
    check("T11", "Reading with a wrong device key is rejected (401)", st == 401, f"HTTP {st}")
    st, _, _ = call("POST", f"/devices/{did}/readings", reading(1.000), key=key)
    check("T12", "Reading with the valid key is stored (201)", st == 201, f"HTTP {st}")
    time.sleep(1)
    call("POST", f"/devices/{did}/readings", reading(1.001, p=75.0), key=key)
    st, js, _ = call("GET", f"/devices/{did}", token=tok)
    d = js.get("device", js)
    check("T13", "Latest values appear on the device (power = 75 W)", abs(float(d.get("power", -1)) - 75.0) < 0.01, f"HTTP {st}, power={d.get('power')}")
    st, js, _ = call("GET", f"/devices/{did}/readings?take=10", token=tok)
    check("T14", "History endpoint returns the stored readings", st == 200 and len(js.get("readings", [])) >= 2, f"{len(js.get('readings', []))} rows")
    st, js, _ = call("POST", "/auth/signup", {"name": "Other", "email": "other" + S["email"], "password": pw})
    st2, _, _ = call("GET", f"/devices/{did}", token=js.get("token"))
    check("T15", "Another user cannot read this device (404)", st2 == 404, f"HTTP {st2}")
    st, js, _ = call("POST", f"/devices/{did}/toggle", token=tok)
    d = js.get("device", {})
    check("T16", "App toggles the relay: device state flips to ON", st == 200 and d.get("isOn") is True, f"HTTP {st}")
    st, js, _ = call("GET", f"/devices/{did}/command", key=key)
    check("T17", "Node polls and receives the pending command (ON)", st == 200 and js.get("command") is True, f"HTTP {st} {js}")
    st, js, _ = call("GET", f"/devices/{did}/command", key=key)
    check("T18", "Command is one-shot: the next poll returns no command", st == 200 and js.get("command") is None, f"HTTP {st} {js}")
    st, _, _ = call("GET", f"/devices/{did}/command", key="bad-key")
    check("T19", "Command poll with a wrong key is rejected (401)", st == 401, f"HTTP {st}")
    st, _, _ = call("PUT", f"/devices/{did}/threshold", {"limitValue": 100, "isActive": True}, token=tok)
    check("T20", "Power threshold (100 W) is saved", st == 200, f"HTTP {st}")
    call("POST", f"/devices/{did}/readings", reading(1.002, p=150.0, i=0.7), key=key)
    st, js, _ = call("GET", "/alerts", token=tok)
    n1 = len([a for a in js.get("alerts", []) if a.get("type") == "power"])
    check("T21", "Reading above the threshold raises a power alert", st == 200 and n1 >= 1, f"{n1} power alert(s)")
    call("POST", f"/devices/{did}/readings", reading(1.003, p=160.0, i=0.72), key=key)
    st, js, _ = call("GET", "/alerts", token=tok)
    n2 = len([a for a in js.get("alerts", []) if a.get("type") == "power"])
    check("T22", "Repeated overload within 10 minutes does not flood alerts", n2 == n1, f"{n1} -> {n2}")
    st, _, _ = call("PATCH", "/alerts/read-all", token=tok)
    st2, js, _ = call("GET", "/alerts", token=tok)
    check("T23", "Mark all alerts as read", st == 200 and js.get("unreadCount") == 0, f"HTTP {st}, unread={js.get('unreadCount')}")
    st, _, _ = call("GET", "/statistics?range=day", token=tok)
    check("T24", "Statistics endpoint answers (day range)", st == 200, f"HTTP {st}")
    st, js, _ = call("GET", "/tariff-tiers", token=tok)
    check("T25", "Tariff tiers are available", st == 200 and len(js.get("tiers", [])) > 0, f"{len(js.get('tiers', []))} tiers")
    time.sleep(OFFLINE_AFTER + 2)   # silence from the node
    st, _, _ = call("POST", f"/devices/{did}/toggle", token=tok)
    check("T26", f"Switching an offline device (silent > {int(OFFLINE_AFTER)} s) is refused (409)", st == 409, f"HTTP {st}")
    call("POST", f"/devices/{did}/readings", reading(1.004, p=0.0, i=0.0), key=key)

def bench(name, fn, n=200):
    for _ in range(10): fn()       # warm-up
    ts, ok = [], 0
    for _ in range(n):
        st, ms = fn(); ts.append(ms); ok += st in (200, 201)
    s = stats(ts); s.update({"name": name, "n": n, "ok": ok, "fail": n - ok}); PERF.append(s)

def performance():
    tok, did, key = S["tok"], S["did"], S["key"]
    cnt = [2.0]
    def g():
        st, _, ms = call("GET", "/devices", token=tok); return st, ms
    def p():
        cnt[0] += 0.0001
        st, _, ms = call("POST", f"/devices/{did}/readings", reading(cnt[0], p=60.0), key=key); return st, ms
    def c():
        st, _, ms = call("GET", f"/devices/{did}/command", key=key); return st, ms
    bench("GET /api/devices (user token)", g)
    bench("POST /api/devices/{id}/readings (device key)", p)
    bench("GET /api/devices/{id}/command (device key)", c)

def node_loop():
    """Emulate the firmware cycle (5 s) and measure relay-command latency + delivery."""
    tok, did, key = S["tok"], S["did"], S["key"]
    st, js, _ = call("GET", f"/devices/{did}/readings?take=2000", token=tok)
    before = len(js.get("readings", []))
    stop, starts, got = threading.Event(), [], []
    relay, sent, fails, e = [False], [0], [0], [10.0]
    def node():
        nxt = time.perf_counter()
        while not stop.is_set():
            starts.append(time.perf_counter())
            e[0] += 0.0001
            st, _, _ = call("POST", f"/devices/{did}/readings", reading(e[0], p=60.0 if relay[0] else 0.0, i=0.27 if relay[0] else 0.0), key=key)
            sent[0] += 1; fails[0] += st != 201
            st, js, _ = call("GET", f"/devices/{did}/command?relay={'true' if relay[0] else 'false'}", key=key)
            if st == 200 and js.get("command") is not None:
                relay[0] = bool(js["command"]); got.append(time.perf_counter())
            nxt += 5.0; stop.wait(max(0.0, nxt - time.perf_counter()))
    th = threading.Thread(target=node, daemon=True); th.start(); time.sleep(1)
    lat = []
    for _ in range(10):
        time.sleep(random.uniform(0.5, 4.0))
        n = len(got); t0 = time.perf_counter()
        st, _, _ = call("POST", f"/devices/{did}/toggle", token=tok)
        if st != 200: continue
        while len(got) == n and time.perf_counter() < t0 + 12: time.sleep(0.02)
        if len(got) > n: lat.append((got[n] - t0) * 1000)
    stop.set(); th.join(timeout=8)
    st, js, _ = call("GET", f"/devices/{did}/readings?take=2000", token=tok)
    stored = len(js.get("readings", [])) - before
    iv = [b - a for a, b in zip(starts, starts[1:])]
    S["node"] = {"cycles": sent[0], "failed": fails[0], "stored": stored,
                 "interval": stats(iv) if iv else None, "latency": stats(lat) if lat else None, "latency_n": len(lat)}

def db_evidence():
    out = []
    try:
        con = sqlite3.connect(f"file:{DB}?mode=ro", uri=True)
        n = con.execute("SELECT COUNT(*) FROM Readings").fetchone()[0]
        rows = con.execute("SELECT Id, DeviceId, Voltage, Current, Power, Energy, Frequency, PowerFactor, Timestamp FROM Readings ORDER BY Id DESC LIMIT 6").fetchall()
        out = [n, rows]
    except Exception as ex:
        NOTES.append("Database query failed: " + repr(ex))
    return out

def f(x, d=0): return f"{x:.{d}f}"

def write(db):
    ok = sum(r["ok"] for r in RESULTS); tot = len(RESULTS)
    L = ["# Smart Plug Energy: evaluation run", "",
         f"Environment: GitHub-hosted runner ({platform.system()} {platform.release()}), ASP.NET Core API + SQLite and an ESP32 protocol emulator, all on localhost. Date: {datetime.datetime.utcnow():%Y-%m-%d %H:%M} UTC.",
         "Measured on a development machine with an emulated node, not on the physical ESP32 and not over a real Wi-Fi/internet path.", "",
         f"## Functional and integration tests: {ok}/{tot} passed", "", "| ID | Test | Result | Detail |", "|---|---|---|---|"]
    for r in RESULTS: L.append(f"| {r['id']} | {r['desc']} | {'PASS' if r['ok'] else 'FAIL'} | {r['detail']} |")
    L += ["", "## API response time (sequential requests, localhost)", "", "| Endpoint | Requests | OK | Failed | Avg ms | Median ms | p95 ms | Max ms |", "|---|---|---|---|---|---|---|---|"]
    for p in PERF: L.append(f"| {p['name']} | {p['n']} | {p['ok']} | {p['fail']} | {f(p['avg'],1)} | {f(p['median'],1)} | {f(p['p95'],1)} | {f(p['max'],1)} |")
    nd = S.get("node")
    if nd:
        L += ["", "## Emulated node: 5 s cycle, delivery and relay-command latency", "",
              "| Metric | Value |", "|---|---|", f"| Reading cycles sent | {nd['cycles']} |", f"| Failed posts | {nd['failed']} |",
              f"| Readings stored by the API | {nd['stored']} ({f(100*nd['stored']/max(1,nd['cycles']),1)}% of cycles) |"]
        if nd["interval"]: L.append(f"| Reading interval (s): avg / min / max | {f(nd['interval']['avg'],2)} / {f(nd['interval']['min'],2)} / {f(nd['interval']['max'],2)} |")
        if nd["latency"]: L.append(f"| Relay command latency, tap to node receives it (s): avg / median / max (n={nd['latency_n']}) | {f(nd['latency']['avg']/1000,2)} / {f(nd['latency']['median']/1000,2)} / {f(nd['latency']['max']/1000,2)} |")
        L.append("")
        L.append("The latency is dominated by the 5 s polling cycle: a command waits for the next poll.")
    if db:
        L += ["", f"## Database evidence: table Readings ({db[0]} rows), newest 6", "", "| Id | DeviceId | Voltage | Current | Power | Energy | Freq | PF | Timestamp |", "|---|---|---|---|---|---|---|---|---|"]
        for r in db[1]: L.append("| " + " | ".join(str(x) for x in r) + " |")
    for n in NOTES: L += ["", "Note: " + n]
    open("results.md", "w").write("\n".join(L) + "\n")
    json.dump({"tests": RESULTS, "perf": PERF, "node": S.get("node")}, open("results.json", "w"), indent=2, default=str)
    print("\n".join(L))

if __name__ == "__main__":
    if not wait_ready():
        check("T00", "API reachable on localhost", False, "API did not start; see api.log")
    else:
        safe("functional", functional)
        if S.get("did"):
            safe("performance", performance); safe("node_loop", node_loop)
    write(db_evidence())
