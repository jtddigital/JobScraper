"""Checks a running JobScraper Home Assistant app from the outside (locally, or its Docker container in CI), through the
simulated ingress proxy (ingress_sim.py), with the fakes (fakes.py) and only synthetic data and dummy keys.

    python ha_check.py setup DATA CONFIG FAKES_URL        write options.json, site templates and an import folder
    python ha_check.py check --proxy URL --core URL --fakes URL --direct URL --data DATA --config CONFIG [--log FILE]
"""
import argparse
from datetime import datetime, timedelta, timezone
import csv
import glob
import hashlib
import io
import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

HA_KEY = "sk-ant-test-dummy-ha-option-key-4242"
IMPORTED_JOBS = 25
failures = []


def check(cond, label):
    print(("  ok    " if cond else "  FAIL  ") + label, flush=True)
    if not cond:
        failures.append(label)


def http(url, body=None, headers=None, method=None, raw=False):
    h = {"Content-Type": "application/json"}
    h.update(headers or {})
    req = urllib.request.Request(url, data=None if body is None else json.dumps(body).encode(), headers=h, method=method)
    try:
        with urllib.request.urlopen(req, timeout=120) as r:
            data = r.read()
            return r.status, data if raw else (json.loads(data) if data and "json" in (r.headers.get("Content-Type") or "") else data)
    except urllib.error.HTTPError as e:
        data = e.read()
        try:
            return e.code, json.loads(data)
        except Exception:
            return e.code, data
    except (urllib.error.URLError, ConnectionError, TimeoutError) as e:
        return 0, str(e)


def wait_for(fn, timeout, interval=2):
    end = time.time() + timeout
    while time.time() < end:
        v = fn()
        if v:
            return v
        time.sleep(interval)
    return None


def setup(data, config, fakes):
    """The app's /data (options.json) and /config (own sites, an import folder with synthetic CSV-version data)."""
    for d in (data, config):
        os.makedirs(d, exist_ok=True)
    json.dump({"anthropic_api_key": HA_KEY, "log_level": "debug"}, open(os.path.join(data, "options.json"), "w"))
    site = {"name": "Fake Careers", "company": "Fake Pharma", "type": "json", "intervalMinutes": 1, "items": "jobs",
            "fields": {"id": "id", "title": "title", "location": "location", "url": "url"}}
    # The shipped sites (here a stand-in) have a "Fake Careers" that doesn't work; the one in /config/sites replaces it.
    os.makedirs(os.path.join(config, "base-sites"), exist_ok=True)
    json.dump({**site, "request": {"url": "http://127.0.0.1:9/nothing-here"}}, open(os.path.join(config, "base-sites", "fake.json"), "w"))
    os.makedirs(os.path.join(config, "sites"), exist_ok=True)
    # A posting date written the British way (day first, a day over 12) needs the en-GB culture: checks ICU works on Linux.
    today = datetime.now(timezone.utc).date()  # the app counts days in UTC
    posted = today - timedelta(days=1)
    while posted.day <= 12:
        posted -= timedelta(days=1)
    json.dump({**site, "request": {"url": f"{fakes}/site/jobs.json"},
               "fields": {**site["fields"], "posted": {"const": posted.strftime("%d/%m/%Y")}}},
              open(os.path.join(config, "sites", "fake.json"), "w"))
    json.dump({"postedDaysAgo": (today - posted).days}, open(os.path.join(config, "expected.json"), "w"))
    out = os.path.join(config, "import", "output")
    os.makedirs(os.path.join(out, "ai"), exist_ok=True)
    with open(os.path.join(out, "jobs.csv"), "w", encoding="utf-8-sig", newline="") as f:
        w = csv.writer(f)
        w.writerow(["FirstSeenUtc", "Site", "JobId", "Title", "Company", "Location", "Department", "Url", "DaysSincePosted", "RemovedUtc",
                    "ShortList", "TitleMatch", "TitleReason", "MyNotes"])
        for i in range(IMPORTED_JOBS):
            w.writerow(["2026-12-01T10:00:00Z", "Old Pharma", f"old-{i}", f"Imported Job {i}", "Old Pharma", "Boston, MA", "", f"https://old.example/{i}",
                        str(i % 9), "", "x" if i < 3 else "", "High" if i < 5 else "", "", "note" if i == 0 else ""])
    json.dump({"autoScreen": False, "webhook": {"enabled": False, "service": "webhook", "url": f"{fakes}/hook/imported"}},
              open(os.path.join(out, "settings.json"), "w"))
    ai = os.path.join(config, "import", "ai")
    os.makedirs(os.path.join(ai, "history", "resume"), exist_ok=True)
    open(os.path.join(ai, "resume.md"), "w").write("# Sam Sample\nIT systems engineer, GxP validation, Veeva Vault.\n")
    open(os.path.join(ai, "context.md"), "w").write("# What I'm looking for\nLab IT, remote or Boston.\n")
    print("setup done")


