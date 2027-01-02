"""A receiver of what is told, seen from outside: it checks each signature as a careful receiver would, keeps what it heard,
and can be told to say no, to hang, to send somewhere else, or to answer without end."""

import base64
import collections
import dataclasses
import hashlib
import hmac
import http.server
import random
import secrets
import threading
import time


@dataclasses.dataclass(frozen=True)
class Heard:
    # The feed whose address it came to.
    feed: str
    id: str
    body: bytes
    signed: bool
    # Seconds between the time of the try and ours.
    old: float
    # What it was answered with: "yes", "no", "hang", "redirect" or "endless".
    answer: str


class Receivers:
    """One server for all feeds, each with an address and a secret of its own."""

    def __init__(self, feeds, seed=0):
        self.secrets = {feed.name: secrets.token_bytes(32) for feed in feeds}
        self.heard = []
        # For each feed how it answers: one of the answers, or a function that chooses one.
        self.answers = collections.defaultdict(lambda: "yes")
        self.random = random.Random(seed)
        self._lock = threading.Lock()
        self._over = threading.Event()
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_POST(self):
                outer.take(self)

            def log_message(self, *_):
                pass

        class Server(http.server.ThreadingHTTPServer):
            daemon_threads = True

            def handle_error(self, request, client_address):
                pass

        self._server = Server(("127.0.0.1", 0), Handler)
        self.port = self._server.server_address[1]
        threading.Thread(target=self._server.serve_forever, daemon=True).start()

    def url(self, feed):
        return f"http://127.0.0.1:{self.port}/told/{feed}"

    def written(self, feed):
        return "whsec_" + base64.b64encode(self.secrets[feed]).decode()

    def file(self):
        """The receivers, as a worker reads them."""
        return {"receivers": [{"feed": feed, "url": self.url(feed), "secrets": [self.written(feed)]} for feed in self.secrets]}

    def take(self, request):
        body = request.rfile.read(int(request.headers.get("content-length", "0")))
        if len(body) != int(request.headers.get("content-length", "0")):
            # The sender was killed in the middle of it.
            return
        feed = request.path.rpartition("/")[2]
        id, at = request.headers.get("webhook-id", ""), request.headers.get("webhook-timestamp", "0")
        wanted = "v1," + base64.b64encode(hmac.new(self.secrets.get(feed, b""), f"{id}.{at}.".encode() + body, hashlib.sha256).digest()).decode()
        with self._lock:
            answer = self.answers[feed]
            answer = answer(self.random) if callable(answer) else answer
            self.heard.append(Heard(feed, id, body, wanted in request.headers.get("webhook-signature", "").split(" "), time.time() - int(at), answer))
        if answer == "hang":
            self._over.wait(30)
            return
        if answer == "redirect":
            request.send_response(307)
            request.send_header("location", self.url("elsewhere"))
        else:
            request.send_response(500 if answer == "no" else 200)
        if answer == "endless":
            request.end_headers()
            while not self._over.is_set():
                request.wfile.write(b" " * 65536)
        else:
            request.send_header("content-length", "0")
            request.end_headers()

    def of(self, id):
        with self._lock:
            return [one for one in self.heard if one.id == id]

    def all(self):
        with self._lock:
            return list(self.heard)

    def end(self):
        self._over.set()
        self._server.shutdown()
        self._server.server_close()
