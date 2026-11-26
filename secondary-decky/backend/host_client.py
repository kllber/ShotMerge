from __future__ import annotations

import json
import urllib.error
import urllib.request
from typing import Any
from urllib.parse import quote

from .config import PluginConfig


class HostError(Exception):
    def __init__(self, message: str, status: int | None = None, body: Any = None):
        super().__init__(message)
        self.status = status
        self.body = body


class HostClient:
    """主机 Kestrel 的最小 HTTP 客户端；只用标准库，阻塞调用由上层 to_thread 包裹。"""

    def __init__(self, config: PluginConfig, timeout: float = 20.0):
        self.config = config
        self.timeout = timeout
        self.base_url = config.base_url.rstrip("/")
        self.token = config.token
        self.device_name = config.device_name

    def _request(
        self,
        method: str,
        path: str,
        data: bytes | None = None,
        headers: dict[str, str] | None = None,
    ) -> tuple[int, Any, dict[str, str]]:
        url = self.base_url + path
        request_headers = {"X-Token": self.token}
        if headers:
            request_headers.update(headers)
        request = urllib.request.Request(
            url, data=data, headers=request_headers, method=method
        )

        try:
            with urllib.request.urlopen(request, timeout=self.timeout) as response:
                raw = response.read()
                payload = self._parse(raw)
                return response.status, payload, dict(response.headers)
        except urllib.error.HTTPError as exc:
            raw = exc.read()
            payload = self._parse(raw)
            try:
                exc.close()
            except Exception:
                pass
            raise HostError(
                f"HTTP {exc.code} {path}: {payload or exc.reason}",
                status=exc.code,
                body=payload,
            ) from exc
        except urllib.error.URLError as exc:
            raise HostError(f"无法连接主机：{exc.reason}") from exc
        except TimeoutError as exc:
            raise HostError("连接主机超时") from exc

    @staticmethod
    def _parse(raw: bytes) -> Any:
        if not raw:
            return None
        try:
            return json.loads(raw.decode("utf-8"))
        except Exception:
            return raw.decode("utf-8", errors="replace")

    def ping(self) -> dict[str, Any]:
        status, payload, _ = self._request("GET", "/v1/ping")
        if status != 200:
            raise HostError(f"ping 失败：HTTP {status}", status=status, body=payload)
        return payload if isinstance(payload, dict) else {"raw": payload}

    def manifest(
        self,
        app_id: int,
        app_name: str,
        files: list[dict[str, Any]],
    ) -> dict[str, Any]:
        body = json.dumps(
            {
                "appId": int(app_id),
                "appName": app_name or "",
                "deviceName": self.device_name,
                "files": files,
            },
            ensure_ascii=False,
        ).encode("utf-8")
        status, payload, _ = self._request(
            "POST", "/v1/manifest", body, {"Content-Type": "application/json"}
        )
        if status != 200 or not isinstance(payload, dict):
            raise HostError(f"manifest 失败：HTTP {status}", status=status, body=payload)
        return payload

    def exclusions(self) -> list[str]:
        status, payload, _ = self._request("GET", "/v1/exclusions")
        if status != 200:
            raise HostError(f"获取排除名单失败：HTTP {status}", status=status, body=payload)
        rows = payload.get("excluded", []) if isinstance(payload, dict) else []
        names: list[str] = []
        for row in rows:
            name = row.get("name") if isinstance(row, dict) else row
            if isinstance(name, str) and name.strip():
                names.append(name.strip())
        return names

    def head(self, file_id: str) -> int:
        """返回已收到字节数；404 视为 0。"""
        try:
            status, payload, headers = self._request(
                "HEAD", "/v1/file/" + quote(file_id, safe="")
            )
        except HostError as exc:
            if exc.status == 404:
                return 0
            raise
        if status != 206:
            return 0
        try:
            value = headers.get("X-Received") or headers.get("x-received") or "0"
            return max(0, int(value))
        except (TypeError, ValueError):
            return 0

    def put(self, file_id: str, chunk: bytes, start: int, end: int, total: int) -> tuple[int, Any]:
        status, payload, _ = self._request(
            "PUT",
            "/v1/file/" + quote(file_id, safe=""),
            chunk,
            {
                "Content-Type": "application/octet-stream",
                "Content-Range": f"bytes {start}-{end - 1}/{total}",
            },
        )
        return status, payload
