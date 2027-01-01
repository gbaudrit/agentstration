#!/usr/bin/env python3
"""Measure a synthetic tool conversation directly against a local Ollama server."""

import argparse
import datetime
import json
import platform
import time
import urllib.parse
import urllib.request


METRICS = (
    "prompt_eval_count", "prompt_eval_cached_count", "prompt_eval_duration",
    "eval_count", "eval_duration", "load_duration", "total_duration",
)
TOOL = {
    "type": "function",
    "function": {
        "name": "lookup_record",
        "description": "Read a synthetic record.",
        "parameters": {
            "type": "object",
            "properties": {"key": {"type": "integer"}},
            "required": ["key"],
        },
    },
}


def request(endpoint, path, body=None):
    data = None if body is None else json.dumps(body).encode()
    return urllib.request.urlopen(
        urllib.request.Request(endpoint + path, data=data, headers={"Content-Type": "application/json"}),
        timeout=120,
    )


def chat(endpoint, payload):
    start = time.perf_counter_ns()
    content, thinking, calls = [], [], []
    first_useful_ns = None
    with request(endpoint, "/api/chat", payload) as response:
        chunks = map(json.loads, response) if payload["stream"] else [json.load(response)]
        for chunk in chunks:
            message = chunk.get("message", {})
            content.append(message.get("content", ""))
            thinking.append(message.get("thinking", ""))
            calls.extend(message.get("tool_calls", []))
            if first_useful_ns is None and (message.get("content") or message.get("tool_calls")):
                first_useful_ns = time.perf_counter_ns() - start
        if not chunk.get("done"):
            raise ValueError("Ollama closed the chat before its terminal response")
    assistant = {"role": "assistant", "content": "".join(content)}
    if any(thinking):
        assistant["thinking"] = "".join(thinking)
    if calls:
        assistant["tool_calls"] = calls
    metrics = {key: chunk.get(key) for key in METRICS}
    total, cached = metrics["prompt_eval_count"], metrics["prompt_eval_cached_count"]
    metrics["first_useful_ns"] = first_useful_ns
    metrics["wall_ns"] = time.perf_counter_ns() - start
    metrics["reported_uncached_input_tokens"] = (
        total - cached if total is not None and cached is not None and 0 <= cached <= total else None
    )
    return assistant, metrics


