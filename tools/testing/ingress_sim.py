"""Stands in for Home Assistant around the JobScraper app, for tests.

    python ingress_sim.py PROXY_PORT CORE_PORT APP_URL [TOKEN]

PROXY_PORT  the ingress proxy: /api/hassio_ingress/<token>/... is forwarded to APP_URL/... with X-Forwarded-Prefix,
            X-Ingress-Path and X-Remote-User-* headers, as Home Assistant's Supervisor does; anything else is a 404.
CORE_PORT   the Supervisor's Core API proxy (http://supervisor/core/api): GET /core/api/services lists notify actions,
            POST /core/api/services/notify/<name> and /core/api/states/<entity> are recorded (and need
            "Authorization: Bearer TOKEN"). GET /received shows what arrived.
"""
import json
import sys
import threading
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PROXY_PORT, CORE_PORT, APP = int(sys.argv[1]), int(sys.argv[2]), sys.argv[3].rstrip("/")
TOKEN = sys.argv[4] if len(sys.argv) > 4 else "test-supervisor-token"
PREFIX = "/api/hassio_ingress/Zk3pQx9tLm2Wv8sR/"
lock = threading.Lock()
received = {"notify": [], "states": {}, "unauthorized": 0, "proxied": 0}


class Proxy(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def forward(self):
        if not self.path.startswith(PREFIX):
            body = b"404: Not Found"
            self.send_response(404)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        data = read_body(self) or None
        headers = {k: v for k, v in self.headers.items()
                   if k.lower() not in ("host", "content-length", "transfer-encoding", "connection", "x-forwarded-prefix", "x-ingress-path")}
        headers.update({"X-Forwarded-Prefix": PREFIX.rstrip("/"), "X-Ingress-Path": PREFIX.rstrip("/"), "X-Remote-User-Id": "abc123",
                        "X-Remote-User-Name": "tester", "X-Remote-User-Display-Name": "Tester"})
        req = urllib.request.Request(APP + "/" + self.path[len(PREFIX):], data=data, headers=headers, method=self.command)
        try:
            with urllib.request.urlopen(req, timeout=300) as r:
                status, rheaders, body = r.status, r.headers, r.read()
        except urllib.error.HTTPError as e:
            status, rheaders, body = e.code, e.headers, e.read()
        with lock:
            received["proxied"] += 1
        self.send_response(status)
        for k, v in rheaders.items():
            if k.lower() not in ("transfer-encoding", "content-length", "connection", "date", "server"):
                self.send_header(k, v)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    do_GET = do_POST = do_HEAD = forward


def read_body(handler):
    """The request body, Content-Length or chunked (.NET's JsonContent sends chunked)."""
    if handler.headers.get("Transfer-Encoding", "").lower() == "chunked":
        data = b""
        while True:
            size = int(handler.rfile.readline().strip().split(b";")[0], 16)
            if size == 0:
                handler.rfile.readline()
                return data
            data += handler.rfile.read(size)
            handler.rfile.readline()
    return handler.rfile.read(int(handler.headers.get("Content-Length") or 0))


class Core(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def send(self, code, payload):
        data = json.dumps(payload).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def authorized(self):
        if self.headers.get("Authorization") == f"Bearer {TOKEN}":
            return True
        with lock:
            received["unauthorized"] += 1
        self.send(401, {"message": "401: Unauthorized"})
        return False

    def do_GET(self):
        if self.path == "/received":
            with lock:
                return self.send(200, received)
        if not self.authorized():
            return
        if self.path == "/core/api/services":
            return self.send(200, [
                {"domain": "light", "services": {"turn_on": {"name": "Turn on"}}},
                {"domain": "notify", "services": {
                    "mobile_app_test_phone": {"name": "Send a notification via mobile_app_test_phone"},
                    "persistent_notification": {"name": "Send a persistent notification"},
                    "send_message": {"name": "Send a notification message"}}},
            ])
        self.send(404, {"message": "not found"})

    def do_POST(self):
        body = json.loads(read_body(self) or b"null")
        if not self.authorized():
            return
        if self.path.startswith("/core/api/services/notify/"):
            with lock:
                received["notify"].append({"action": self.path.rsplit("/", 1)[1], "body": body})
            return self.send(200, [])
        if self.path.startswith("/core/api/states/"):
            with lock:
                received["states"][self.path.rsplit("/", 1)[1]] = body
            return self.send(201, body)
        self.send(404, {"message": "not found"})


threading.Thread(target=ThreadingHTTPServer(("0.0.0.0", CORE_PORT), Core).serve_forever, daemon=True).start()
print(f"ingress proxy on :{PROXY_PORT}{PREFIX} -> {APP}; core API on :{CORE_PORT}", flush=True)
ThreadingHTTPServer(("0.0.0.0", PROXY_PORT), Proxy).serve_forever()
