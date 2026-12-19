"""Local stand-ins for testing JobScraper's automation without spending money or touching real services.

GET  /site/jobs.json        a career site whose list grows by one job per request
POST /v1/messages           the Claude Messages API: rates titles with fixed rules
POST /api/webhook/<id>      a Home Assistant webhook: records each call (ids containing "fail" answer 500)
GET  /site/jobs.json?posting=local   the same jobs, with links to /posting/<n> here instead of fake-careers.example
GET  /posting/<n>           a posting page (JSON-LD JobPosting); GET /block-postings?on=1 makes it answer 423 + Retry-After: 1
GET  /v1/models              the Models API: keys containing "invalid" get a 401 (used by the Settings panel's key check)
GET  /received              what the webhook received, and request counts
"""
import hashlib
import json
import re
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

lock = threading.Lock()
received = []
dropped = set()
calls = {"site": int(sys.argv[2]) if len(sys.argv) > 2 else 0, "claude": 0, "titles": 0, "models": 0, "postings": 0, "refused": 0,
         "analyses": 0, "last_posting": None, "company_lookups": 0, "cf": 0, "templates": 0, "steady": 0, "steady304": 0, "adzuna": 0}
blocked = {"on": False}
seen_keys = {"messages": None, "models": None}  # sha256 of the last API key seen, never the key itself
TITLES = ["Senior IT Systems Engineer", "Validation Manager", "Lab Technician", "Veeva Vault Administrator",
          "Clinical Data Manager", "Warehouse Associate", "IT Infrastructure Lead", "Quality Systems Specialist"]


