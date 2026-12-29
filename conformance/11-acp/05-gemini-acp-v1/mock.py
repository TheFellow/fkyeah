#!/usr/bin/env python3
"""Exercise the ACP v1 wire contract used by agy without a Google login."""
import json
import os
import sys


def read():
    return json.loads(input())


def send(**message):
    print(json.dumps({"jsonrpc": "2.0", **message}), flush=True)


assert "GEMINI_API_KEY" not in os.environ and "GOOGLE_API_KEY" not in os.environ
assert sys.argv[1:] == ["acp", "--sandbox"]
request = read()
assert request["method"] == "initialize" and request["params"]["protocolVersion"] == 1
send(id=request["id"], result={"protocolVersion": 1, "agentCapabilities": {}})
request = read()
assert request["method"] == "session/new" and request["params"]["mcpServers"] == []
send(id=request["id"], result={"sessionId": "server-session"})
request = read()
assert request["method"] == "session/prompt"
assert request["params"]["sessionId"] == "server-session"
send(id=95, method="session/request_permission", params={
    "sessionId": "server-session",
    "options": [{"kind": "allow_once", "optionId": "approved"}],
})
decision = read()["result"]["outcome"]
assert decision == {"outcome": "selected", "optionId": "approved"}
for chunk in ("ACP ", "works"):
    send(method="session/update", params={"sessionId": "server-session", "update": {
        "sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": chunk},
    }})
send(id=request["id"], result={"stopReason": "end_turn"})
