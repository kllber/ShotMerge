from __future__ import annotations

import json
import socket
import threading

PING_PORT = 8766


class PingServer:
    """
    次要机的最小 UDP 查询响应器。

    只响应主机器点击“刷新”时发来的带 Token 的 ping；没有轮询、
    没有定时任务，空闲时只阻塞在 UDP receive 上。
    """

    def __init__(self, token: str, device_name: str):
        self._token = token.strip()
        self._device_name = device_name.strip()
        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._sock: socket.socket | None = None
        self._thread: threading.Thread | None = None

    def update(self, token: str, device_name: str) -> None:
        with self._lock:
            self._token = token.strip()
            self._device_name = device_name.strip()

    def start(self) -> bool:
        if self._thread is not None:
            return True
        if not self._token:
            return False

        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            sock.bind(("0.0.0.0", PING_PORT))
            sock.settimeout(0.5)
        except OSError:
            try:
                sock.close()
            except OSError:
                pass
            return False

        self._sock = sock
        self._stop.clear()
        self._thread = threading.Thread(
            target=self._run,
            name="shotmerge-ping",
            daemon=True,
        )
        self._thread.start()
        return True

    def stop(self) -> None:
        self._stop.set()
        sock = self._sock
        self._sock = None
        if sock is not None:
            try:
                sock.close()
            except OSError:
                pass
        thread = self._thread
        self._thread = None
        if thread is not None:
            try:
                thread.join(timeout=1.0)
            except Exception:
                pass

    def _run(self) -> None:
        while not self._stop.is_set():
            sock = self._sock
            if sock is None:
                return
            try:
                data, address = sock.recvfrom(4096)
            except socket.timeout:
                continue
            except OSError:
                return

            try:
                payload = json.loads(data.decode("utf-8"))
            except Exception:
                continue
            if not isinstance(payload, dict):
                continue
            if payload.get("type") != "shotmerge-ping":
                continue

            with self._lock:
                token = self._token
                device_name = self._device_name
            if not token or payload.get("token") != token:
                continue

            response = json.dumps(
                {
                    "type": "shotmerge-pong",
                    "device": device_name,
                },
                ensure_ascii=False,
            ).encode("utf-8")
            try:
                sock.sendto(response, address)
            except OSError:
                pass
