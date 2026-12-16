"""Measures JobScraper's memory on a scratch copy at each step, for a few GC settings. Starts and stops its own process.

    python memtest.py APPDIR [variant]

APPDIR is a scratch copy of the built app with a copy of the data (see e2e.py prepare). Needs JOBSCRAPER_DIAG=1 (set here)
for /api/debug/memory. "settled" is measured after the app has been quiet long enough for its idle trim (MemoryTrimmer).
"""
import json
import os
import subprocess
import sys
import time
import urllib.parse
import urllib.request

APP = sys.argv[1] if len(sys.argv) > 1 else "scratch-app"
BASE = "http://localhost:5093"
EXE = "JobScraper.exe" if os.name == "nt" else "JobScraper"


def get(path, body=None, raw=False):
    req = urllib.request.Request(BASE + path, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", "X-JobScraper": "1"})
    with urllib.request.urlopen(req, timeout=300) as r:
        data = r.read()
        return data if raw else json.loads(data or b"null")


def mem():
    return get("/api/debug/memory")


def line(label, m):
    print(f"  {label:<30} WS {m['workingSetMb']:>4} MB  private {m['privateMb']:>4} MB  heap {m['heapMb']:>3} MB  "
          f"committed {m['committedMb']:>3} MB  peak WS {m['peakWorkingSetMb']:>4} MB  trims {m.get('trims', '-')}")


def settle(label):
    time.sleep(50)  # the idle trim needs ~20-40 s of quiet after activity
    line(label + ", settled", mem())


def run(name, extra_env):
    env = dict(os.environ, JOBSCRAPER_DIAG="1", ANTHROPIC_API_KEY="test-key-not-real", ANTHROPIC_BASE_URL="http://127.0.0.1:9", **extra_env)
    p = subprocess.Popen([os.path.join(APP, EXE), "--Ui:Url=" + BASE, "--Scraper:SitesDirectory=nosites"],
                         cwd=APP, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        for _ in range(120):
            try:
                get("/api/scraper")
                break
            except Exception:
                time.sleep(0.5)
        m = mem()
        print(f"{name}  (server GC {m['serverGc']}, concurrent GC {m.get('concurrentGc')}, conserve {m.get('conserveMemory')})")
        settle("started")
        # The page: stats, sites, the first page of the table, automation panel.
        for path in ["/api/stats", "/api/sites", "/api/jobs?pageSize=50", "/api/automation", "/api/views", "/api/scraper"]:
            get(path)
        line("page loaded", mem())
        settle("page open")
        get("/api/jobs?pageSize=500&sort=title&filter=" + urllib.parse.quote(json.dumps({"title": "IT, systems", "matches": []})))
        get("/api/ai/plan", {"kind": "titles"})
        get("/api/automations/preview", {"name": "x", "service": "webhook", "criteria": {"matches": ["High"]}})
        line("filter + AI plan + preview", mem())
        get("/api/export?spec=" + urllib.parse.quote(json.dumps({"source": "all", "columns": "all"})), raw=True)
        line("+ export of all jobs", mem())
        settle("after all that")
    finally:
        p.terminate()
        p.wait(timeout=20)


variants = {
    "before Phase 4 GC settings (concurrent GC, no conserve)": {"DOTNET_gcConcurrent": "1", "DOTNET_GCConserveMemory": "0"},
    "Phase 4 settings (from runtimeconfig)": {},
}
for name, env in variants.items():
    if len(sys.argv) > 2 and sys.argv[2] not in name:
        continue
    run(name, env)
