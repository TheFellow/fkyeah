import json
import socket
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request


def request(path, data=None):
    body = None if data is None else json.dumps(data).encode()
    with urllib.request.urlopen(url + path, data=body, timeout=5) as response:
        return json.load(response)


def until(read):
    for _ in range(100):
        try:
            result = read()
            if result:
                return result
        except urllib.error.URLError as exc:
            if isinstance(exc, urllib.error.HTTPError):
                raise
        time.sleep(0.05)
    raise AssertionError("Timed out waiting for fixture")


with socket.socket() as sock:
    sock.bind(("127.0.0.1", 0))
    port = sock.getsockname()[1]
url = f"http://127.0.0.1:{port}/pipelines"
server = subprocess.Popen([sys.argv[1], "serve", "--port", str(port), "--provider-auth", "cli"])
try:
    dot = ('digraph Controls { start [shape=Mdiamond] end [shape=Msquare] '
           'agent [type="coding_agent", llm_model="gpt-6-astra", codex_app_server=true] '
           'start -> agent -> end }')
    run = until(lambda: request("", {"dot": dot, "simulate": False}))
    path = "/" + run["id"]
    turn = until(lambda: request(path + "/turns"))[0]
    assert turn == {"turnId": "turn", "node": "agent"}
    events = []

    def stream():
        with urllib.request.urlopen(url + path + "/events", timeout=10) as response:
            for line in response:
                if line.startswith(b"data: "):
                    events.append(json.loads(line[6:]))

    reader = threading.Thread(target=stream, daemon=True)
    reader.start()
    prefix = path + "/turns/turn"
    approvals = until(lambda: request(prefix + "/approvals"))
    assert approvals[0]["details"]["command"] == "fixture"
    request(prefix + "/approvals/130/decline", {})
    assert request(prefix + "/approvals") == []
    request(prefix + "/steer", {"text": "new guidance"})
    request(prefix + "/interrupt", {})
    state = until(lambda: (r if (r := request(path))["status"] == "failed" else None))
    assert "interrupted" in state["failure_reason"]
    assert request(path + "/turns") == []
    reader.join(5)
    assert any(e.get("method") == "turn/completed" for e in events)
finally:
    server.terminate()
    server.wait(timeout=5)
