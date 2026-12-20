"""Opt-in Codex compatibility probe. No LiveAI instance, screen or real settings required."""
import argparse
import base64
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import queue
import secrets
import struct
import subprocess
import tempfile
import threading
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen
import zlib


def frame(color):
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data))

    pixel = bytes((237, 12, 8) if color == "RED" else (17, 40, 224))
    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">2I5B", 200, 160, 8, 2, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress((b"\0" + pixel * 200) * 160)) + chunk(b"IEND", b"")
    return base64.b64encode(png).decode("ascii")


# Stateless HTTP fixture. All tool results are synthetic, including the screenshot.
class Fixture(BaseHTTPRequestHandler):
    tools = {
        "memory_read": "Read the test preference.",
        "capture_screen": "Return the test image.",
        "wait_for_event": "Wait up to two seconds for a test event.",
        "set_volume": "Set the test volume from 0 to 100.",
    }

    def log_message(self, *args):
        pass

    def reply(self, code, body=None):
        data = json.dumps(body).encode() if body else b""
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self.reply(405)

    def do_POST(self):
        if self.headers.get("Authorization") != "Bearer " + self.server.token:
            return self.reply(401)
        if self.path != "/mcp" or self.headers.get("Origin"):
            return self.reply(403)
        size = int(self.headers.get("Content-Length", 0))
        if not 0 < size < 65536:
            return self.reply(400)
        request = json.loads(self.rfile.read(size))
        method, params = request["method"], request.get("params", {})
        if "id" not in request:
            return self.reply(202)
        response = {"jsonrpc": "2.0", "id": request["id"]}
        if method == "initialize":
            response["result"] = {
                "protocolVersion": params["protocolVersion"], "capabilities": {"tools": {}},
                "serverInfo": {"name": "liveai_probe", "version": "0.1"},
            }
        elif method == "tools/list":
            descriptors = []
            for name, description in self.tools.items():
                schema = {"type": "object", "properties": {}, "additionalProperties": False}
                if name == "set_volume":
                    schema.update(properties={"volume": {"type": "integer", "minimum": 0, "maximum": 100}},
                                  required=["volume"])
                descriptors.append({"name": name, "description": description, "inputSchema": schema})
            response["result"] = {"tools": descriptors}
        elif method == "tools/call":
            response["result"] = self.call(params["name"], params.get("arguments", {}))
        elif method == "ping":
            response["result"] = {}
        else:
            response["error"] = {"code": -32601, "message": "Unknown method"}
        self.reply(200, response)

    def call(self, name, args):
        text, error = "denied", True
        if self.server.active:
            if name == "capture_screen":
                return {"content": [{"type": "image", "mimeType": "image/png", "data": frame("RED")}]}
            if name == "memory_read":
                text, error = self.server.word, False
            if name == "wait_for_event":
                try:
                    text, error = self.server.events.get(timeout=2), False
                except queue.Empty:
                    text, error = "timeout", False
            if name == "set_volume" and set(args) == {"volume"}:
                value = args["volume"]
                if type(value) is int and 0 <= value <= 100:
                    self.server.volume = value
                    text, error = "updated", False
        return {"content": [{"type": "text", "text": text}], "isError": error}


@contextmanager
def app_server(exe, folder, token):
    process = subprocess.Popen(
        [str(exe), "app-server"], cwd=folder, env={**os.environ, "LIVEAI_PROBE_KEY": token},
        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, encoding="utf-8",
    )
    messages = queue.Queue()

    def read():
        for line in process.stdout:
            messages.put(json.loads(line))
        messages.put(None)

    def send(**message):
        process.stdin.write(json.dumps({"jsonrpc": "2.0", **message}) + "\n")
        process.stdin.flush()

    def receive(deadline):
        while True:
            msg = messages.get(timeout=max(0, deadline - time.monotonic()))
            if msg is None:
                raise RuntimeError("Codex exited")
            if "method" in msg and "id" in msg:
                send(id=msg["id"], error={"code": -32601, "message": "Unavailable in probe"})
            else:
                return msg

    def rpc(method, **params):
        number = secrets.randbits(30)
        send(id=number, method=method, params=params)
        deadline = time.monotonic() + 45
        while True:
            msg = receive(deadline)
            if msg.get("id") == number:
                if "error" in msg:
                    raise RuntimeError(msg["error"]["message"].replace(token, "***"))
                return msg["result"]

    threading.Thread(target=read, daemon=True).start()
    try:
        rpc("initialize", clientInfo={"name": "liveai_probe", "version": "0.1"},
            capabilities={"experimentalApi": True})
        send(method="initialized")
        yield rpc, receive
    finally:
        process.stdin.close()
        try:
            process.wait(5)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()


