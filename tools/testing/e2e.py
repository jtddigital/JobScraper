"""End-to-end checks of JobScraper against local fakes, on a scratch copy of the built app with a COPY of the data.

    python e2e.py prepare SCRATCH [DATA_DIR]   copy the Release build to SCRATCH/app and (optionally) a copy of DATA_DIR
                                               (jobs.csv, ai/*.jsonl, settings.json, notifications.jsonl). The copied
                                               settings are made safe first: automation off, webhook pointed at the fake.
    python e2e.py import SCRATCH               start the app once, then compare the database with the copied files
    python e2e.py flow SCRATCH                 scraping, removed jobs, AI screening (fake Claude), notifications, table API

Never point this at src/JobScraper/output: it only ever touches SCRATCH. Uses ports 5094 (app) and 5095 (fakes).
"""
import csv
import glob
import json
import os
import re
import shutil
import sqlite3
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "..", ".."))
APP_PORT, FAKE_PORT = 5094, 5095
BASE = f"http://localhost:{APP_PORT}"
FAKE = f"http://127.0.0.1:{FAKE_PORT}"
EXE = "JobScraper.exe" if os.name == "nt" else "JobScraper"
failures = []


def check(cond, label):
    print(("  ok    " if cond else "  FAIL  ") + label)
    if not cond:
        failures.append(label)


def http(path, body=None, base=BASE, headers=None, method=None):
    h = {"Content-Type": "application/json", "X-JobScraper": "1"}
    h.update(headers or {})
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(base + path, data=data, headers=h, method=method)
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            raw = r.read()
            return r.status, (json.loads(raw) if raw and r.headers.get_content_type() == "application/json" else raw)
    except urllib.error.HTTPError as e:
        raw = e.read()
        try:
            return e.code, json.loads(raw)
        except Exception:
            return e.code, raw


def app_dir(scratch):
    return os.path.join(scratch, "app")


def prepare(scratch, data_dir=None):
    build = os.path.join(REPO, "src", "JobScraper", "bin", "Release", "net10.0")
    app = app_dir(scratch)
    if os.path.exists(app):
        shutil.rmtree(app)
    shutil.copytree(build, app)
    os.makedirs(os.path.join(app, "nosites"), exist_ok=True)
    out = os.path.join(app, "output")
    os.makedirs(os.path.join(out, "ai"), exist_ok=True)
    if data_dir:
        for name in ["jobs.csv", "settings.json", "notifications.jsonl", os.path.join("ai", "title-screen.jsonl"), os.path.join("ai", "analysis.jsonl")]:
            src = os.path.join(data_dir, name)
            if os.path.exists(src):
                shutil.copy2(src, os.path.join(out, name))
        settings = os.path.join(out, "settings.json")
        if os.path.exists(settings):
            s = json.load(open(settings, encoding="utf-8"))
            s["autoScreen"] = False
            w = s.setdefault("webhook", {})
            w["enabled"] = False
            w["url"] = f"{FAKE}/api/webhook/test-ha"
            w["token"] = ""
            w["userKey"] = ""
            json.dump(s, open(settings, "w", encoding="utf-8"))
    # Sample resume and context (never the real ones).
    subprocess.run([sys.executable, os.path.join(HERE, "make_testfiles.py"), app], check=True, stdout=subprocess.DEVNULL)
    sites = os.path.join(app, "testsites")
    os.makedirs(sites, exist_ok=True)
    json.dump({"name": "Fake Careers", "company": "Fake Pharma", "type": "json", "intervalMinutes": 1,
               "request": {"url": f"{FAKE}/site/jobs.json"}, "items": "jobs",
               "fields": {"id": "id", "title": "title", "location": "location", "url": "url"}},
              open(os.path.join(sites, "fake.json"), "w"))
    print("prepared", app)


def start_fakes(start=0):
    p = subprocess.Popen([sys.executable, os.path.join(HERE, "fakes.py"), str(FAKE_PORT), str(start)])
    for _ in range(50):
        try:
            http("/received", base=FAKE)
            return p
        except Exception:
            time.sleep(0.1)
    raise RuntimeError("fakes did not start")


def start_app(scratch, sites="nosites", extra_args=(), env_extra=None):
    app = app_dir(scratch)
    env = dict(os.environ, ANTHROPIC_API_KEY="test-key-not-real", ANTHROPIC_BASE_URL=FAKE, JOBSCRAPER_DIAG="1", DOTNET_ENVIRONMENT="Production")
    env.update(env_extra or {})
    log = open(os.path.join(scratch, "app.log"), "a", encoding="utf-8")
    p = subprocess.Popen([os.path.join(app, EXE), f"--Ui:Url={BASE}", f"--Scraper:SitesDirectory={sites}", "--Scraper:TickSeconds=5", "--Scraper:MinIntervalMinutes=1", *extra_args],
                         cwd=app, env=env, stdout=log, stderr=subprocess.STDOUT)
    for _ in range(240):
        try:
            if http("/api/scraper")[0] == 200:
                return p
        except Exception:
            time.sleep(0.5)
        if p.poll() is not None:
            raise RuntimeError("app exited; see app.log")
    raise RuntimeError("app did not start")


def stop(p):
    if p and p.poll() is None:
        p.terminate()
        try:
            p.wait(timeout=20)
        except subprocess.TimeoutExpired:
            p.kill()


def is_shortlisted(v):
    return (v or "").strip().lower() not in ("", "n", "no", "0", "false", "-")


def norm(t):
    return re.sub(r"\s+", " ", t.strip().lower())


def expected_counts(out):
    exp = {}
    with open(os.path.join(out, "jobs.csv"), encoding="utf-8-sig", newline="") as f:
        rows = list(csv.DictReader(f))
    rows = [r for r in rows if (r.get("Site") or "").strip() or (r.get("Title") or "").strip()]
    exp["jobs"] = len(rows)
    exp["starred"] = sum(is_shortlisted(r.get("ShortList")) for r in rows)
    exp["analyzed"] = sum(bool((r.get("AnalyzedUtc") or "").strip()) for r in rows)
    exp["removed"] = sum(bool((r.get("RemovedUtc") or "").strip()) for r in rows)
    exp["high"] = sum((r.get("TitleMatch") or "") == "High" for r in rows)

    def keys(path, fn):
        seen = set()
        if os.path.exists(path):
            for line in open(path, encoding="utf-8"):
                try:
                    k = fn(json.loads(line))
                except Exception:
                    continue
                if k:
                    seen.add(k)
        return seen

    exp["title_results"] = len(keys(os.path.join(out, "ai", "title-screen.jsonl"), lambda r: (r["profile"], norm(r["title"])) if r.get("match") else None))
    exp["analyses"] = len(keys(os.path.join(out, "ai", "analysis.jsonl"), lambda r: (r["profile"], r["key"]) if r.get("result") else None))
    exp["sent"] = len(keys(os.path.join(out, "notifications.jsonl"), lambda r: r["key"] if r.get("ok") else None))
    return exp


def cmd_import(scratch):
    out = os.path.join(app_dir(scratch), "output")
    db_path = os.path.join(out, "jobscraper.db")
    if os.path.exists(db_path):
        for suffix in ("", "-wal", "-shm"):
            if os.path.exists(db_path + suffix):
                os.remove(db_path + suffix)
    before = {n: os.path.getmtime(os.path.join(out, n)) for n in ["jobs.csv", "settings.json", "notifications.jsonl"] if os.path.exists(os.path.join(out, n))}
    exp = expected_counts(out)
    print("expected from the files:", exp)
    fakes = start_fakes()
    t0 = time.time()
    p = start_app(scratch)
    print(f"  app answered after {time.time() - t0:.1f} s (import included)")
    try:
        db = sqlite3.connect(db_path)
        got = {
            "jobs": db.execute("select count(*) from jobs").fetchone()[0],
            "starred": db.execute("select count(*) from jobs where shortlisted=1").fetchone()[0],
            "analyzed": db.execute("select count(*) from jobs where analyzed_utc is not null").fetchone()[0],
            "removed": db.execute("select count(*) from jobs where removed_utc is not null").fetchone()[0],
            "high": db.execute("select count(*) from jobs where title_match='High'").fetchone()[0],
            "title_results": db.execute("select count(*) from title_results").fetchone()[0],
            "analyses": db.execute("select count(*) from analyses").fetchone()[0],
            "sent": db.execute("select count(*) from notifications_sent").fetchone()[0],
        }
        print("in the database:        ", got)
        for k, v in exp.items():
            check(got[k] == v, f"{k}: {got[k]} (files: {v})")
        autos = db.execute("select id, name, enabled, since_utc from automations").fetchall()
        check(len(autos) == 1 and autos[0][1] == "Home Assistant", f"automation #1 named Home Assistant: {[(a[0], a[1], a[2]) for a in autos]}")
        settings_path = os.path.join(out, "settings.json")
        if os.path.exists(settings_path):
            since = json.load(open(settings_path, encoding="utf-8")).get("webhook", {}).get("sinceUtc")
            check(bool(autos) and since is not None and autos[0][3] is not None and autos[0][3][:19] == since[:19],
                  f"sinceUtc kept: {autos[0][3] if autos else None} (file: {since})")
        est = db.execute("select count(*) from jobs where salary_estimate is not null").fetchone()[0]
        with_amount = db.execute("select count(*) from jobs where salary glob '*[0-9][0-9][0-9]*'").fetchone()[0]
        check(est > 0 and est >= with_amount * 0.8, f"salary estimates from imported salary text: {est} of {with_amount} with an amount")
        mode = db.execute("pragma journal_mode").fetchone()[0]
        check(mode == "wal", f"journal_mode {mode}")
        db.close()
        st, stats = http("/api/stats")
        check(st == 200 and stats["total"] == exp["jobs"], f"/api/stats total {stats.get('total')}")
        st, jobs = http("/api/jobs?match=High&pageSize=5")
        check(st == 200 and jobs["total"] == exp["high"], f"/api/jobs High total {jobs.get('total')}")
        st, page = http("/api/jobs?pageSize=3&sort=found")
        if page.get("items"):
            k = page["items"][0]["key"]
            st, d = http("/api/job?key=" + urllib.request.quote(k))
            check(st == 200 and d.get("Key") == k and "Title" in d, "job detail by key")
        if os.path.exists(settings_path):
            sw = json.load(open(settings_path, encoding="utf-8")).get("webhook", {})
            st, au = http("/api/automation")
            first = au["automations"][0]["automation"] if au.get("automations") else {}
            want = [] if sw.get("everyNewJob") else sorted(sw.get("matches", []))
            check(first.get("name") == "Home Assistant" and sorted(first.get("criteria", {}).get("matches", [])) == want
                  and first.get("service") == sw.get("service") and first.get("summary") == sw.get("summary", False),
                  f"automation #1 keeps the webhook's settings (matches {first.get('criteria', {}).get('matches')})")
        st, mem = http("/api/scraper")
        print("  memory:", mem.get("memory"))
        after = {n: os.path.getmtime(os.path.join(out, n)) for n in before}
        check(before == after, "original files untouched")
    finally:
        stop(p)
        stop(fakes)
    # A second start must not import again.
    fakes = start_fakes()
    p = start_app(scratch)
    try:
        db = sqlite3.connect(db_path)
        n = db.execute("select count(*) from jobs").fetchone()[0]
        check(n == exp["jobs"], f"no second import on restart ({n} jobs)")
        db.close()
    finally:
        stop(p)
        stop(fakes)


