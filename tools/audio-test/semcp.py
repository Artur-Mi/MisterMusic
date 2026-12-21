"""Minimal client for SeMcp (the in-game MCP server): run C# in the running Space Engineers client.

The URL with its token: SEMCP_URL if set, else read from SeMcp's own config in the game's Storage folder.
It is never written anywhere by these tools.
"""
import json
import os
import sys
import urllib.request


CONFIG = os.path.expanduser("~/.config/SpaceEngineers/Storage/SeMcp.cfg")


def from_config():
    """SeMcp writes its port and secret to the game's Storage folder; they stay the same across restarts."""
    try:
        import xml.etree.ElementTree as ET
        root = ET.parse(CONFIG).getroot()
        return f"http://localhost:{root.findtext('Port')}/?token={root.findtext('SecretKey')}"
    except (OSError, ET.ParseError):
        return None


class SeMcp:
    def __init__(self, url=None):
        self.url = url or os.environ.get("SEMCP_URL") or from_config()
        if not self.url:
            sys.exit("No SeMcp address: set SEMCP_URL (http://localhost:9876/?token=...), or start the game once with "
                     "SeMcp so it writes " + CONFIG)
        self.session = None
        self.next_id = 1
        self._post({"jsonrpc": "2.0", "id": self._id(), "method": "initialize",
                    "params": {"protocolVersion": "2025-03-26", "capabilities": {},
                               "clientInfo": {"name": "mmusic-audio-test", "version": "1"}}})
        self._post({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def _id(self):
        self.next_id += 1
        return self.next_id

    def _post(self, body, timeout=60):
        headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
        if self.session:
            headers["Mcp-Session-Id"] = self.session
        req = urllib.request.Request(self.url, data=json.dumps(body).encode(), headers=headers, method="POST")
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            self.session = resp.headers.get("Mcp-Session-Id") or self.session
            text = resp.read().decode("utf-8", "replace")
        if not text.strip():
            return None
        if text.lstrip().startswith("{"):
            return json.loads(text)
        # Server-sent events: the last "data:" line holds the response.
        data = [line[5:].strip() for line in text.splitlines() if line.startswith("data:")]
        return json.loads(data[-1]) if data else None

    def run(self, code, class_body=None, usings=None, target="main", timeout=60):
        """Run a C# script; returns its Console output. Raises on a compile or runtime error."""
        args = {"code": code, "target": target}
        if class_body:
            args["class_body"] = class_body
        if usings:
            args["usings"] = usings
        r = self._post({"jsonrpc": "2.0", "id": self._id(), "method": "tools/call",
                        "params": {"name": "execute_code", "arguments": args}}, timeout=timeout)
        if "error" in r:
            raise RuntimeError(r["error"])
        result = r["result"]
        text = "".join(c.get("text", "") for c in result.get("content", []) if c.get("type") == "text")
        if result.get("isError"):
            raise RuntimeError(text)
        return text


if __name__ == "__main__":
    # python3 semcp.py 'Console.WriteLine(MySession.Static != null);'
    print(SeMcp().run(sys.argv[1] if len(sys.argv) > 1 else sys.stdin.read()))