def run(args, residency, repeat):
    steps = {
        "none": "Answer directly.",
        "single": "Look up key 1.",
        "sequential": "Look up key 1 first. Wait for its result before looking up key 2.",
        "parallel": "Look up keys 1 and 2 in a single batch if supported.",
        "repair": "Look up key 1.",
    }
    needs_tools = args.scenario != "none"
    history = [{"role": "user", "content": f"{steps[args.scenario]} Return a JSON object with a values array."}]
    stamp = "2026-11-17T14:33:19.000000+00:00"
    effects = []
    repaired = False
    rows = []
    valid = False
    for index in range(6):
        reference = datetime.datetime.now(datetime.timezone.utc).isoformat() if args.changing_prefix else stamp
        prefix = {"role": "system", "content": f"Use only synthetic records. Runtime reference time (UTC): {reference}."}
        messages = [prefix, *history]
        payload = {
            "model": args.model, "messages": messages, "stream": args.stream, "keep_alive": "5m",
            "options": {"num_ctx": args.context, "temperature": 0, "seed": args.seed},
        }
        if args.reasoning != "automatic":
            payload["think"] = args.reasoning == "enabled"
        if needs_tools and not repaired:
            payload["tools"] = [TOOL]
        assistant, metrics = chat(args.endpoint, payload)
        calls = assistant.get("tool_calls", [])
        rows.append({
            "event": "inference", "residency": residency, "repeat": repeat, "round": index,
            "roles": [m["role"] for m in messages],
            "prior_thinking_messages": sum("thinking" in m for m in messages),
            "tools_offered": bool(payload.get("tools")), "tool_calls": len(calls), **metrics,
        })
        print(json.dumps(rows[-1]), flush=True)
        history.append(assistant)
        if calls:
            batch = []
            seen_ids = set()
            for call in calls:
                function = call["function"]
                key = function["arguments"]["key"]
                call_id = call.get("id")
                if (repaired or not needs_tools or function["name"] != "lookup_record"
                        or type(key) is not int or key not in (1, 2)
                        or key in effects or key in batch or (call_id and call_id in seen_ids)):
                    raise ValueError("Unexpected or duplicate synthetic tool call")
                batch.append(key)
                if call_id:
                    seen_ids.add(call_id)
                result = {"role": "tool", "tool_name": "lookup_record",
                          "content": json.dumps({"key": key, "value": key * 10}, separators=(",", ":"))}
                if call_id:
                    result["tool_call_id"] = call_id
                history.append(result)
            effects.extend(batch)
            continue
        if args.scenario == "repair" and not repaired:
            # Apply a distinct second contract, so the repair phase is exercised deterministically.
            repaired = True
            history.append({"role": "user", "content": 'Repair the JSON. Add a boolean "verified": true.'})
            continue
        try:
            candidate = json.loads(assistant["content"])
            expected = {"none": [], "single": [1], "repair": [1], "sequential": [1, 2], "parallel": [1, 2]}
            valid = (
                isinstance(candidate, dict) and isinstance(candidate.get("values"), list)
                and (not repaired or candidate.get("verified") is True)
                and (sorted(effects) if args.scenario == "parallel" else effects) == expected[args.scenario]
                and (args.scenario != "parallel" or rows[0]["tool_calls"] == 2)
                and (args.scenario != "sequential" or [r["tool_calls"] for r in rows] == [1, 1, 0])
            )
        except json.JSONDecodeError:
            pass
        break
    sums = {}
    for key in (*METRICS, "reported_uncached_input_tokens", "wall_ns"):
        values = [row[key] for row in rows]
        sums[key] = sum(values) if all(value is not None for value in values) else None
    print(json.dumps({
        "event": "run", "residency": residency, "repeat": repeat, "valid": valid,
        "rounds": len(rows), "effects": effects, **sums,
    }), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", required=True, help="Name of an already-installed local model, including its tag")
    parser.add_argument("--endpoint", default="http://127.0.0.1:11434")
    parser.add_argument("--scenario", choices=["none", "single", "sequential", "parallel", "repair"], default="sequential")
    parser.add_argument("--context", type=int, default=16384)
    parser.add_argument("--seed", type=int, default=3075)
    parser.add_argument("--repeats", type=int, default=5)
    parser.add_argument("--reasoning", choices=["disabled", "enabled", "automatic"], default="enabled")
    parser.add_argument("--changing-prefix", action="store_true")
    parser.add_argument("--stream", action="store_true")
    args = parser.parse_args()
    args.endpoint = args.endpoint.rstrip("/")
    url = urllib.parse.urlsplit(args.endpoint)
    if url.scheme != "http" or url.hostname not in ("127.0.0.1", "::1", "localhost") or url.path or url.query or url.fragment:
        parser.error("Use a local Ollama origin, for example http://127.0.0.1:11434")
    if args.repeats < 1:
        parser.error("--repeats must be at least one")
    with request(args.endpoint, "/api/version") as response:
        server = json.load(response)["version"]
    with request(args.endpoint, "/api/tags") as response:
        model = next((model for model in json.load(response)["models"] if model["name"] == args.model), None)
    if model is None:
        parser.error("The requested model must already be installed")
    print(json.dumps({
        "event": "environment", "server": server, "model": args.model, "digest": model["digest"],
        "platform": platform.platform(), "architecture": platform.machine(), "temperature": 0,
        "concurrency": 1, **vars(args),
    }), flush=True)
    for repeat in range(1, args.repeats + 1):
        # The unload affects this model on the chosen server. Use a dedicated test instance.
        with request(args.endpoint, "/api/chat", {"model": args.model, "messages": [], "keep_alive": 0}) as response:
            json.load(response)
        run(args, "cold-start", repeat)
        run(args, "warm-start", repeat)


if __name__ == "__main__":
    main()
