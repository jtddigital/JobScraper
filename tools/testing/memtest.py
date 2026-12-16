"""Measures JobScraper's memory on the scratch copy at each step, for a few GC settings. Starts and stops its own process."""
import json
import os
import subprocess
import sys
import time
import urllib.request

APP = sys.argv[1] if len(sys.argv) > 1 else "scratch-app"  # a scratch copy of the built app with a copy of the data
BASE = "http://localhost:5093"


def get(path, body=None):
    req = urllib.request.Request(BASE + path, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", "X-JobScraper": "1"})
    with urllib.request.urlopen(req, timeout=120) as r:
        return json.loads(r.read() or b"null")


def mem(label):
    time.sleep(2)
    m = get("/api/debug/memory")
    live = get("/api/debug/memory?collect=true")
    time.sleep(1)
    after = get("/api/debug/memory")
    print(f"  {label:<26} WS {m['workingSetMb']:>4} MB (heap {m['heapMb']:>3}, committed {m['committedMb']:>3})"
          f" | live after full GC: heap {live['heapMb']:>3} MB, WS then {after['workingSetMb']:>4} MB")


def run(name, extra_env):
    env = dict(os.environ, JOBSCRAPER_DIAG="1", ANTHROPIC_API_KEY="test-key-not-real", ANTHROPIC_BASE_URL="http://127.0.0.1:9", **extra_env)
    p = subprocess.Popen([os.path.join(APP, "JobScraper.exe"), "--Ui:Url=" + BASE, "--Scraper:SitesDirectory=nosites"],
                         cwd=APP, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        for _ in range(60):
            try:
                get("/api/scraper")
                break
            except Exception:
                time.sleep(0.5)
        print(f"{name}  (server GC: {get('/api/debug/memory')['serverGc']})")
        time.sleep(25)  # let the background services start (auto-screen waits 20 s)
        mem("idle after start")
        get("/api/jobs?pageSize=50")
        mem("table loaded")
        get("/api/ai/profile")
        get("/api/ai/plan", {"kind": "titles"})
        mem("+ AI plan (CSV + cache)")
        get("/api/automation/preview", {"enabled": True, "matches": ["High"], "filter": {}})
        mem("+ notification preview")
        time.sleep(20)
        mem("20 s later, idle")
    finally:
        p.terminate()
        p.wait(timeout=20)


variants = {
    "default (workstation, concurrent GC)": {},
    "GCConserveMemory=7": {"DOTNET_GCConserveMemory": "7"},
    "concurrent GC off + conserve 7": {"DOTNET_gcConcurrent": "0", "DOTNET_GCConserveMemory": "7"},
}
for name, env in variants.items():
    if len(sys.argv) > 2 and sys.argv[2] not in name:
        continue
    run(name, env)
