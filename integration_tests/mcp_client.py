"""Minimal MCP client (Streamable HTTP) for calling the router's tools. Standard library only."""

from __future__ import annotations

import itertools
import json
import urllib.error
import urllib.request
from dataclasses import dataclass
from typing import Any

PROTOCOL_VERSION = "2025-06-18"
_ids = itertools.count(1)


@dataclass
class ToolResult:
    ok: bool                # False when the tool reported an error (isError) or the call failed
    data: Any               # parsed JSON result, or the error text
    raw: dict | str | None = None

    def __repr__(self) -> str:
        return f"ToolResult(ok={self.ok}, data={str(self.data)[:300]!r})"


class McpClient:
    def __init__(self, url: str, token: str | None = None, timeout: float = 30):
        self.url, self.token, self.timeout = url, token, timeout
        self.session: str | None = None

    def _post(self, payload: dict) -> tuple[int, list[dict], str]:
        headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream",
                   "MCP-Protocol-Version": PROTOCOL_VERSION}
        if self.token:
            headers["Authorization"] = f"Bearer {self.token}"
        if self.session:
            headers["Mcp-Session-Id"] = self.session
        req = urllib.request.Request(self.url, json.dumps(payload).encode(), headers)
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as r:
                self.session = r.headers.get("Mcp-Session-Id") or self.session
                text = r.read().decode()
                status = r.status
        except urllib.error.HTTPError as e:
            return e.code, [], e.read().decode()
        if not text.strip():
            return status, [], text
        if text.lstrip().startswith("{"):
            return status, [json.loads(text)], text
        msgs = [json.loads(line[5:]) for line in text.splitlines() if line.startswith("data:") and line[5:].strip()]
        return status, msgs, text

    def initialize(self) -> None:
        status, msgs, text = self._post({"jsonrpc": "2.0", "id": next(_ids), "method": "initialize", "params": {
            "protocolVersion": PROTOCOL_VERSION, "capabilities": {},
            "clientInfo": {"name": "uniskv2-integration-tests", "version": "1.0"}}})
        if status != 200 or not msgs or "result" not in msgs[-1]:
            raise RuntimeError(f"MCP initialize failed: HTTP {status} {text[:300]}")
        self._post({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def list_tools(self) -> list[str]:
        if not self.session:
            self.initialize()
        _, msgs, _ = self._post({"jsonrpc": "2.0", "id": next(_ids), "method": "tools/list", "params": {}})
        return [t["name"] for t in msgs[-1]["result"]["tools"]]

    def call(self, tool: str, args: dict | None = None) -> ToolResult:
        if not self.session:
            self.initialize()
        status, msgs, text = self._post({"jsonrpc": "2.0", "id": next(_ids), "method": "tools/call",
                                         "params": {"name": tool, "arguments": args or {}}})
        if status != 200 or not msgs:
            return ToolResult(False, f"HTTP {status}: {text[:500]}", text)
        msg = msgs[-1]
        if "error" in msg:
            return ToolResult(False, msg["error"].get("message", msg["error"]), msg)
        result = msg["result"]
        texts = [c.get("text", "") for c in result.get("content", []) if c.get("type") == "text"]
        if result.get("isError"):
            return ToolResult(False, " ".join(texts), result)
        if "structuredContent" in result and result["structuredContent"] is not None:
            data = result["structuredContent"]
            data = data.get("result", data) if isinstance(data, dict) and set(data) == {"result"} else data
            return ToolResult(True, data, result)
        joined = "".join(texts)
        try:
            return ToolResult(True, json.loads(joined) if joined else None, result)
        except json.JSONDecodeError:
            return ToolResult(True, joined, result)


def call(url: str, token: str | None, tool: str, args: dict | None = None) -> ToolResult:
    return McpClient(url, token).call(tool, args)