def wait_for(fn, timeout, label, interval=1.0):
    end = time.time() + timeout
    while time.time() < end:
        v = fn()
        if v:
            return v
        time.sleep(interval)
    check(False, label + " (timed out)")
    return None


def cmd_flow(scratch):
    """Fresh database, fake career site, fake Claude and fake webhook."""
    out = os.path.join(app_dir(scratch), "output")
    for name in os.listdir(out):
        path = os.path.join(out, name)
        if os.path.isfile(path):
            os.remove(path)
    shutil.rmtree(os.path.join(out, "ai"), ignore_errors=True)
    fakes = start_fakes()
    p = start_app(scratch, sites="testsites")
    try:
        # Scraping: the fake site lists 3 jobs and one more on each poll.
        got = wait_for(lambda: http("/api/stats")[1].get("total", 0) >= 3, 60, "first scrape recorded jobs")
        check(bool(got), "first scrape recorded jobs")
        st, jobs = http("/api/jobs?pageSize=50&match=")
        check(jobs["total"] >= 3 and all(j["company"] == "Fake Pharma" for j in jobs["items"]), f"jobs listed ({jobs['total']})")

        # Shortlist.
        key = jobs["items"][0]["key"]
        st, r = http("/api/shortlist", {"keys": [key], "on": True})
        check(st == 200 and r["changed"] == 1, "star a job")
        st, r = http("/api/jobs?shortlisted=true")
        check(r["total"] == 1, "shortlist filter")
        st, r = http("/api/shortlist", {"keys": [key], "on": True}, headers={"X-JobScraper": "0"})
        check(st == 403, f"POST without the page's header refused ({st})")

        # AI title screening against the fake Claude.
        st, plan = http("/api/ai/plan", {"kind": "titles"})
        check(st == 200 and plan["items"] >= 3, f"title plan: {plan.get('items')} titles")
        st, task = http("/api/ai/run", {"kind": "titles"})
        check(st == 200, f"title run started ({st} {task if st != 200 else ''})")
        wait_for(lambda: http("/api/ai/task")[1].get("state") in ("done", "failed"), 60, "title run finished")
        st, task = http("/api/ai/task")
        check(task.get("state") == "done", f"title run done ({task.get('state')}, {task.get('error')})")
        st, r = http("/api/jobs?match=Unscreened")
        unscreened = r["total"]
        st, r = http("/api/jobs?match=High")
        check(r["total"] >= 1, f"High matches after screening ({r['total']}; unscreened {unscreened})")

        # Filters: title has any of / but none of.
        st, r = http("/api/jobs?title=" + urllib.request.quote("veeva, infrastructure") + "&titleNot=lead")
        check(st == 200 and all(("veeva" in j["title"].lower() or "infrastructure" in j["title"].lower()) and "lead" not in j["title"].lower()
                                for j in r["items"]), f"text filters ({r['total']})")

        # Automations: two named automations get the same new job, each in its own format.
        def received(path):
            return [x for x in http("/received", base=FAKE)[1]["webhook"] if x["id"] == path]
        st, r = http("/api/automations", {"name": "Test hook", "enabled": True, "service": "webhook", "url": f"{FAKE}/hook/test",
                                          "criteria": {"matches": []}, "summary": False})
        check(st == 200 and r["saved"]["id"] > 0, f"automation 'Test hook' saved ({st} {r if st != 200 else ''})")
        hook_id = r["saved"]["id"]
        st, r = http("/api/automations", {"name": "Phone via ntfy", "enabled": True, "service": "ntfy", "url": f"{FAKE}/ntfy/jobs-topic",
                                          "criteria": {"matches": []}})
        check(st == 200, f"automation 'Phone via ntfy' saved ({st})")
        ntfy_id = r["saved"]["id"]
        st, r = http("/api/automations", {"name": "Test hook", "service": "webhook", "url": f"{FAKE}/x"})
        check(st == 400, "names are unique")
        st, r = http("/api/automations", {"name": "No url", "enabled": True, "service": "ntfy", "url": ""})
        check(st == 400, f"turning on without an address is refused: {r.get('error') if isinstance(r, dict) else r}")

        got = wait_for(lambda: received("/hook/test"), 150, "notification for a new job")
        check(bool(got), "webhook automation sent a job found after turning it on")
        if got:
            body = got[0]["body"]
            check(body.get("event") == "new_job" and body.get("url", "").startswith("https://fake-careers") and body.get("title", "").startswith("New job: ")
                  and body.get("automation") == "Test hook" and body.get("automationId") == hook_id,
                  f"webhook payload keeps title/message/url and adds the automation: {body.get('automation')} #{body.get('automationId')}")
        got_ntfy = wait_for(lambda: received("/ntfy/"), 60, "ntfy notification")
        if got_ntfy:
            body = got_ntfy[0]["body"]
            check(body.get("topic") == "jobs-topic" and body.get("title") == "Phone via ntfy" and body.get("message", "").startswith("New job: "),
                  f"ntfy: title is the name, message starts with the job line ({body.get('title')})")
            first_hook = {x["body"]["url"] for x in received("/hook/test")}
            first_ntfy = {x["body"]["click"] for x in received("/ntfy/")}
            check(bool(first_hook & first_ntfy), "the same job was sent by both automations")

        # Test button: IFTTT format, unsaved.
        st, r = http("/api/automations/test", {"name": "IFTTT test", "service": "ifttt", "url": f"{FAKE}/ifttt/trigger"})
        got = received("/ifttt/trigger")
        check(st == 200 and r["ok"] and got and got[-1]["body"]["value1"] == "IFTTT test" and got[-1]["body"]["value3"].startswith("http"),
              "test button: IFTTT value1 is the name, value3 the link")

        # Duplicate, history, delete.
        st, r = http(f"/api/automations/{hook_id}/duplicate", {})
        dup = r.get("saved", {})
        check(st == 200 and dup.get("name") == "Test hook (copy)" and not dup.get("enabled"), f"duplicate: {dup.get('name')}, off")
        st, hist = http(f"/api/automations/{hook_id}/history")
        check(st == 200 and len(hist) >= 1 and all(h["ok"] for h in hist), f"sent history ({len(hist)})")
        st, r = http(f"/api/automations/{ntfy_id}/enable", {"enabled": False})
        check(st == 200 and not [x for x in r["automations"] if x["automation"]["id"] == ntfy_id][0]["automation"]["enabled"], "turn an automation off")
        st, r = http(f"/api/automations/{dup['id']}/delete", {})
        check(st == 200 and all(x["automation"]["id"] != dup["id"] for x in r["automations"]), "delete an automation")
        db = sqlite3.connect(os.path.join(out, "jobscraper.db"))
        orphans = db.execute("select count(*) from notifications_sent where automation_id not in (select id from automations)").fetchone()[0]
        db.close()
        check(orphans == 0, "no sent history left for deleted automations")

        # Your review marks, sorting by several columns (kept in a view), the salary estimate from an analysis.
        st, r = http("/api/jobs?pageSize=50&match=&sort=title:asc")
        keys = [j["key"] for j in r["items"]]
        st, r = http("/api/status", {"keys": [keys[0]], "status": "applied"})
        check(st == 200 and r["changed"] == 1, "mark a job as applied")
        http("/api/status", {"keys": [keys[1]], "status": "rejected"})
        st, r = http("/api/jobs?" + urllib.parse.urlencode({"filter": json.dumps({"status": "applied", "matches": []})}))
        check(r["total"] == 1 and r["items"][0]["status"] == "applied", "filter: applied")
        st, all_ = http("/api/jobs?" + urllib.parse.urlencode({"filter": json.dumps({"matches": []})}))
        st, active = http("/api/jobs?" + urllib.parse.urlencode({"filter": json.dumps({"status": "active", "matches": []})}))
        check(active["total"] == all_["total"] - 1, "filter: hide not interested")
        st, r = http("/api/jobs?" + urllib.parse.urlencode({"filter": json.dumps({"matches": []}), "sort": "status:desc,title:asc"}))
        order = [j["status"] for j in r["items"]]
        check(order[0] == "applied" and order[-1] == "rejected", f"sort by status, then title: {order}")
        st, r = http("/api/jobs?" + urllib.parse.urlencode({"filter": json.dumps({"matches": []}), "sort": "none"}))
        check(st == 200 and r["items"][0]["firstSeenUtc"] >= r["items"][-1]["firstSeenUtc"], "no sorting: newest found first")
        st, v = http("/api/views", {"name": "Reviewed", "filter": {"matches": []}, "sort": "status:desc,title:asc"})
        check(st == 200 and v["sort"] == "status:desc,title:asc", f"a view keeps its sorting ({v.get('sort')})")
        st, r = http("/api/status", {"keys": [keys[1]], "status": ""})
        check(r["changed"] == 1, "clear a mark")
        st, r = http("/api/jobs?" + urllib.parse.urlencode({"filter": json.dumps({"titleNot": '"lead"', "matches": []})}))
        check(st == 200 and all("lead" not in j["title"].lower().split() for j in r["items"]), "a quoted word in 'but none of'")

        st, task = http("/api/ai/run", {"kind": "analyze", "keys": [keys[0]], "redo": True})
        check(st == 200, f"analysis started ({st} {task if st != 200 else ''})")
        wait_for(lambda: http("/api/ai/task")[1].get("state") in ("done", "failed"), 60, "analysis finished")
        st, d = http("/api/job?key=" + urllib.request.quote(keys[0]))
        check(d.get("SalaryEstimate") == "125000" and d.get("Salary", "").startswith("USD 100,000"),
              f"analysis fills the salary estimate: {d.get('SalaryEstimate')} from '{d.get('Salary')}'")

        # Removed jobs: hide job 0 from the site; after two complete scrapes it's marked.
        http("/drop?ids=0", base=FAKE)
        got = wait_for(lambda: http("/api/jobs?posting=removed")[1]["total"] >= 1, 200, "job marked no longer posted", interval=3)
        check(bool(got), "a job missing from two scrapes is marked removed")
        http("/drop?ids=", base=FAKE)
    finally:
        stop(p)

    # Restart: nothing is sent twice, and the schedule is kept.
    sent_before = len([x for x in http("/received", base=FAKE)[1]["webhook"] if x["id"] in ("/hook/test",)])
    db = sqlite3.connect(os.path.join(out, "jobscraper.db"))
    sched = db.execute("select count(*) from site_schedule where next_run_utc is not null").fetchone()[0]
    db.close()
    check(sched >= 1, f"site schedule saved ({sched})")
    p = start_app(scratch, sites="nosites")
    try:
        time.sleep(15)
        sent_after = len([x for x in http("/received", base=FAKE)[1]["webhook"] if x["id"] == "/hook/test"])
        check(sent_after == sent_before, f"no repeats after restart ({sent_before} -> {sent_after})")
    finally:
        stop(p)
        stop(fakes)