def rate(title):
    t = title.lower()
    if any(w in t for w in ("it ", "systems", "veeva", "infrastructure")):
        return "High"
    if "manager" in t or "specialist" in t:
        return "Medium"
    if "technician" in t:
        return "Low"
    return "None"


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def body(self):
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            data = b""
            while True:
                size = int(self.rfile.readline().strip().split(b";")[0], 16)
                if size == 0:
                    self.rfile.readline()
                    return data
                data += self.rfile.read(size)
                self.rfile.readline()
        return self.rfile.read(int(self.headers.get("Content-Length") or 0))

    def send(self, code, payload, ctype="application/json"):
        data = payload if isinstance(payload, bytes) else json.dumps(payload).encode()
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def api_key(self):
        # The SDK sends a key as x-api-key or (C# SDK 13.x, an explicit key) as Authorization: Bearer.
        auth = self.headers.get("Authorization") or ""
        return self.headers.get("x-api-key") or (auth[7:] if auth.startswith("Bearer ") else "")

    def key_hash(self):
        key = self.api_key()
        return hashlib.sha256(key.encode()).hexdigest() if key else None

    def do_GET(self):
        if self.path.startswith("/v1/models"):
            with lock:
                calls["models"] += 1
                seen_keys["models"] = self.key_hash()
            if "invalid" in (self.api_key() or "invalid"):
                return self.send(401, {"type": "error", "error": {"type": "authentication_error", "message": "invalid x-api-key"}})
            models = [{"type": "model", "id": m, "display_name": m, "created_at": "2026-11-01T00:00:00Z"}
                      for m in ("claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5")]
            return self.send(200, {"data": models, "has_more": False, "first_id": models[0]["id"], "last_id": models[-1]["id"]})
        if self.path.startswith("/site/jobs.json"):
            with lock:
                calls["site"] += 1
                n = 2 + calls["site"]
            base = f"http://{self.headers.get('Host')}/posting/" if "posting=local" in self.path else "https://fake-careers.example/jobs/"
            jobs = [{"id": f"fake-{i}", "title": TITLES[i % len(TITLES)] + (f" {i // len(TITLES) + 1}" if i >= len(TITLES) else ""),
                     "location": "Remote", "url": f"{base}{i}"} for i in range(n) if i not in dropped]
            return self.send(200, {"jobs": jobs})
        if self.path.startswith("/careers-hub/"):
            # A HubSpot careers page with no job platform: its jobs are written into a List.js script (like Isto Biologics).
            name = self.path.split("/")[2].split("?")[0]
            host = self.headers.get("Host")
            jobs = [] if name == "empty" else [("Lab Scientist", "Boston, MA", 1), ("QA Specialist", "Cambridge, MA", 2)]
            items = ",".join(f'{{ intro_label: "Science", title: "{t}", desc: "<p><span>{loc}<\\/span><\\/p>", '
                             f'listing__item: "<a href=\\"http:\\/\\/{host}\\/careers-hub\\/job-{n}\\" class=\\"card\\">" }}' for t, loc, n in jobs)
            html = (f"<html><head><title>Careers | {name.title()} Bio</title><script src='/hs/hsstatic/x.js'></script></head><body>"
                    f"<h1>Join us</h1><div class='listing'></div><script>listing.values['listing_x'] = [ {items} ];</script></body></html>")
            return self.send(200, html.encode(), "text/html")
        if self.path.startswith("/careers/"):
            # A company's careers page that links to its job board (for the Companies screen's board finder).
            name = self.path.split("/")[2].split("?")[0]
            html = (f'<html><body><h1>Careers at {name}</h1><a href="/about">About</a>'
                    f'<a href="https://boards.greenhouse.io/{name}fake">See open positions</a></body></html>')
            return self.send(200, html.encode(), "text/html")
        if self.path.startswith("/cf/"):
            # Cloudflare's bot check ("Just a moment..."), as Workday's front answers clients it takes for bots.
            with lock:
                calls["cf"] += 1
            return self.send(429, b"<html><head><title>Just a moment...</title></head><body><script>window._cf_chl_opt={}</script></body></html>", "text/html")
        if self.path.startswith("/v1/api/jobs/"):
            # Adzuna's job search API: checks the app ID and key; titles come with <strong> highlights, as Adzuna's do.
            from urllib.parse import urlparse, parse_qs
            q = {k: v[0] for k, v in parse_qs(urlparse(self.path).query).items()}
            with lock:
                calls["adzuna"] += 1
                calls["adzuna_keys"] = [q.get("app_id"), q.get("app_key")]
            if q.get("app_id") != "test-adzuna-id" or q.get("app_key") != "test-adzuna-key":
                return self.send(401, {"exception": "AUTH_FAIL", "display": "Authorisation failed"})
            what = q.get("what", "")
            def job(i, t, co, loc):
                return {"id": i, "title": t, "company": {"display_name": co}, "location": {"display_name": loc, "area": ["US"]},
                        "created": "2026-12-18T10:00:00Z", "redirect_url": f"https://www.adzuna.com/land/ad/{i}", "category": {"label": "Scientific & QA Jobs"},
                        "description": "A job…"}
            results = []
            if "quality" in what:
                results = [job("a1", "Senior IT Systems <strong>Engineer</strong>", "Fake Co, Inc.", "Remote"),   # Fake Co's own site lists it (its first job)
                           job("a2", "Lab Technician", "Globex", "Boston, Suffolk County"),
                           job("a3", "Lab Technician", "Globex Corporation", "Boston, MA"),                 # the same job again, another id
                           job("a4", "<strong>Quality</strong> Engineer", "Initech", "Austin, Travis County")]
            elif "test" in what:
                results = [job("a9", "Test Job", "Anyco", "Denver, CO")]
            # A character-set label .NET doesn't accept, as JobScraper met on Adzuna's real answers.
            return self.send(200, json.dumps({"count": len(results), "mean": 0, "results": results,
                                              "__CLASS__": "Adzuna::API::Response::JobSearchResults"}).encode(), "application/json; charset=x-unknown-set")
        if self.path.startswith("/site/globex"):
            # Globex's own careers site, listing the job Adzuna found first.
            return self.send(200, {"jobs": [{"id": "g1", "title": "Lab Technician", "location": "Boston, MA", "url": "https://globex.example/jobs/g1"}]})
        if self.path.startswith("/site/steady"):
            # A listing that doesn't change, with a version tag: "not changed" (304) when asked with that tag.
            with lock:
                calls["steady"] += 1
                if self.headers.get("If-None-Match") == '"steady-1"':
                    calls["steady304"] += 1
                    self.send_response(304)
                    self.send_header("ETag", '"steady-1"')
                    self.end_headers()
                    return
            body = json.dumps({"jobs": [{"id": "s1", "title": "Steady Job One", "location": "Remote", "url": "https://fake-careers.example/s1"},
                                        {"id": "s2", "title": "Steady Job Two", "location": "Remote", "url": "https://fake-careers.example/s2"}]}).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("ETag", '"steady-1"')
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        if self.path.startswith("/site/empty"):
            return self.send(200, {"jobs": []})  # a company with no openings right now
        if self.path.startswith("/site/broken"):
            return self.send(500, {"error": "fake outage"})
        if self.path.startswith("/block-postings"):
            blocked["on"] = "on=1" in self.path
            return self.send(200, {"blocked": blocked["on"]})
        if self.path.startswith("/posting/"):
            with lock:
                calls["postings"] += 1
                if blocked["on"]:
                    calls["refused"] += 1
            if blocked["on"]:
                self.send_response(423)
                self.send_header("Retry-After", "1")
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            n = self.path.rsplit("/", 1)[1]
            # A posting as career sites publish it: HTML in the page's JobPosting data, inside a page full of furniture.
            desc = (f"<p>FETCHED POSTING {n}. We are hiring a <strong>validation lead</strong> for GxP systems in Boston.</p>"
                    "<h2>Responsibilities</h2><ul><li>Lead <b>GxP</b> validation</li><li>Own the Veeva Vault roadmap</li></ul>"
                    "<h3>Pay</h3><p>$150,000&nbsp;-&nbsp;$170,000 per year.</p>")
            data = json.dumps({"@type": "JobPosting", "title": f"Job {n}", "description": desc})
            html = (f'<html><head><script type="application/ld+json">{data}</script></head><body>'
                    '<header>Acme Careers <nav>Home | Sign in</nav></header><div class="cookie-banner">We use cookies</div>'
                    f'<main><h1>Job {n}</h1>{desc}<div class="similar-jobs">Similar jobs: Lab Tech</div></main><footer>(c) Acme</footer></body></html>')
            return self.send(200, html.encode(), "text/html")
        if self.path.startswith("/drop"):
            ids = self.path.partition("ids=")[2]
            with lock:
                dropped.clear()
                dropped.update(int(x) for x in ids.split(",") if x)
            return self.send(200, {"dropped": sorted(dropped)})
        if self.path == "/received":
            with lock:
                return self.send(200, {"calls": dict(calls), "webhook": list(received), "keys": dict(seen_keys)})
        self.send(404, {"error": "not found"})

    def do_POST(self):
        raw = self.body()
        if self.path.startswith("/v1/messages"):
            req = json.loads(raw)
            texts = [b.get("text", "") for m in req.get("messages", []) for b in (m.get("content") if isinstance(m.get("content"), list) else [])]
            page = next((t for t in texts if t.startswith("Page to read jobs from:")), None)
            if page is not None:
                # Settings written from a page: the List.js list on the fake HubSpot page.
                url = page.split("\n", 1)[0].split(": ", 1)[1].strip()
                template = {"type": "js", "request": {"url": url},
                            "contentRegex": "listing\\.values\\[[^\\]]*\\]\\s*=\\s*(\\[.*?\\])\\s*;\\s*</script>", "items": "$",
                            "fields": {"title": "title", "department": "intro_label", "location": {"path": "desc", "regex": ">([^<>]+)<"},
                                       "url": {"path": "listing__item", "regex": "href=\"([^\"]+)\""}}}
                answer = {"possible": True, "explanation": "The page writes its jobs into a List.js list in a script.", "template": json.dumps(template)}
                with lock:
                    calls["claude"] += 1
                    calls["templates"] += 1
                return self.send(200, {
                    "id": "msg_test", "type": "message", "role": "assistant", "model": req.get("model"),
                    "content": [{"type": "text", "text": json.dumps(answer), "citations": None}],
                    "stop_reason": "end_turn", "stop_sequence": None,
                    "usage": {"input_tokens": 6000, "output_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0},
                })
            lookup = next((t for t in texts if t.startswith("Company to find:")), None)
            if lookup is not None:
                # Add a company with AI: the careers page Claude "found" (served above), which links to the job board.
                name = lookup.split(":", 1)[1].strip().split("\n")[0].lower().replace(" ", "")
                host = self.headers.get("Host")
                answer = {"website": f"https://{name}.example", "careers_url": f"http://{host}/careers/{name}",
                          "boards": [{"url": f"http://{host}/careers/{name}", "platform": "Greenhouse", "evidence": "linked from the careers page"}],
                          "notes": "Test lookup."}
                with lock:
                    calls["claude"] += 1
                    calls["company_lookups"] += 1
                    calls["lookup_tools"] = sorted(t.get("type", "") for t in req.get("tools", []))
                    seen_keys["messages"] = self.key_hash()
                return self.send(200, {
                    "id": "msg_test", "type": "message", "role": "assistant", "model": req.get("model"),
                    "content": [{"type": "text", "text": json.dumps(answer), "citations": None}],
                    "stop_reason": "end_turn", "stop_sequence": None,
                    "usage": {"input_tokens": 5000, "output_tokens": 400, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0,
                              "server_tool_use": {"web_search_requests": 2, "web_fetch_requests": 1}},
                })
            posting = next((t for t in texts if "<posting>" in t), None)
            if posting is not None:
                # A posting analysis, in the shape of the analysis schema; the salary is a range to estimate from.
                analysis = {"summary": "A test posting.", "seniority": "Senior", "work_mode": "Remote", "salary": "USD 100,000 - 150,000 per year",
                            "salary_estimate": 125000, "key_requirements": ["GxP", "Veeva"],
                            "resume": {"fit": 82, "relevance": "It's an IT job", "rationale": "Test rationale."},
                            "context": {"fit": 75, "relevance": "Remote IT role", "rationale": "Test rationale."}}
                with lock:
                    calls["claude"] += 1
                    calls["analyses"] += 1
                    calls["last_posting"] = posting.split("<posting>", 1)[1].strip()[:60]
                    seen_keys["messages"] = self.key_hash()
                return self.send(200, {
                    "id": "msg_test", "type": "message", "role": "assistant", "model": req.get("model"),
                    "content": [{"type": "text", "text": json.dumps(analysis), "citations": None}],
                    "stop_reason": "end_turn", "stop_sequence": None,
                    "usage": {"input_tokens": 900, "output_tokens": 300, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0},
                })
            listing = next((t for t in texts if t.startswith("Job titles to screen:")), "")
            titles = re.findall(r"^(\d+)\. (.*)$", listing, re.M)
            results = [{"id": int(i), "match": rate(t), "reason": f"Test rating for {t}"} for i, t in titles]
            with lock:
                calls["claude"] += 1
                calls["titles"] += len(results)
                seen_keys["messages"] = self.key_hash()
            return self.send(200, {
                "id": "msg_test", "type": "message", "role": "assistant", "model": req.get("model"),
                "content": [{"type": "text", "text": json.dumps({"results": results}), "citations": None}],
                "stop_reason": "end_turn", "stop_sequence": None,
                "usage": {"input_tokens": 100 + 30 * len(results), "output_tokens": 25 * len(results),
                          "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0},
            })
        m = re.match(r"^/api/webhook/([^/?#]+)", self.path)
        if m:
            with lock:
                received.append({"id": m.group(1), "contentType": self.headers.get("Content-Type"), "body": json.loads(raw or b"null")})
            return self.send(500 if "fail" in m.group(1) else 200, b"", "text/plain")
        with lock:
            ctype = self.headers.get("Content-Type") or ""
            parsed = json.loads(raw) if "json" in ctype else raw.decode("utf-8", "replace")
            received.append({"id": self.path, "contentType": ctype, "auth": self.headers.get("Authorization"), "body": parsed})
        self.send(200, b"ok", "text/plain")


# FAKES_HOST=0.0.0.0 when the app runs in a container (tools/testing/ha_docker_test.sh).
import os
ThreadingHTTPServer((os.environ.get("FAKES_HOST", "127.0.0.1"), int(sys.argv[1])), Handler).serve_forever()
