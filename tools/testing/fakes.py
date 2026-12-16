"""Local stand-ins for testing JobScraper's automation without spending money or touching real services.

GET  /site/jobs.json        a career site whose list grows by one job per request
POST /v1/messages           the Claude Messages API: rates titles with fixed rules
POST /api/webhook/<id>      a Home Assistant webhook: records each call (ids containing "fail" answer 500)
GET  /received              what the webhook received, and request counts
"""
import json
import re
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

lock = threading.Lock()
received = []
dropped = set()
calls = {"site": int(sys.argv[2]) if len(sys.argv) > 2 else 0, "claude": 0, "titles": 0}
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

    def do_GET(self):
        if self.path.startswith("/site/jobs.json"):
            with lock:
                calls["site"] += 1
                n = 2 + calls["site"]
            jobs = [{"id": f"fake-{i}", "title": TITLES[i % len(TITLES)] + (f" {i // len(TITLES) + 1}" if i >= len(TITLES) else ""),
                     "location": "Remote", "url": f"https://fake-careers.example/jobs/{i}"} for i in range(n) if i not in dropped]
            return self.send(200, {"jobs": jobs})
        if self.path.startswith("/drop"):
            ids = self.path.partition("ids=")[2]
            with lock:
                dropped.clear()
                dropped.update(int(x) for x in ids.split(",") if x)
            return self.send(200, {"dropped": sorted(dropped)})
        if self.path == "/received":
            with lock:
                return self.send(200, {"calls": dict(calls), "webhook": list(received)})
        self.send(404, {"error": "not found"})

    def do_POST(self):
        raw = self.body()
        if self.path.startswith("/v1/messages"):
            req = json.loads(raw)
            texts = [b.get("text", "") for m in req.get("messages", []) for b in (m.get("content") if isinstance(m.get("content"), list) else [])]
            listing = next((t for t in texts if t.startswith("Job titles to screen:")), "")
            titles = re.findall(r"^(\d+)\. (.*)$", listing, re.M)
            results = [{"id": int(i), "match": rate(t), "reason": f"Test rating for {t}"} for i, t in titles]
            with lock:
                calls["claude"] += 1
                calls["titles"] += len(results)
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


ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