def cmd_export(scratch):
    """Export, saved views and the scheduled jobs.csv, on the imported copy of the data."""
    app = app_dir(scratch)
    out = os.path.join(app, "output")
    fakes = start_fakes()
    p = start_app(scratch)
    try:
        # The table: a filter as JSON gives the same result as the separate parameters.
        st, a = http("/api/jobs?match=High,Medium&title=" + urllib.request.quote("IT, systems") + "&posting=open&pageSize=5")
        f = {"matches": ["High", "Medium"], "title": "IT, systems", "posting": "open"}
        st, b = http("/api/jobs?pageSize=5&filter=" + urllib.request.quote(json.dumps(f)))
        check(a["total"] == b["total"] and a["total"] > 0, f"filter JSON = parameters ({a['total']} / {b['total']})")

        # Saved views.
        st, v = http("/api/views", {"name": "IT High+Medium", "filter": f, "sort": "found", "dir": "desc"})
        check(st == 200 and v["id"] > 0, f"view saved ({st})")
        st, v2 = http("/api/views", {"name": "it high+medium", "filter": {**f, "location": "remote"}})
        check(st == 200 and v2["id"] == v["id"] and v2["filter"]["location"] == "remote", "same name (any case) updates the view")
        st, r = http("/api/views", {"name": "  "})
        check(st == 400, "a view needs a name")
        st, views = http("/api/views")
        check(len(views) == 1, f"one view listed ({len(views)})")

        # An automation that follows the view: its conditions are the view's, and saving the view changes it.
        def automation(aid):
            return next(x["automation"] for x in http("/api/automation")[1]["automations"] if x["automation"]["id"] == aid)
        st, r = http("/api/automations", {"name": "Follows IT", "enabled": True, "service": "webhook", "url": f"{FAKE}/hook/view",
                                          "criteria": {"matches": ["Low"], "title": "ignored"}, "viewId": v["id"], "followView": True})
        check(st == 200 and r["saved"]["followView"] and r["saved"]["criteria"]["location"] == "remote"
              and r["saved"]["criteria"]["title"] == "IT, systems" and r["saved"]["criteria"]["matches"] == ["High", "Medium"],
              f"following automation takes the view's filters ({st} {r if st != 200 else r['saved']['criteria']})")
        fid = r["saved"]["id"]
        since0 = r["saved"]["sinceUtc"]
        st, prev = http("/api/automations/preview", {"name": "x", "criteria": {"matches": []}, "viewId": v["id"], "followView": True})
        st2, prev2 = http("/api/automations/preview", {"name": "x", "criteria": {**f, "location": "remote"}})
        check(st == 200 and prev["matched"] == prev2["matched"], f"preview uses the view ({prev.get('matched')} / {prev2.get('matched')})")
        time.sleep(1.2)
        st, r = http("/api/automations", {**automation(fid), "name": "Follows IT views"})
        check(st == 200 and r["saved"]["sinceUtc"] == since0, "renaming doesn't restart an automation")
        time.sleep(1.2)
        st, v3 = http("/api/views", {"id": v["id"], "name": v2["name"], "filter": {**f, "location": "boston", "matches": ["High"]}, "sort": "title:asc"})
        check(st == 200 and v3["id"] == v["id"] and v3["sort"] == "title:asc", f"Save view updates the picked view by id ({st})")
        a2 = automation(fid)
        check(a2["criteria"]["location"] == "boston" and a2["criteria"]["matches"] == ["High"], f"saving the view changed the automation ({a2['criteria']['location']})")
        check(a2["sinceUtc"] > since0, "and it starts again from then")
        st, r = http("/api/automations", {"name": "Bad view", "service": "webhook", "url": f"{FAKE}/x", "viewId": 999999, "followView": True})
        check(st == 400, f"following a missing view is refused ({st})")
        st, other = http("/api/views", {"name": "Other", "filter": {"matches": []}})
        st, r = http("/api/views/" + str(other["id"]) + "/delete", {})
        check(automation(fid)["followView"], "deleting another view leaves it alone")
        st, keep = http("/api/views", {"id": v["id"], "name": v2["name"], "filter": {**f, "location": "boston", "matches": ["High"]}, "sort": "title:asc"})
        st, r = http(f"/api/views/{v['id']}/delete", {})
        a3 = automation(fid)
        check(st == 200 and not a3["followView"] and a3["criteria"]["location"] == "boston", "deleting the view keeps its filters as the automation's own")
        http(f"/api/automations/{fid}/delete", {})
        st, v = http("/api/views", {"name": "IT High+Medium", "filter": f, "sort": "found", "dir": "desc"})

        # Export plan and download.
        st, plan = http("/api/export/plan", {"source": "view", "viewId": v["id"], "columns": "table"})
        check(st == 200 and plan["fileName"].lower().startswith("jobscraper - it high+medium - ") and plan["fileName"].endswith(".csv"), f"file name: {plan.get('fileName')}")
        spec = json.dumps({"source": "view", "viewId": v["id"], "columns": "table"})
        req = urllib.request.Request(BASE + "/api/export?spec=" + urllib.request.quote(spec))
        with urllib.request.urlopen(req, timeout=120) as r:
            raw = r.read()
            disp = r.headers.get("Content-Disposition", "")
        check(raw.startswith(b"\xef\xbb\xbf"), "UTF-8 byte-order mark")
        rows = list(csv.reader(raw[3:].decode("utf-8").splitlines()))
        check(rows[0][:4] == ["ShortList", "Status", "Title", "Company"], f"table columns: {rows[0][:4]}")
        check(len(rows) - 1 == plan["count"], f"rows {len(rows) - 1} = count {plan['count']}")
        check("attachment" in disp and "high+medium" in disp.lower(), "download file name header")

        st, plan_all = http("/api/export/plan", {"source": "all", "columns": "all"})
        t0 = time.time()
        with urllib.request.urlopen(BASE + "/api/export?spec=" + urllib.request.quote(json.dumps({"source": "all", "columns": "all"})), timeout=300) as r:
            raw = r.read()
        rows = list(csv.reader(raw[3:].decode("utf-8").splitlines()))
        check(len(rows) - 1 == plan_all["count"], f"all jobs: {len(rows) - 1:,} rows in {time.time() - t0:.1f} s, {len(raw) / 1e6:.1f} MB, {len(rows[0])} columns")
        formulas = [c for row in rows[1:] for c in row if c[:1] in ("=", "@") or (c[:1] in "+-" and len(c) > 1 and not re.match(r"^[-+]?[0-9.]+$", c))]
        check(not formulas, f"no cell starts like a formula ({formulas[:2]})")

        st, picked = http("/api/export/plan", {"source": "custom", "filter": {"starred": "yes"}, "columns": ["Title", "Url", "nonsense"]})
        check(st == 200 and picked["columns"] == ["Title", "Url"] and picked["count"] >= 1, f"picked columns {picked.get('columns')}, starred {picked.get('count')}")

        # Scheduled export: jobs.csv rewritten from the database.
        st, sched = http("/api/export/settings")
        check(st == 200 and sched["enabled"], "scheduled export on by default")
        csv_path = os.path.join(out, "jobs.csv")
        before = os.path.getmtime(csv_path)
        st, sched = http("/api/export/settings", {"enabled": True})
        check(os.path.getmtime(csv_path) > before and sched["lastRows"] == plan_all["count"], f"jobs.csv rewritten ({sched.get('lastRows')} rows)")
        with open(csv_path, "rb") as fh:
            check(fh.read(3) == b"\xef\xbb\xbf", "jobs.csv has the byte-order mark")
        st, sched = http("/api/export/settings", {"enabled": False})
        check(not sched["enabled"], "scheduled export can be turned off")
        http("/api/export/settings", {"enabled": True})

        # Views: delete.
        st, r = http(f"/api/views/{v['id']}/delete", {})
        check(st == 200, "view deleted")
        http("/api/views", {"name": "Starred", "filter": {"starred": "yes", "matches": []}})
    finally:
        stop(p)
        stop(fakes)

    # CLI
    env = dict(os.environ, ANTHROPIC_API_KEY="x")
    r = subprocess.run([os.path.join(app, EXE), "export", "--view", "Starred", "--columns", "table"], cwd=app, env=env, capture_output=True, text=True)
    last = r.stdout.strip().splitlines()[-1] if r.stdout.strip() else r.stderr
    check(r.returncode == 0 and "written to" in last, f"CLI export: {last}")
    r = subprocess.run([os.path.join(app, EXE), "export", "--view", "Nope"], cwd=app, env=env, capture_output=True, text=True)
    check(r.returncode == 1 and "Starred" in r.stderr, "CLI export of an unknown view lists the saved ones")