def run_checks(a):
    proxy, core, fakes = a.proxy.rstrip("/"), a.core.rstrip("/"), a.fakes.rstrip("/")
    page = "X-JobScraper"

    def api(path, body=None, headers=None):
        h = {page: "1"} if body is not None else {}
        h.update(headers or {})
        return http(f"{proxy}/{path}", body, h)

    ok = wait_for(lambda: http(f"{proxy}/api/scraper")[0] == 200, 180)
    check(bool(ok), "the app answers through the ingress proxy")
    if not ok:
        return

    # The page works under the prefix: relative URLs only.
    st, html = http(f"{proxy}/", raw=True)
    html = html.decode() if isinstance(html, bytes) else str(html)
    check(st == 200 and 'href="app.css"' in html and 'src="app.js"' in html, "the page loads under the ingress prefix")
    st, js = http(f"{proxy}/app.js", raw=True)
    js = js.decode() if isinstance(js, bytes) else ""
    check(st == 200 and '"/api' not in js and "`/api" not in js and "'/api" not in js, "app.js uses only relative API URLs")
    st, _ = http(f"{proxy}/app.css", raw=True)
    check(st == 200, "app.css loads")

    # Only the ingress proxy may connect; changes still need the page's header.
    st, body = http(f"{a.direct.rstrip('/')}/api/stats")
    check(st in (403, 0), f"a direct connection (not from the proxy) is refused ({st})")
    st, r = api("api/shortlist", {"keys": ["x"], "on": True}, headers={page: "0"})
    check(st == 403, f"a change without the page's header is refused ({st})")

    # One-time import from /config/import.
    renamed = glob.glob(os.path.join(a.config, "import.imported-*"))
    check(not os.path.exists(os.path.join(a.config, "import")) and len(renamed) == 1, f"the import folder was renamed ({[os.path.basename(x) for x in renamed]})")
    st, stats = api("api/stats")
    check(st == 200 and stats.get("total", 0) >= IMPORTED_JOBS, f"imported jobs are there ({stats.get('total') if isinstance(stats, dict) else stats})")
    st, r = api("api/jobs?" + urllib.parse.urlencode({"filter": json.dumps({"company": "Old Pharma", "starred": "yes", "matches": []})}))
    check(st == 200 and r["total"] == 3, f"stars came along ({r.get('total') if isinstance(r, dict) else r})")
    check(os.path.exists(os.path.join(a.data, "ai", "resume.md")) and os.path.exists(os.path.join(a.data, "ai", "context.md")),
          "resume and context were imported into /data/ai")
    check(os.path.exists(os.path.join(a.data, "jobscraper.db")), "the database is in /data")
    st, auto = api("api/automation")
    check(st == 200 and auto["automations"] and auto["automations"][0]["automation"]["name"] == "Home Assistant", "the imported automation is there")

    # Settings: the key from the app's options; the built-in notifications are offered.
    st, s = api("api/settings")
    check(st == 200 and s["apiKey"]["source"] == "homeassistant" and s["homeAssistant"] and s["hassNotify"],
          f"key from the app's options; HA notifications offered ({s['apiKey']['source'] if isinstance(s, dict) else s})")
    check(HA_KEY not in json.dumps(s), "the options' key is not sent to the page")

    # Own site template replaces the shipped one.
    got = wait_for(lambda: api("api/jobs?" + urllib.parse.urlencode({"filter": json.dumps({"company": "Fake Pharma", "matches": []})}))[1].get("total", 0) >= 3, 120)
    check(bool(got), "the site template in /config/sites replaced the shipped one and was scraped")
    expected = json.load(open(os.path.join(a.config, "expected.json")))["postedDaysAgo"]
    st, r = api("api/jobs?" + urllib.parse.urlencode({"filter": json.dumps({"company": "Fake Pharma", "matches": []})}))
    days = {j["days"] for j in r.get("items", [])} if isinstance(r, dict) else set()
    check(days == {expected}, f"a day-first posting date was understood (en-GB culture): {days}, expected {expected}")

    # AI with the options' key (fake Claude).
    st, r = api("api/ai/run", {"kind": "titles"})
    if st == 200:
        wait_for(lambda: api("api/ai/task")[1].get("state") in ("done", "failed"), 120)
    keys = http(f"{fakes}/received")[1].get("keys", {})
    check(keys.get("messages") == hashlib.sha256(HA_KEY.encode()).hexdigest(), "title screening used the key from the app's options")

    # Built-in Home Assistant notifications.
    st, acts = api("api/ha/notify-actions")
    ids = [x["id"] for x in acts.get("actions", [])] if isinstance(acts, dict) else []
    check("notify.mobile_app_test_phone" in ids and "notify.send_message" not in ids, f"notify actions listed: {ids}")
    st, r = api("api/automations/test", {"name": "Test (HA)", "service": "hass", "notifyAction": "notify.mobile_app_test_phone"})
    check(st == 200 and r.get("ok"), f"test notification through Home Assistant ({r.get('message') if isinstance(r, dict) else r})")
    st, r = api("api/automations", {"name": "Phone (HA)", "enabled": True, "service": "hass", "notifyAction": "notify.mobile_app_test_phone",
                                    "criteria": {"matches": []}})
    check(st == 200, f"automation with Home Assistant (this instance) saved ({st} {r if st != 200 else ''})")
    http(f"{fakes}/drop?ids=", method="GET")

    def sent():
        n = http(f"{core}/received")[1].get("notify", [])
        return [x for x in n if (x["body"] or {}).get("title") == "Phone (HA)"]
    got = wait_for(sent, 180)
    check(bool(got), "a new job was sent through Home Assistant's notify action")
    if got:
        b = got[0]["body"]
        check(got[0]["action"] == "mobile_app_test_phone" and b["message"].startswith("New job: ") and b["data"]["url"].startswith("https://fake-careers")
              and b["data"]["clickAction"] == b["data"]["url"], f"notification: title = automation name, job line first, tap opens the posting")
    received = http(f"{core}/received")[1]
    check(received.get("unauthorized") == 0, "every Home Assistant call carried the Supervisor token")

    # Sensors.
    states = wait_for(lambda: http(f"{core}/received")[1].get("states", {}).get("sensor.jobscraper_new_jobs_today"), 120)
    check(bool(states) and states["attributes"]["unit_of_measurement"] == "jobs", f"sensor.jobscraper_new_jobs_today = {states.get('state') if states else None}")
    st_all = http(f"{core}/received")[1].get("states", {})
    check("sensor.jobscraper_new_high_matches_today" in st_all and "sensor.jobscraper_last_scrape" in st_all, "the other two sensors too")

    # Export through the proxy; exports and jobs.csv are in /data.
    st, data = http(f"{proxy}/api/export?" + urllib.parse.urlencode({"spec": json.dumps({"source": "all", "columns": "all"})}), raw=True)
    check(st == 200 and isinstance(data, bytes) and data.startswith(b"\xef\xbb\xbf") and b"MyNotes" in data, "export downloads through the proxy (with the imported Excel column)")
    st, sched = api("api/export/settings", {"enabled": True})
    check(os.path.exists(os.path.join(a.data, "jobs.csv")), "jobs.csv is written to /data")

    # Log level from the options.
    if a.log and os.path.exists(a.log):
        log = open(a.log, encoding="utf-8", errors="replace").read()
        check("dbug:" in log, "log level debug from the options")
        check(HA_KEY not in log, "the key is not in the log")


if __name__ == "__main__":
    if sys.argv[1] == "setup":
        setup(sys.argv[2], sys.argv[3], sys.argv[4].rstrip("/"))
        sys.exit(0)
    p = argparse.ArgumentParser()
    p.add_argument("cmd")
    for name in ("proxy", "core", "fakes", "direct", "data", "config"):
        p.add_argument("--" + name, required=True)
    p.add_argument("--log")
    args = p.parse_args()
    run_checks(args)
    print("FAILED: " + "; ".join(failures) if failures else "all checks passed")
    sys.exit(1 if failures else 0)
