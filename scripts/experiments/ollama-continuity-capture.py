#!/usr/bin/env python3
"""Forward local Ollama traffic and record only structure and timings for a synthetic trial."""

import argparse
import hashlib
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import itertools
import json
import threading
import time


COUNTERS = (
    "prompt_eval_count", "prompt_eval_cached_count", "prompt_eval_duration",
    "eval_count", "eval_duration", "load_duration", "total_duration",
)
OPTIONS = ("temperature", "seed", "num_ctx", "num_predict", "top_p", "top_k")
ROUTES = {("GET", "/"), ("GET", "/api/version"), ("GET", "/api/tags"),
          ("POST", "/api/show"), ("POST", "/api/chat")}
MAX_REQUEST = 4 * 1024 * 1024
MAX_LINE = 512 * 1024


def json_object(text):
    try:
        value = json.loads(text)
        return value if isinstance(value, dict) else {}
    except (ValueError, TypeError):
        return {}


class Capture:
    def __init__(self):
        self.lock = threading.Lock()
        self.requests = itertools.count()
        self.first_system = None

    def begin(self, payload):
        messages = payload.get("messages") or []
        systems = [message for message in messages if message.get("role") == "system"]
        fingerprint = hashlib.sha256(json.dumps(systems, sort_keys=True).encode()).digest()
        names, ids, argument_sets = {}, {}, {}

        def alias(values, value):
            return values.setdefault(value, len(values) + 1) if isinstance(value, str) else None

        def describe_call(call):
            function = call.get("function") or {}
            name = function.get("name")
            arguments = function.get("arguments")
            signature = None
            if isinstance(arguments, dict):
                canonical = json.dumps([name, arguments], sort_keys=True, separators=(",", ":"))
                signature = hashlib.sha256(canonical.encode()).hexdigest()
            return {
                "call": alias(ids, call.get("id")),
                "tool": alias(names, name),
                "argument_count": len(arguments) if isinstance(arguments, dict) else None,
                "argument_set": alias(argument_sets, signature),
            }

        def describe(message):
            role = message.get("role")
            description = {
                "role": role if role in ("system", "user", "assistant", "tool") else "other",
                "thinking": bool(message.get("thinking")),
                "calls": [describe_call(call) for call in message.get("tool_calls") or []],
            }
            if role == "tool":
                content = json_object(message.get("content"))
                description.update(
                    tool=alias(names, message.get("tool_name")),
                    call=alias(ids, message.get("tool_call_id") or content.get("CallId")),
                    wrapped="CallId" in content and "Result" in content,
                )
            return description

        with self.lock:
            index = next(self.requests)
            self.first_system = self.first_system or fingerprint
            same_system = self.first_system == fingerprint
        options = payload.get("options") or {}
        think = payload.get("think")
        return {
            "event": "inference", "round": index, "same_initial_system": same_system,
            "stream": payload.get("stream") is True,
            "think": think if type(think) is bool or think in ("low", "medium", "high") else None,
            "options": {key: options[key] for key in OPTIONS if type(options.get(key)) in (int, float)},
            "tools": [alias(names, tool.get("function", {}).get("name")) for tool in payload.get("tools") or []],
            "messages": [describe(message) for message in messages],
        }


class ResponseMetrics:
    def __init__(self):
        self.started = time.perf_counter_ns()
        self.first_useful = None
        self.metrics = dict.fromkeys(COUNTERS)
        self.line = bytearray()
        self.overflow = False

    def observe(self, chunk):
        parts = chunk.split(b"\n")
        for index, part in enumerate(parts):
            self.overflow |= len(self.line) + len(part) > MAX_LINE
            if not self.overflow:
                self.line.extend(part)
            if index < len(parts) - 1:
                if not self.overflow and self.line:
                    self.frame(json_object(self.line))
                self.line.clear()
                self.overflow = False

    def frame(self, frame):
        message = frame.get("message") or {}
        if self.first_useful is None and (message.get("content") or message.get("tool_calls")):
            self.first_useful = time.perf_counter_ns() - self.started
        if frame.get("done") is True:
            for field in COUNTERS:
                value = frame.get(field)
                self.metrics[field] = value if type(value) is int and value >= 0 else None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=11435)
    parser.add_argument("--upstream-port", type=int, default=11434)
    args = parser.parse_args()
    if args.port == args.upstream_port:
        parser.error("Use a separate capture port")
    capture = Capture()

    class Handler(BaseHTTPRequestHandler):
        def forward(self):
            if (self.command, self.path) not in ROUTES:
                self.send_error(404)
                return
            try:
                length = int(self.headers.get("Content-Length", "0"))
            except ValueError:
                self.send_error(400)
                return
            if not 0 <= length <= MAX_REQUEST:
                self.send_error(413)
                return
            body = self.rfile.read(length) if length else None
            payload = json_object(body) if self.path == "/api/chat" else {}
            record = capture.begin(payload) if payload.get("messages") else None
            metrics = ResponseMetrics() if record is not None else None
            upstream = http.client.HTTPConnection("127.0.0.1", args.upstream_port, timeout=120)
            try:
                try:
                    upstream.request(self.command, self.path, body, {"Content-Type": "application/json"})
                    response = upstream.getresponse()
                except (OSError, http.client.HTTPException):
                    self.send_error(502)
                    return
                self.send_response(response.status)
                self.send_header("Content-Type", response.getheader("Content-Type", "application/json"))
                self.send_header("Connection", "close")
                self.end_headers()
                self.close_connection = True
                while chunk := response.read1(65536):
                    self.wfile.write(chunk)
                    if metrics is not None:
                        metrics.observe(chunk)
                if record is not None:
                    metrics.observe(b"\n")
                    elapsed = time.perf_counter_ns() - metrics.started
                    with capture.lock:
                        print(json.dumps({**record, **metrics.metrics, "http_status": response.status,
                                          "first_useful_ns": metrics.first_useful, "wall_ns": elapsed}), flush=True)
            except (BrokenPipeError, ConnectionResetError):
                return
            finally:
                upstream.close()

        do_GET = forward
        do_POST = forward

        def log_message(self, *_):
            pass

    with ThreadingHTTPServer(("127.0.0.1", args.port), Handler) as server:
        print(json.dumps({"event": "ready", "port": server.server_port}), flush=True)
        server.serve_forever()


if __name__ == "__main__":
    main()