def cmd_settings(scratch):
    """The Settings panel with dummy keys: precedence, write-only, the free key check, AI model choices, no leaks."""
    import hashlib
    sha = lambda k: hashlib.sha256(k.encode()).hexdigest()
    app = app_dir(scratch)
    out = os.path.join(app, "output")
    for name in os.listdir(out):
        if os.path.isfile(os.path.join(out, name)):
            os.remove(os.path.join(out, name))
    options = os.path.join(scratch, "ha-options.json")
    if os.path.exists(options):
        os.remove(options)
    env_key = "test-key-not-real"
    key1, key2, bad, ha_key = "sk-ant-test-dummy-key-0001xyz9", "sk-ant-test-dummy-key-0002abcd", "sk-ant-invalid-dummy-key-0000", "sk-ant-test-dummy-ha-key-7777"
    responses = []

    def call(path, body=None):
        st, r = http(path, body)
        responses.append(json.dumps(r) if not isinstance(r, bytes) else r.decode("utf-8", "replace"))
        return st, r

    def screen():
        st, r = call("/api/ai/run", {"kind": "titles", "redo": True})
        if st != 200:
            return None
        wait_for(lambda: http("/api/ai/task")[1].get("state") in ("done", "failed", "cancelled"), 60, "title run finished")
        return http("/received", base=FAKE)[1]["keys"]["messages"]

    fakes = start_fakes()
    p = start_app(scratch, sites="testsites", extra_args=[f"--HomeAssistant:OptionsFile={options}"])
    try:
        wait_for(lambda: http("/api/stats")[1].get("total", 0) >= 3, 60, "jobs to screen")
        st, s = call("/api/settings")
        check(st == 200 and s["apiKey"]["source"] == "environment" and not s["apiKey"]["saved"], f"without a saved key: {s['apiKey']['source']}")
        check(not s["homeAssistant"], "not in the Home Assistant app")

        st, r = call("/api/settings/api-key", {"key": "not-a-key"})
        check(st == 400 and "not-a-key" not in json.dumps(r), f"a malformed key is refused without echoing it ({st})")
        st, s = call("/api/settings/api-key", {"key": key1})
        k = s["apiKey"]
        check(st == 200 and k["saved"] and k["last4"] == "xyz9" and k["source"] == "settings", f"saved: ...{k.get('last4')}, source {k.get('source')}")

        st, r = call("/api/settings/api-key/check", {})
        keys = http("/received", base=FAKE)[1]["keys"]
        check(st == 200 and r["ok"] and r["models"] == 3 and keys["models"] == sha(key1), f"check (free, Models API) with the saved key: {r.get('message')}")
        st, r = call("/api/settings/api-key/check", {"key": bad})
        check(st == 200 and not r["ok"] and "rejected" in r["message"], f"a rejected key: {r.get('message')}")
        calls_before = http("/received", base=FAKE)[1]["calls"]["claude"]
        check(calls_before == 0, "checking a key sends no Messages request")

        check(screen() == sha(key1), "the AI request used the saved key")
        call("/api/settings/api-key", {"key": key2})
        check(screen() == sha(key2), "a replaced key is used by the next request, without a restart")

        json.dump({"anthropic_api_key": ha_key, "log_level": "info"}, open(options, "w"))
        st, s = call("/api/settings")
        check(s["apiKey"]["source"] == "settings" and s["apiKey"]["homeAssistantOption"], "a saved key wins over the Home Assistant option")
        st, s = call("/api/settings/api-key/remove", {})
        check(not s["apiKey"]["saved"] and s["apiKey"]["source"] == "homeassistant", f"after removing: {s['apiKey']['source']}")
        check(screen() == sha(ha_key), "the Home Assistant option's key is used next")
        os.remove(options)
        st, s = call("/api/settings")
        check(s["apiKey"]["source"] == "environment", "then the environment variable")
        check(screen() == sha(env_key), "the environment's key is used last")

        # AI models
        st, s = call("/api/settings/ai", {"titleModel": "claude-sonnet-5-5", "titleEffort": "medium", "model": "claude-opus-5-5",
                                          "analysisEffort": "high", "autoScreenDailyLimitUsd": 1.25})
        check(st == 200 and s["ai"]["titleModel"] == "claude-sonnet-5-5" and s["ai"]["autoScreenDailyLimitUsd"] == 1.25, "AI settings saved")
        st, plan = call("/api/ai/plan", {"kind": "titles", "redo": True})
        check(plan.get("model") == "claude-sonnet-5-5" and plan.get("effort") == "medium", f"the next run uses them: {plan.get('model')} / {plan.get('effort')}")
        st, auto = call("/api/automation")
        check(auto["screening"]["dailyLimitUsd"] == 1.25, "the daily limit applies to automatic screening")
        st, r = call("/api/settings/ai", {"titleModel": "gpt-4"})
        check(st == 400, "a model that isn't Claude is refused")
        st, s = call("/api/settings/ai", {"titleModel": s["defaults"]["titleModel"], "titleEffort": s["defaults"]["titleEffort"],
                                          "model": s["defaults"]["model"], "analysisEffort": s["defaults"]["analysisEffort"],
                                          "autoScreenDailyLimitUsd": s["defaults"]["autoScreenDailyLimitUsd"]})
        check(s["ai"] == s["defaults"], "back to the defaults")

        # The key never leaves: not in any response, the log, or exports.
        st, _ = call("/api/export/settings", {"enabled": True})
        with urllib.request.urlopen(BASE + "/api/export?spec=" + urllib.request.quote(json.dumps({"source": "all"})), timeout=60) as r:
            responses.append(r.read().decode("utf-8", "replace"))
        for page in ["/", "/app.js", "/api/scraper", "/api/stats", "/api/automation", "/api/ai/profile", "/api/ai/task"]:
            st, body = http(page)
            responses.append(body.decode("utf-8", "replace") if isinstance(body, bytes) else json.dumps(body))
    finally:
        stop(p)
        stop(fakes)
    log = open(os.path.join(scratch, "app.log"), encoding="utf-8", errors="replace").read()
    csv_text = open(os.path.join(out, "jobs.csv"), encoding="utf-8-sig").read() if os.path.exists(os.path.join(out, "jobs.csv")) else ""
    for key in (key1, key2, ha_key, bad):
        check(all(key not in r for r in responses), f"key ...{key[-4:]} in no API response")
        check(key not in log and key not in csv_text, f"key ...{key[-4:]} not in the log or jobs.csv")


def cmd_ha(scratch):
    """The Home Assistant app's code paths on this PC: ingress mode behind the simulated proxy, /data and /config folders,
    the options file, built-in notifications and sensors (fake Core API), the one-time import. See ha_check.py."""
    sys.path.insert(0, HERE)
    import ha_check
    app = app_dir(scratch)
    root = os.path.join(scratch, "ha")
    shutil.rmtree(root, ignore_errors=True)
    data, config = os.path.join(root, "data"), os.path.join(root, "config")
    ha_check.setup(data, config, FAKE)
    log_path = os.path.join(root, "app.log")
    proxy_port, core_port = 5097, 5096
    env = {k: v for k, v in os.environ.items() if k != "ANTHROPIC_API_KEY"}
    env.update({
        "Ui__Mode": "ingress", "Ui__IngressProxy": "127.0.0.1", "Ui__Url": BASE, "Scraper__TickSeconds": "5", "Scraper__MinIntervalMinutes": "1",
        "Scraper__Database": os.path.join(data, "jobscraper.db"), "Scraper__OutputCsv": os.path.join(data, "jobs.csv"),
        "Scraper__SitesDirectory": os.path.join(config, "base-sites"), "Scraper__ExtraSitesDirectory": os.path.join(config, "sites"),
        "Scraper__ExtraPresetsDirectory": os.path.join(config, "presets"),
        "Ai__ResumePath": os.path.join(data, "ai", "resume"), "Ai__ContextPath": os.path.join(data, "ai", "context"),
        "Ai__HistoryPath": os.path.join(data, "ai", "history"),
        "HomeAssistant__OptionsFile": os.path.join(data, "options.json"), "HomeAssistant__ImportFolders": os.path.join(config, "import"),
        "HomeAssistant__CoreApi": f"http://127.0.0.1:{core_port}/core/api", "SUPERVISOR_TOKEN": "test-supervisor-token",
        "ANTHROPIC_BASE_URL": FAKE, "DOTNET_ENVIRONMENT": "Production",
    })

    def start():
        log = open(log_path, "a", encoding="utf-8")
        return subprocess.Popen([os.path.join(app, EXE)], cwd=app, env=env, stdout=log, stderr=subprocess.STDOUT)

    fakes = start_fakes()
    sim = subprocess.Popen([sys.executable, os.path.join(HERE, "ingress_sim.py"), str(proxy_port), str(core_port), f"http://127.0.0.1:{APP_PORT}"],
                           stdout=subprocess.DEVNULL)
    try:
        cmd_ha_scenarios(start, proxy_port, core_port, data, config, log_path, ha_check)
    finally:
        stop(sim)
        stop(fakes)
    failures.extend(ha_check.failures)


