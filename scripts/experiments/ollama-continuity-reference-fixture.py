#!/usr/bin/env python3
"""Check the direct Ollama client against a synthetic loopback server."""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import runpy
import subprocess
import threading

from pathlib import Path


def check_argument_aliases():
    capture = runpy.run_path(str(Path(__file__).with_name('ollama-continuity-capture.py')))['Capture']()
    arguments = [
        {'pageSize': 1, 'filters': {'name': 'synthetic-only', 'active': True}},
        {'filters': {'active': True, 'name': 'synthetic-only'}, 'pageSize': 1},
        {'pageSize': 2, 'filters': {'name': 'synthetic-only', 'active': True}},
    ]
    messages = [
        {'role': 'assistant', 'tool_calls': [{'id': f'call-{index}', 'function': {
            'name': 'lookup_record', 'arguments': value,
        }}]}
        for index, value in enumerate(arguments)
    ]
    captured = capture.begin({'messages': messages})
    calls = [call for message in captured['messages'] for call in message['calls']]
    assert [call['call'] for call in calls] == [1, 2, 3]
    assert [call['argument_set'] for call in calls] == [1, 1, 2]
    assert 'synthetic-only' not in json.dumps(captured)


class OllamaFixture(BaseHTTPRequestHandler):
    def send_json(self, value):
        data = json.dumps(value).encode()
        self.send_response(200)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if self.path == '/api/version':
            return self.send_json({'version': 'deterministic-fixture'})
        assert self.path == '/api/tags'
        self.send_json({'models': [{'name': 'qwen3.5:4b', 'digest': 'synthetic'}]})

    def do_POST(self):
        assert self.path == '/api/chat'
        body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        messages = body['messages']
        if not messages:
            assert body['keep_alive'] == 0
            return self.send_json({'done': True})
        tools = [m for m in messages if m['role'] == 'tool']
        for index, result in enumerate(tools, start=1):
            preceding = messages[messages.index(result)-1]
            assert preceding['role'] == 'assistant'
            assert preceding['thinking'] == 'synthetic continuation'
            assert preceding['tool_calls'][0]['id'] == f'fixture-{index}'
            assert result['tool_call_id'] == f'fixture-{index}'
            assert result['tool_name'] == 'lookup_record'
            assert json.loads(result['content']) == {'key': index, 'value': index * 10}
        round = len(tools)
        assistant = {'role': 'assistant', 'content': ''}
        if round < 2:
            index = round + 1
            assistant['thinking'] = 'synthetic continuation'
            assistant['tool_calls'] = [{'id': f'fixture-{index}', 'function': {
                'index': 0, 'name': 'lookup_record', 'arguments': {'key': index},
            }}]
        else:
            assistant['content'] = '{"values":[10,20]}'
        self.send_json({'done': True, 'message': assistant,
                        'prompt_eval_count': 32 + round * 16, 'prompt_eval_cached_count': 24 if round else 0,
                        'eval_count': 8, 'prompt_eval_duration': 1200000, 'eval_duration': 2500000,
                        'load_duration': 3500000, 'total_duration': 7800000})

    def log_message(self, *_):
        pass


check_argument_aliases()
with ThreadingHTTPServer(('127.0.0.1', 0), OllamaFixture) as server:
    threading.Thread(target=server.serve_forever, daemon=True).start()
    capture_command = ['python3', str(Path(__file__).with_name('ollama-continuity-capture.py')),
                       '--port', '0', '--upstream-port', str(server.server_port)]
    with subprocess.Popen(capture_command, stdout=subprocess.PIPE, text=True) as tap:
        try:
            port = json.loads(tap.stdout.readline())['port']
            output = subprocess.check_output(['python3', str(Path(__file__).with_name('ollama-continuity.py')),
                '--model', 'qwen3.5:4b', '--repeats', '1', '--endpoint', f'http://127.0.0.1:{port}'], text=True)
            native_lines = [tap.stdout.readline() for _ in range(6)]
        finally:
            tap.terminate()
    native = [json.loads(line) for line in native_lines]
    assert all(row['same_initial_system'] and row['http_status'] == 200 for row in native)
    assert [row['prompt_eval_count'] for row in native] == [32, 48, 64] * 2
    assert native[2]['messages'][-1]['tool'] == 1
    assert native[2]['messages'][-1]['call'] == 2
    assert native[2]['messages'][-1]['wrapped'] is False
    calls = [call for message in native[2]['messages'] for call in message['calls']]
    assert [call['tool'] for call in calls] == [1, 1]
    assert [call['argument_set'] for call in calls] == [1, 2]
    assert 'synthetic continuation' not in ''.join(native_lines)
    records = [json.loads(row) for row in output.splitlines()]
    assert [row['valid'] for row in records if row['event'] == 'run'] == [True, True]
    for row in records:
        # The fake server cannot measure live residency or latency.
        for key in ['wall_ns', 'first_useful_ns', 'endpoint', 'platform', 'architecture']:
            row.pop(key, None)
    for row in records:
        print(json.dumps(row, separators=(",", ":")))
    server.shutdown()