def probe(host, folder, rpc, receive, live):
    url = f"http://127.0.0.1:{host.server_port}/mcp"
    try:
        urlopen(Request(url, data=b"{}"), timeout=2)
        raise AssertionError("Unauthenticated request accepted")
    except HTTPError as e:
        assert e.code == 401

    def start(tools):
        config = {"memories.generate_memories": False, "memories.use_memories": False, "web_search": "disabled"}
        if tools:
            config["mcp_servers"] = {"liveai_probe": {
                "url": url, "bearer_token_env_var": "LIVEAI_PROBE_KEY", "enabled_tools": list(tools),
            }}
        result = rpc("thread/start", cwd=folder, ephemeral=True, sandbox="read-only",
                     approvalPolicy="never", config=config)
        assert result["thread"]["ephemeral"]
        return result["thread"]["id"]

    def call(thread, tool, **args):
        return rpc("mcpServer/tool/call", threadId=thread, server="liveai_probe", tool=tool, arguments=args)

    def blocked(thread, tool, reason):
        try:
            call(thread, tool)
        except RuntimeError as e:
            if reason not in str(e):
                raise
        else:
            raise AssertionError(f"{tool} was accessible")

    project = Path(folder, "AGENTS.md")

    def update_prompt():
        code = secrets.token_hex(4)
        project.write_text(f"Project code is {code}. Use no tools, files, commands or external services. "
                           "On a synthetic observation, classify its solid color. Use NOTIFY for RED, otherwise "
                           "SILENT. Return project code, color, action and the preferred word.", encoding="utf-8")
        return code

    original = update_prompt()
    main = start(Fixture.tools)
    assert call(main, "memory_read")["content"][0]["text"] == "PINE"
    assert call(main, "capture_screen")["content"][0]["data"] == frame("RED")
    assert not call(main, "set_volume", volume=35)["isError"]
    assert call(main, "set_volume", volume=101)["isError"] and host.volume == 35
    host.active = False
    assert call(main, "capture_screen")["isError"]
    host.active = True
    threading.Timer(0.4, host.events.put, args=("changed",)).start()
    assert call(main, "wait_for_event")["content"][0]["text"] == "changed"
    assert call(main, "wait_for_event")["content"][0]["text"] == "timeout"
    blocked(start([]), "memory_read", "unknown MCP server")
    limited = start(["memory_read"])
    blocked(limited, "capture_screen", "disabled")
    host.word = "MINT"
    assert call(limited, "memory_read")["content"][0]["text"] == "MINT"
    assert call(main, "memory_read")["content"][0]["text"] == "MINT"
    print("PASS  auth, image, mock settings, revocation, wait, timeout, scope and updated preference")
    if not live:
        return

    fields = ["project", "color", "action", "word"]
    schema = {"type": "object", "properties": {k: {"type": "string"} for k in fields},
              "required": fields, "additionalProperties": False}

    def observe(thread, project_code, color, word):
        started = time.monotonic()
        event = {"name": "liveai_observation", "retain": False, "output": [
            {"type": "input_text", "text": f"Synthetic observation. Preferred word is {word}."},
            {"type": "input_image", "image_url": "data:image/png;base64," + frame(color)},
        ]}
        turn = rpc("turn/start", threadId=thread, input=[], toolOutput=event, outputSchema=schema, effort="low")
        result = None
        while True:
            msg = receive(started + 100)
            p = msg.get("params", {})
            if p.get("threadId") != thread:
                continue
            if msg.get("method") == "item/completed" and p["item"]["type"] == "agentMessage":
                result = p["item"]["text"]
            if msg.get("method") == "turn/completed" and p["turn"]["id"] == turn["turn"]["id"]:
                assert p["turn"]["status"] == "completed", p["turn"]["status"]
                break
        expected = dict(project=project_code, color=color, action="NOTIFY" if color == "RED" else "SILENT", word=word)
        assert result and json.loads(result) == expected, (result, expected)
        print(f"PASS  {color} {expected['action']} {word} {time.monotonic() - started:.1f}s")

    observe(main, original, "RED", "PINE")
    changed = update_prompt()
    observe(main, original, "BLUE", "MINT")
    observe(main, original, "RED", "MINT")
    observe(start([]), changed, "BLUE", "ORANGE")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe", type=Path, help="Path to the Codex executable bundled with Desktop")
    parser.add_argument("--live", action="store_true", help="Also send four synthetic model turns using signed-in Codex")
    args = parser.parse_args()
    if not __debug__:
        parser.error("Assertions are required. Run without Python optimization.")
    with tempfile.TemporaryDirectory(prefix="LiveAI-probe-") as root, ThreadingHTTPServer(("127.0.0.1", 0), Fixture) as server:
        server.active, server.token, server.word = True, secrets.token_urlsafe(), "PINE"
        server.events = queue.Queue()
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            with app_server(args.exe.resolve(strict=True), root, server.token) as client:
                probe(server, root, *client, args.live)
        finally:
            server.shutdown()