def cmd_ha_scenarios(start, proxy_port, core_port, data, config, log_path, ha_check):
    p = start()
    proxy = f"http://127.0.0.1:{proxy_port}/api/hassio_ingress/Zk3pQx9tLm2Wv8sR"
    try:
        args = type("A", (), {"proxy": proxy, "core": f"http://127.0.0.1:{core_port}", "fakes": FAKE,
                              "direct": f"http://[::1]:{APP_PORT}", "data": data, "config": config, "log": log_path})()
        ha_check.run_checks(args)
        # For the second scenario: a key saved in this database must not travel with it.
        http("/api/settings/api-key", {"key": "sk-ant-test-dummy-saved-key-9999"}, base=proxy)
        http("/api/views", {"name": "Kept view", "filter": {"starred": "yes"}}, base=proxy)
        st, stats = http("/api/stats", base=proxy)
        total = stats.get("total")
    finally:
        stop(p)

    # Scenario 2: importing a jobscraper.db copied from the PC (with a -wal file and a saved key).
    os.makedirs(os.path.join(config, "import"), exist_ok=True)
    for suffix in ("", "-wal", "-shm"):
        if os.path.exists(os.path.join(data, "jobscraper.db" + suffix)):
            shutil.copy2(os.path.join(data, "jobscraper.db" + suffix), os.path.join(config, "import", "jobscraper.db" + suffix))
    p = start()
    try:
        ok = wait_for(lambda: http("/api/scraper", base=proxy)[0] == 200, 120, "app restarted")
        st, stats = http("/api/stats", base=proxy)
        check(stats.get("total", 0) >= total, f"database import: {stats.get('total')} jobs (had {total})")
        st, s = http("/api/settings", base=proxy)
        check(not s["apiKey"]["saved"] and s["apiKey"]["source"] == "homeassistant", "the key saved in the imported database was not imported")
        st, views = http("/api/views", base=proxy)
        check(any(v["name"] == "Kept view" for v in views), "saved views came along")
        check(len(glob.glob(os.path.join(data, "jobscraper.db.before-import-*"))) >= 1, "the database that was there is kept beside it")
        check(len(glob.glob(os.path.join(config, "import.imported-*"))) == 2, "the import folder was renamed again")
    finally:
        stop(p)

    # Scenario 3: a fresh /data/ai (no folder yet): uploading a resume from the page must work.
    shutil.rmtree(os.path.join(data, "ai"), ignore_errors=True)
    p = start()
    try:
        wait_for(lambda: http("/api/scraper", base=proxy)[0] == 200, 120, "app restarted")
        req = urllib.request.Request(proxy + "/api/profile/resume?name=" + urllib.request.quote("My Resume.md"), method="POST",
                                     data=b"# Sam Sample\nIT systems engineer.\n",
                                     headers={"X-JobScraper": "1", "Content-Type": "application/octet-stream"})
        try:
            with urllib.request.urlopen(req, timeout=60) as r:
                st, body = r.status, json.loads(r.read())
        except urllib.error.HTTPError as e:
            st, body = e.code, json.loads(e.read() or b"{}")
        check(st == 200 and os.path.exists(os.path.join(data, "ai", "resume.md")),
              f"uploading a resume when /data/ai doesn't exist yet ({st} {body.get('error') or body.get('message')})")
    finally:
        stop(p)

    # Scenario 4: a context put straight into the import folder (not in an ai/ subfolder) is imported.
    os.makedirs(os.path.join(config, "import"), exist_ok=True)
    open(os.path.join(config, "import", "context.md"), "w").write("# Loose context\nRemote only.\n")
    p = start()
    try:
        wait_for(lambda: http("/api/scraper", base=proxy)[0] == 200, 120, "app restarted")
        path = os.path.join(data, "ai", "context.md")
        check(os.path.exists(path) and "Loose context" in open(path).read(), "a context.md loose in the import folder was imported")
        st, prof = http("/api/profile", base=proxy)
        check(st == 200 and prof["resume"]["fileName"] == "resume.md" and prof["context"]["fileName"] == "context.md",
              "the Resume & context panel shows both")
    finally:
        stop(p)


def cmd_posting(scratch):
    """Analysis when the career site limits requests (HTTP 423), and with a pasted job description."""
    app = app_dir(scratch)
    out = os.path.join(app, "output")
    for name in os.listdir(out):
        if os.path.isfile(os.path.join(out, name)):
            os.remove(os.path.join(out, name))
    sites = os.path.join(app, "postingsites")
    os.makedirs(sites, exist_ok=True)
    json.dump({"name": "Fake Postings", "company": "Posting Pharma", "type": "json", "intervalMinutes": 60,
               "request": {"url": f"{FAKE}/site/jobs.json?posting=local"}, "items": "jobs",
               "fields": {"id": "id", "title": "title", "location": "location", "url": "url"}}, open(os.path.join(sites, "p.json"), "w"))
    fakes = start_fakes()
    p = start_app(scratch, sites="postingsites")

    def analyze(key, **extra):
        st, r = http("/api/ai/run", {"kind": "analyze", "keys": [key], "redo": True, **extra})
        if st != 200:
            return None, r
        wait_for(lambda: http("/api/ai/task")[1].get("state") in ("done", "failed"), 90, "analysis finished")
        return http("/api/ai/task")[1], None

    try:
        http("/api/companies/run", {"name": "Fake Postings"})  # new companies are placed in the schedule, not checked at once
        wait_for(lambda: http("/api/stats")[1].get("total", 0) >= 3, 60, "jobs scraped")
        st, r = http("/api/jobs?pageSize=5&match=&sort=title:asc")
        keys = [j["key"] for j in r["items"]]

        # The site refuses: retried (after the Retry-After it gives), then skipped without calling Claude.
        http("/block-postings?on=1", base=FAKE)
        before = http("/received", base=FAKE)[1]["calls"]
        task, err = analyze(keys[0])
        after = http("/received", base=FAKE)[1]["calls"]
        log = "\n".join(task.get("log", [])) if task else str(err)
        check(task and task["failed"] == 1 and "limiting requests" in log and "paste the description" in log,
              f"a site that keeps answering 423 fails the job with advice ({task and task['failed']} failed)")
        check(after["refused"] - before["refused"] == 4, f"the refusal was retried 3 times ({after['refused'] - before['refused']} requests)")
        check(after["analyses"] == before["analyses"], "Claude was not asked to analyze a posting it couldn't read")

        # The site answers again: the Analyze dialog gets the description as Markdown, the posting's own words.
        http("/block-postings?on=0", base=FAKE)
        before = http("/received", base=FAKE)[1]["calls"]
        st, desc = http("/api/posting?" + urllib.parse.urlencode({"key": keys[0]}))
        md = (desc or {}).get("markdown") or ""
        check(st == 200 and md.startswith("FETCHED POSTING") and "**validation lead**" in md and "## Responsibilities" in md
              and "- Lead **GxP** validation" in md and "$150,000 - $170,000 per year." in md,
              f"the description comes as Markdown with the posting's own words: {md[:80]!r}")
        check(not any(w in md for w in ("Sign in", "cookies", "Similar jobs", "Acme Careers", "(c) Acme")), "no page furniture in it")
        st, desc2 = http("/api/posting?" + urllib.parse.urlencode({"key": keys[0]}))
        mid = http("/received", base=FAKE)[1]["calls"]
        check(desc2.get("markdown") == md and mid["postings"] == before["postings"] + 1, "opened again, the saved copy is used (no new request to the site)")
        http("/api/posting?" + urllib.parse.urlencode({"key": keys[0], "refresh": "true"}))
        check(http("/received", base=FAKE)[1]["calls"]["postings"] == mid["postings"] + 1, "Read it again from the site asks the site")
        st, d = http("/api/job?key=" + urllib.request.quote(keys[0]))
        check(d.get("Description") == md, "the description is kept with the job")
        before = http("/received", base=FAKE)[1]["calls"]
        task, err = analyze(keys[0])
        got = http("/received", base=FAKE)[1]["calls"]
        check(task and task["state"] == "done" and task["failed"] == 0 and (got["last_posting"] or "").startswith("FETCHED POSTING")
              and got["postings"] == before["postings"], f"the saved description is analyzed, without asking the site again ({got['last_posting']!r})")

        # A pasted description is used instead of the site (even while it's blocked).
        http("/block-postings?on=1", base=FAKE)
        before = http("/received", base=FAKE)[1]["calls"]
        task, err = analyze(keys[1], postingText="PASTED DESCRIPTION: Senior validation lead, remote, $150,000 - $170,000.")
        got = http("/received", base=FAKE)[1]["calls"]
        check(task and task["state"] == "done" and (got["last_posting"] or "").startswith("PASTED DESCRIPTION")
              and got["postings"] == before["postings"], f"a pasted description is analyzed without asking the site ({got['last_posting']!r})")
        st, d = http("/api/job?key=" + urllib.request.quote(keys[1]))
        check(d.get("AnalyzedUtc") and d.get("Description", "").startswith("PASTED DESCRIPTION") and d.get("DescriptionSource") == "pasted",
              "the job with the pasted description is analyzed, and the pasted text is kept")
    finally:
        stop(p)
        stop(fakes)


def cmd_companies(scratch):
    """The Companies screen: the list and its problems, adding and changing companies, finding job boards (fake Claude)."""
    sites = os.path.join(scratch, "co-sites")
    shutil.rmtree(sites, ignore_errors=True)
    os.makedirs(sites)
    def site(name, path):
        return {"name": name, "company": name, "type": "json", "request": {"url": f"{FAKE}{path}"}, "items": "jobs",
                "fields": {"id": "id", "title": "title", "location": "location", "url": "url"}}
    json.dump(site("Fake Co", "/site/jobs.json"), open(os.path.join(sites, "fake.json"), "w"))
    json.dump(site("Empty Co", "/site/empty"), open(os.path.join(sites, "empty.json"), "w"))
    json.dump(site("Steady Co", "/site/steady"), open(os.path.join(sites, "steady.json"), "w"))
    json.dump(site("Down Co", "/site/broken"), open(os.path.join(sites, "down.json"), "w"))
    json.dump({"name": "Bad Preset Co", "preset": "nosuchpreset", "vars": {}}, open(os.path.join(sites, "badpreset.json"), "w"))
    open(os.path.join(sites, "broken.json"), "w").write("{ this is not json")
    fakes = start_fakes()
    p = start_app(scratch, sites=sites)
    try:
        def companies():
            return http("/api/companies")[1]
        def co(name):
            return next((c for c in companies()["companies"] if c["name"] == name), None)
        d = companies()
        names = {c["name"] for c in d["companies"]}
        check({"Fake Co", "Down Co", "Bad Preset Co"} <= names, f"site files listed ({sorted(names)})")
        check(any(f["file"] == "broken.json" for f in d["fileErrors"]), "an unreadable site file is reported")
        bad = co("Bad Preset Co")
        check(bad["error"] and "nosuchpreset" in bad["error"] and bad["worst"] == "error", f"a bad preset is a problem: {bad['error']}")
        check(any(x["name"] == "greenhouse" and x["needs"] == ["board"] for x in d["presets"]), "presets say which vars they need")
        wf = next(x for x in d["presets"] if x["name"] == "workday")
        check(sorted(wf["needs"]) == ["site", "tenant", "wd"] and wf["optional"] == ["search"], f"workday needs/optional: {wf['needs']} {wf['optional']}")

        # Runs are recorded: found jobs, or the error.
        for n in ("Fake Co", "Down Co"):
            http("/api/companies/run", {"name": n})
        ok = wait_for(lambda: (c := co("Fake Co")) and c["run"] and c["run"]["found"] > 0 and c, 60, "Fake Co checked")
        check(bool(ok) and ok["worst"] == "ok" and ok["jobs"]["jobs"] > 0, f"a working site: run and jobs recorded ({ok and ok['run']})")
        down = wait_for(lambda: (c := co("Down Co")) and c["run"] and c["run"]["failures"] > 0 and c, 60, "Down Co failed")
        check(bool(down) and down["worst"] == "error" and "500" in (down["run"]["error"] or ""), f"a failing site is reported: {down and down['run']['error']}")
        s = companies()["summary"]
        check(s["companies"] >= 3 and s["failing"] >= 2 and s["jobs"] > 0 and s["open"] > 0, f"summary: {s['companies']} companies, {s['failing']} failing, {s['jobs']} jobs")
        st, r = http("/api/companies/run", {"name": "Bad Preset Co"})
        check(st == 400, "a company with broken settings can't be run")

        # Dismissing a failure takes it off the red dot; companies turned off don't count at all.
        stt = http("/api/companies/status")[1]
        check("Down Co" in stt["failingNames"], f"Down Co counts as failing ({stt['failingNames']})")
        st, r = http("/api/companies/dismiss", {"names": ["Down Co"]})
        stt = http("/api/companies/status")[1]
        check(st == 200 and r["dismissed"] == 1 and "Down Co" not in stt["failingNames"] and co("Down Co")["worst"] == "dismissed",
              f"a dismissed failure no longer counts ({stt['failingNames']})")
        st, r = http("/api/companies/enable-many", {"names": ["Bad Preset Co", "Down Co"], "enabled": False})
        stt = http("/api/companies/status")[1]
        check(st == 200 and r["changed"] == 2 and stt["failing"] == 0 and companies()["summary"]["failing"] == 0,
              f"companies turned off together, and off ones don't roll up ({r}, {stt['failing']} failing)")
        st, r = http("/api/companies/enable-many", {"names": ["Bad Preset Co", "Down Co"], "enabled": True})
        check(st == 200 and co("Bad Preset Co")["enabled"] and co("Down Co")["enabled"], "and back on together")
        st, cs = http("/api/companies/status")
        check(st == 200 and cs["state"] == "error" and "Bad Preset Co" in cs["failingNames"] and "Down Co" not in cs["failingNames"] and cs["fileErrors"] == 1,
              f"the Companies button's dot: red while a company fails (Down Co's failure stays dismissed until it works) ({cs})")

        # The run log: a successful run lists the jobs it added and its steps; a failed run its error and what it tried.
        runs = http("/api/companies/runs?name=" + urllib.parse.quote("Fake Co"))[1]["runs"]
        check(len(runs) >= 1 and runs[0]["ok"] and runs[0]["found"] > 0, f"run log: Fake Co's run recorded ({runs[:1]})")
        st, d = http(f"/api/companies/runs/{runs[0]['id']}")
        check(st == 200 and len(d["jobs"]) == runs[0]["added"] and runs[0]["added"] > 0 and all(j["key"] and j["title"] for j in d["jobs"]),
              f"run log: the run's new jobs ({runs[0]['added']} added, {len(d.get('jobs', []))} shown)")
        check("GET " in (d["log"] or "") and "Done:" in d["log"], "run log: a successful run's steps")
        runs = http("/api/companies/runs?name=" + urllib.parse.quote("Down Co"))[1]["runs"]
        check(len(runs) >= 1 and not runs[0]["ok"] and "500" in (runs[0]["error"] or ""), f"run log: Down Co's failure recorded ({runs[:1]})")
        st, d = http(f"/api/companies/runs/{runs[0]['id']}")
        check(st == 200 and not d["jobs"] and "→ 500" in (d["log"] or "") and "try 2 of" in d["log"] and "Failed:" in d["log"],
              "run log: a failed run's requests, retries and error")
        st, d = http("/api/companies/runs/999999")
        check(st == 404, "run log: a run no longer kept")

        # Trying settings saves nothing.
        st, t = http("/api/companies/test", {"json": json.dumps(site("Anything", "/site/jobs.json"))})
        check(st == 200 and t["ok"] and t["jobs"] > 0 and t["sample"], f"trial scrape ({t.get('jobs')} jobs)")
        st, t = http("/api/companies/test", {"json": "{ nope"})
        check(st == 400, "trial refuses invalid JSON")
        check(co("Anything") is None, "a trial adds nothing")

        # Adding, renaming, duplicates, turning off, removing.
        added = site("Added Co", "/site/jobs.json")
        st, r = http("/api/companies", {"json": json.dumps(added)})
        check(st == 200 and r["saved"] == "Added Co", f"company added ({st} {r})")
        a = co("Added Co")
        check(a and a["source"] == "app" and a["runRequested"], "added here, and checked right away")
        got = wait_for(lambda: (c := co("Added Co")) and c["run"] and c,  60, "Added Co checked")
        check(bool(got) and got["run"]["found"] > 0, "the added company was checked")
        st, r = http("/api/companies", {"json": json.dumps(added)})
        check(st == 400 and "already" in r["error"], "no two companies with one name")
        st, r = http("/api/companies", {"name": "Added Co", "json": json.dumps({**added, "name": "Renamed Co"})})
        check(st == 400 and "can't change" in r["error"], "a company's name can't change")
        st, r = http("/api/companies", {"json": json.dumps({"name": "No Board Co", "preset": "greenhouse", "vars": {}})})
        check(st == 400 and "board" in r["error"], f"a preset's missing var is refused: {r.get('error')}")
        st, r = http("/api/companies/enable", {"name": "Fake Co", "enabled": False})
        f = co("Fake Co")
        check(st == 200 and not f["enabled"] and f["changedHere"] and f["source"] == "shipped" and f["nextRunUtc"] is None, "a file's company turned off here")
        st, r = http("/api/companies/remove", {"name": "Fake Co"})
        check(st == 200 and r["result"] == "reverted" and co("Fake Co")["enabled"], "undoing goes back to the file's settings")
        st, r = http("/api/companies/delete", {"name": "Added Co"})
        check(st == 200 and r["result"] == "removed" and co("Added Co") is None, "a company added here can be deleted")

        # A company from a site file can be deleted too (marked here) and restored.
        st, r = http("/api/companies/delete", {"name": "Fake Co"})
        d = companies()
        check(st == 200 and r["result"] == "deleted" and co("Fake Co") is None, f"a file's company can be deleted ({st} {r})")
        check(any(x["name"] == "Fake Co" and x["jobs"] > 0 for x in d["deleted"]) and not any(o["site"] == "Fake Co" for o in d["orphans"]),
              "it's listed as deleted, with its jobs kept")
        st, r = http("/api/companies/run", {"name": "Fake Co"})
        check(st == 400, "a deleted company isn't checked")
        st, r = http("/api/companies/restore", {"name": "Fake Co"})
        check(st == 200 and co("Fake Co") is not None and not companies()["deleted"], "and it can be restored")

        # A one-request listing that hasn't changed: the site's "not changed" (304) answer, and nothing re-read.
        http("/api/companies/run", {"name": "Steady Co"})
        wait_for(lambda: (x := co("Steady Co")) and x["run"] and x["run"]["found"] == 2, 60, "Steady Co checked")
        http("/api/companies/run", {"name": "Steady Co"})
        wait_for(lambda: len(http("/api/companies/runs?name=Steady%20Co")[1]["runs"]) >= 2, 60, "Steady Co checked again")
        runs = http("/api/companies/runs?name=Steady%20Co")[1]["runs"]
        latest = http(f"/api/companies/runs/{runs[0]['id']}")[1]
        calls = http("/received", base=FAKE)[1]["calls"]
        check(calls.get("steady304") == 1 and "not changed" in latest["log"], f"the second check got 'not changed' ({calls.get('steady')} requests, {calls.get('steady304')} answered 304)")
        sc = co("Steady Co")
        check(sc["run"]["found"] == 2 and sc["run"]["failures"] == 0 and sc["jobs"]["jobs"] == 2 and latest["run"]["added"] == 0,
              f"and kept its count, adding nothing ({sc['run']['found']} found, {latest['run']['added']} added)")

        # The check schedule: every company with its platform; moving a check, and spreading them out.
        st, sc = http("/api/schedule")
        names = {i["name"] for i in sc["items"]}
        check(st == 200 and {"Fake Co", "Empty Co", "Steady Co"} <= names and any(pl["platform"] == "127.0.0.1" for pl in sc["platforms"]),
              f"the schedule lists the companies by platform ({len(names)} companies)")
        import datetime as _dt
        at = (_dt.datetime.now(_dt.timezone.utc) + _dt.timedelta(hours=3)).replace(microsecond=0)
        st, mv = http("/api/schedule/move", {"name": "Empty Co", "at": at.isoformat()})
        moved = next(i for i in mv["state"]["items"] if i["name"] == "Empty Co")
        check(st == 200 and moved["nextUtc"].startswith(at.strftime("%Y-%m-%dT%H:%M")), f"a check can be moved ({moved['nextUtc']})")
        st, sp = http("/api/schedule/spread", {})
        check(st == 200 and len(sp["items"]) == len(sc["items"]), "spreading out keeps every company")

        # No jobs posted is its own status: not a problem, not in the roll-up.
        http("/api/companies/run", {"name": "Empty Co"})
        e = wait_for(lambda: (c := co("Empty Co")) and c["run"] and c, 60, "Empty Co checked")
        check(bool(e) and e["worst"] == "nojobs", f"a company with no jobs posted has its own status ({e and e['worst']})")
        st = http("/api/companies/status")[1]
        check(st["noJobs"] >= 1 and "Empty Co" not in st["failingNames"], f"the roll-up doesn't count it as a problem ({st['state']}, noJobs {st['noJobs']})")
        check(companies()["summary"]["noJobs"] >= 1, "the summary counts it apart")
        orphans = companies()["orphans"]
        check(any(o["site"] == "Added Co" and o["jobs"] > 0 for o in orphans), "its jobs stay, listed as no longer set up")

        # Finding the job board: a board URL, a careers page, and with (fake) AI.
        st, r = http("/api/companies/find", {"company": "Stripe", "url": "https://boards.greenhouse.io/stripe"})
        check(st == 200 and r["candidates"][0]["preset"] == "greenhouse" and r["candidates"][0]["vars"] == {"board": "stripe"}, "a board URL is recognized")
        st, r = http("/api/companies/find", {"company": "Acme", "url": f"{FAKE}/careers/acme"})
        check(st == 200 and any(c["vars"].get("board") == "acmefake" and c["source"] == "page" for c in r["candidates"]),
              f"a careers page's job board link is found ({[c['vars'] for c in r['candidates']]})")
        st, r = http("/api/companies/find-ai", {"company": "Globex"})
        calls = http("/received", base=FAKE)[1]["calls"]
        check(st == 200 and any(c["vars"].get("board") == "globexfake" and c["source"] == "ai" for c in r["candidates"]),
              f"AI lookup leads to the board ({st} {r if st != 200 else [c['vars'] for c in r['candidates']]})")
        check(calls.get("company_lookups") == 1 and calls.get("lookup_tools") == ["web_fetch_20260318", "web_search_20260318"],
              f"one Claude request, with web search and fetch ({calls.get('lookup_tools')})")
        check(st == 200 and r["costUsd"] and r["costUsd"] > 0.02, f"cost includes the searches ({r.get('costUsd')})")
    finally:
        stop(p)
        stop(fakes)


def cmd_botcheck(scratch):
    """A platform's bot check: not retried, the platform is paused (also after a restart), others carry on; quick checks."""
    sites = os.path.join(scratch, "cf-sites")
    shutil.rmtree(sites, ignore_errors=True)
    os.makedirs(sites)
    def site(name, url, **extra):
        return {"name": name, "company": name, "type": "json", "request": {"url": url}, "items": "jobs",
                "fields": {"id": "id", "title": "title", "location": "location", "url": "url"}, **extra}
    json.dump(site("Wall A", f"{FAKE}/cf/a"), open(os.path.join(sites, "a.json"), "w"))
    json.dump(site("Wall B", f"{FAKE}/site/jobs.json"), open(os.path.join(sites, "b.json"), "w"))  # same platform (host) as Wall A
    json.dump(site("Quick Co", f"http://localhost:{FAKE_PORT}/site/jobs.json?page=${{page}}",
                   pagination={"pageSize": 20, "maxPages": 5, "quickPages": 1, "fullEveryHours": 24}), open(os.path.join(sites, "q.json"), "w"))
    fakes = start_fakes()
    p = start_app(scratch, sites=sites)
    try:
        def co(name):
            return next(c for c in http("/api/companies")[1]["companies"] if c["name"] == name)
        def log_of(name, i=0):
            runs = http("/api/companies/runs?name=" + urllib.parse.quote(name))[1]["runs"]
            return http(f"/api/companies/runs/{runs[i]['id']}")[1]["log"] if len(runs) > i else ""
        http("/api/companies/run", {"name": "Wall A"})
        a = wait_for(lambda: (c := co("Wall A")) and (c["run"] or {}).get("failures") and c, 60, "Wall A checked")
        calls = http("/received", base=FAKE)[1]["calls"]
        check(calls.get("cf") == 1, f"the bot check was not retried ({calls.get('cf')} requests)")
        check(bool(a) and a["worst"] == "paused", f"the company shows as paused, not failing ({a and a['worst']})")
        check("bot check" in log_of("Wall A"), "its run log says the bot check stopped it")
        d = http("/api/companies")[1]["summary"]
        pz = [x for x in d["pauses"] if x["platform"] == "127.0.0.1"]
        check(len(pz) == 1 and pz[0]["botCheck"] and pz[0]["companies"] == 2, f"the platform is paused with both its companies ({pz})")
        st = http("/api/companies/status")[1]
        check(st["state"] == "warn" and st["paused"] == 2 and st["failing"] == 0, f"the status dot is yellow, not red ({st['state']}, {st['paused']} paused)")

        http("/api/companies/run", {"name": "Wall B"})
        time.sleep(12)
        b = co("Wall B")
        check(b["run"] is None, "the other company on the platform wasn't requested")
        check(b["worst"] == "paused" and b["nextRunUtc"] and b["nextRunUtc"] > pz[0]["untilUtc"][:19], f"and is scheduled after the pause ({b['nextRunUtc']})")

        # Another platform carries on, and its routine checks are quick ones after the first full read.
        http("/api/companies/run", {"name": "Quick Co"})  # new companies are placed in the schedule, not checked at once
        q = wait_for(lambda: (c := co("Quick Co")) and c["run"] and c["run"]["found"] > 0 and c, 60, "Quick Co checked")
        check(bool(q) and q["worst"] in ("ok", "info"), f"a different platform is checked as usual ({q and q['worst']}: {q and q['issues']})")
        check("Quick check" not in log_of("Quick Co"), "its first check reads the whole list")
        http("/api/companies/run", {"name": "Quick Co"})
        wait_for(lambda: len(http("/api/companies/runs?name=Quick%20Co")[1]["runs"]) >= 2, 60, "Quick Co checked again")
        check("Quick check" in log_of("Quick Co"), "the next one is a quick check of its first pages")
        q2 = co("Quick Co")
        check(not any("page limit" in i["text"] for i in q2["issues"]), "a quick check isn't reported as stopping at the page limit")
    finally:
        stop(p)
    # The pause survives a restart: nothing is sent to the platform before it ends.
    p = start_app(scratch, sites=sites)
    try:
        http("/api/companies/run", {"name": "Wall A"})
        time.sleep(10)
        d = http("/api/companies")[1]["summary"]
        check(any(x["platform"] == "127.0.0.1" for x in d["pauses"]), "the pause is still there after a restart")
        check(http("/received", base=FAKE)[1]["calls"].get("cf") == 1, "and nothing was sent to the platform")
    finally:
        stop(p)
        stop(fakes)
        # Every fake site is on 127.0.0.1: forget the pause, so later commands on this scratch copy can reach them.
        db = sqlite3.connect(os.path.join(app_dir(scratch), "output", "jobscraper.db"))
        db.execute("DELETE FROM settings WHERE key = 'platform_pauses'")
        db.commit()
        db.close()


def cmd_diagnose(scratch):
    """Diagnose and add: a careers page with no job platform, read through settings (fake) Claude writes; added when clear."""
    sites = os.path.join(scratch, "diag-sites")
    shutil.rmtree(sites, ignore_errors=True)
    os.makedirs(sites)
    fakes = start_fakes()
    p = start_app(scratch, sites=sites)
    try:
        st, r = http("/api/companies/diagnose", {"url": f"{FAKE}/careers-hub/acme", "useAi": True, "add": True})
        check(st == 200 and r["outcome"] == "added" and r["added"] == "Acme Bio", f"added, named from the page ({st} {r.get('outcome')} {r.get('added')} {r.get('verdict') or r})")
        check(r.get("builder") == "HubSpot" and any("No known job platform" in s for s in r["steps"]), f"the steps say what was found ({r.get('steps')})")
        check(any("list of 2 entries" in n for n in r["notes"]), f"the notes mention the list in the page's code ({r.get('notes')})")
        c = r["candidates"][0] if r.get("candidates") else {}
        check(c.get("source") == "ai-template" and c["trial"]["ok"] and c["trial"]["jobs"] == 2, f"Claude's settings were tried: {c.get('trial')}")
        check(r.get("aiCostUsd") and r["aiCostUsd"] > 0, "the cost is shown")
        co = next((x for x in http("/api/companies")[1]["companies"] if x["name"] == "Acme Bio"), None)
        check(co is not None and co["source"] == "app" and co["runRequested"], "the company is set up and checked right away")
        got = wait_for(lambda: (x := next((y for y in http("/api/companies")[1]["companies"] if y["name"] == "Acme Bio"), None)) and x["run"] and x, 60, "Acme Bio checked")
        check(bool(got) and got["run"]["found"] == 2, "its check finds the jobs")

        st, r = http("/api/companies/diagnose", {"url": f"{FAKE}/careers-hub/acme", "useAi": True, "add": True})
        check(st == 200 and r["outcome"] == "exists" and not r["added"] and r["candidates"][0]["alreadyAs"] == "Acme Bio", f"not added twice ({r.get('outcome')}: {r.get('verdict')})")

        st, r = http("/api/companies/diagnose", {"url": f"{FAKE}/careers-hub/empty", "useAi": True, "add": True})
        check(st == 200 and r["outcome"] == "choose" and not r["added"] and r["candidates"][0]["trial"]["ok"] and r["candidates"][0]["trial"]["jobs"] == 0,
              f"a list with no jobs isn't added without asking ({r.get('outcome')}: {r.get('verdict')})")

        before = http("/received", base=FAKE)[1]["calls"]["templates"]
        st, r = http("/api/companies/diagnose", {"url": f"{FAKE}/careers-hub/globex", "useAi": False, "add": True})
        check(st == 200 and r["outcome"] == "none" and any("turned off" in s for s in r["steps"])
              and http("/received", base=FAKE)[1]["calls"]["templates"] == before, f"without AI, Claude isn't asked ({r.get('outcome')})")
        st, r = http("/api/companies/diagnose", {"url": "not a url at all", "add": True})
        check(st in (200, 400), "a bad address doesn't break it")
        st, r = http("/api/companies/diagnose", {"url": f"{FAKE}/nothing-here", "add": True})
        check(st == 200 and r["outcome"] == "none" and any("Couldn't read" in s for s in r["steps"]), f"a page that can't be read is reported ({r.get('steps')})")
        http("/api/companies/delete", {"name": "Acme Bio"})  # leave the scratch copy as it was for later commands
    finally:
        stop(p)
        stop(fakes)


def cmd_adzuna(scratch):
    """Adzuna: the key (Settings, never shown or logged), searches as one company, and no duplicates across sources."""
    sites = os.path.join(scratch, "az-sites")
    shutil.rmtree(sites, ignore_errors=True)
    os.makedirs(sites)
    def site(name, path):
        return {"name": name, "company": name, "type": "json", "request": {"url": f"{FAKE}{path}"}, "items": "jobs",
                "fields": {"id": "id", "title": "title", "location": "location", "url": "url"}}
    # Its own site name (other commands use "Fake Co" on the same scratch copy), the company name the duplicate check uses.
    json.dump({**site("Az Fake Co", "/site/jobs.json"), "company": "Fake Co"}, open(os.path.join(sites, "fake.json"), "w"))
    fakes = start_fakes()
    p = start_app(scratch, sites=sites, extra_args=(f"--Adzuna:BaseUrl={FAKE}",))
    try:
        def co(name):
            return next((c for c in http("/api/companies")[1]["companies"] if c["name"] == name), None)
        wait_for(lambda: http("/api/companies/run", {"name": "Az Fake Co"}) and (c := co("Az Fake Co")) and c["run"] and c["run"]["found"] > 0, 60, "Fake Co checked")

        st, r = http("/api/settings/adzuna/key/check", {"appId": "test-adzuna-id", "appKey": "wrong"})
        check(st == 200 and not r["ok"] and "didn't accept" in r["message"], f"a wrong key is reported ({r})")
        st, r = http("/api/settings/adzuna/key/check", {"appId": "test-adzuna-id", "appKey": "test-adzuna-key"})
        check(st == 200 and r["ok"], f"the right key checks out ({r})")
        st, r = http("/api/settings/adzuna/key", {"appId": "test-adzuna-id", "appKey": "test-adzuna-key"})
        check(st == 200 and r["key"]["source"] == "Settings" and r["key"]["keyLast4"] == "-key" and "test-adzuna-key" not in json.dumps(r),
              f"the key is saved, and only its last 4 characters come back ({r['key']})")
        st, r = http("/api/settings/adzuna/searches", {"country": "us", "days": 30, "searches": [{"what": "quality", "where": "", "distance": None}, {"what": "test"}]})
        check(st == 200 and r["searches"]["exists"] and len(r["searches"]["searches"]) == 2, f"searches saved ({st} {r if st != 200 else ''})")
        a = co("Adzuna")
        check(a is not None and a["preset"] == "adzuna" and a["source"] == "app", "the searches are the company Adzuna")
        check("test-adzuna-key" not in (a or {}).get("json", ""), "the key isn't in its settings")

        got = wait_for(lambda: (c := co("Adzuna")) and c["run"] and c["run"].get("found") is not None and c, 60, "Adzuna checked")
        calls = http("/received", base=FAKE)[1]["calls"]
        check(calls.get("adzuna_keys") == ["test-adzuna-id", "test-adzuna-key"], "requests carry the app ID and key")
        runs = http("/api/companies/runs?name=Adzuna")[1]["runs"]
        log = http(f"/api/companies/runs/{runs[0]['id']}")[1]["log"]
        check("test-adzuna-key" not in log and "app_key" not in log, "the key never appears in the run log")
        jobs = http("/api/jobs?site=Adzuna&match=&pageSize=50")[1]["items"]
        titles = sorted((j["title"], j["company"]) for j in jobs)
        check(titles == [("Lab Technician", "Globex"), ("Quality Engineer", "Initech"), ("Test Job", "Anyco")],
              f"no duplicates: Fake Co's own job and the second copy of Globex's are left out, highlights removed ({titles})")
        check("already in the list from another site" in log, "the run log says why some weren't added")

        # Employers found through Adzuna get pages of their own; the source filter tells them apart.
        emps = {e["name"]: e for e in http("/api/companies")[1]["employers"]}
        check({"Globex", "Initech", "Anyco"} <= set(emps) and "Fake Co" not in emps and emps["Initech"]["via"] == "Adzuna",
              f"employers found through Adzuna are listed, companies set up aren't ({sorted(emps)})")
        st, det = http("/api/companies/employer?name=Initech")
        check(st == 200 and det["summary"]["jobs"] == 1 and det["jobs"][0]["title"] == "Quality Engineer", "an employer's page has its jobs")
        st, r = http("/api/companies/employer/careers", {"name": "Anyco", "careersUrl": "https://anyco.example/careers"})
        check(st == 200 and http("/api/companies/employer?name=Anyco")[1]["summary"]["careersUrl"] == "https://anyco.example/careers", "its careers page can be set")
        st, r = http("/api/companies/employer/find-ai", {"name": "Initech"})
        check(st == 200 and r["careersUrl"] and "/careers/initech" in r["careersUrl"] and any(c["vars"].get("board") == "initechfake" for c in r["candidates"]),
              f"Claude finds its careers page and job board ({st} {r.get('careersUrl') if st == 200 else r})")
        check(http("/api/companies/employer?name=Initech")[1]["summary"]["careersUrl"] == r.get("careersUrl"), "and the careers page is kept")
        f_search = urllib.parse.quote(json.dumps({"matches": [], "source": "search"}))
        f_direct = urllib.parse.quote(json.dumps({"matches": [], "source": "direct"}))
        via = http(f"/api/jobs?pageSize=200&filter={f_search}")[1]["items"]
        direct = http(f"/api/jobs?pageSize=200&filter={f_direct}")[1]["items"]
        check(via and all(j["via"] == "Adzuna" for j in via) and direct and all(j["via"] == "" for j in direct),
              f"the source filter: {len(via)} through Adzuna, {len(direct)} from company sites")

        # Globex's own site lists the job Adzuna found first: its copy replaces Adzuna's, keeping the mark on it.
        lab = next(j for j in jobs if j["title"] == "Lab Technician")
        st, r = http("/api/status", {"keys": [lab["key"]], "status": "applied"})
        check(st == 200, f"marked Adzuna's copy applied ({st})")
        json.dump(site("Globex", "/site/globex"), open(os.path.join(sites, "globex.json"), "w"))
        g = wait_for(lambda: http("/api/companies/run", {"name": "Globex"}) and (c := co("Globex")) and c["run"] and c, 60, "Globex checked")
        jobs = http("/api/jobs?match=&pageSize=200&q=" + urllib.parse.quote("Lab Technician"))[1]["items"]
        labs = [(j["site"], j.get("status")) for j in jobs if j["title"] == "Lab Technician" and j["company"].startswith("Globex")]
        check(labs == [("Globex", "applied")], f"one Globex Lab Technician, now Globex's own, still marked applied ({labs})")
        check("Globex" not in {e["name"] for e in http("/api/companies")[1]["employers"]}, "Globex, now set up, leaves the employers found through Adzuna")
        # Leave the scratch copy as it was for later commands (the fake Adzuna is on the same host as their fake sites).
        http("/api/companies/delete", {"name": "Adzuna"})
        http("/api/settings/adzuna/key/remove", {})
    finally:
        stop(p)
        stop(fakes)


if __name__ == "__main__":
    what, scratch = sys.argv[1], os.path.abspath(sys.argv[2])
    os.makedirs(scratch, exist_ok=True)
    if what == "prepare":
        prepare(scratch, sys.argv[3] if len(sys.argv) > 3 else None)
    elif what == "import":
        cmd_import(scratch)
    elif what == "flow":
        cmd_flow(scratch)
    elif what == "export":
        cmd_export(scratch)
    elif what == "settings":
        cmd_settings(scratch)
    elif what == "ha":
        cmd_ha(scratch)
    elif what == "posting":
        cmd_posting(scratch)
    elif what == "companies":
        cmd_companies(scratch)
    elif what == "botcheck":
        cmd_botcheck(scratch)
    elif what == "diagnose":
        cmd_diagnose(scratch)
    elif what == "adzuna":
        cmd_adzuna(scratch)
    print("FAILED: " + "; ".join(failures) if failures else "all checks passed")
    sys.exit(1 if failures else 0)
