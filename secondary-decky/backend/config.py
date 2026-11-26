from __future__ import annotations

import json
import os
import socket
from dataclasses import asdict, dataclass, fields
from pathlib import Path
from typing import Any
from urllib.parse import urlparse


DEFAULT_PORT = 8765
DEFAULT_CHUNK = 4 * 1024 * 1024


@dataclass
class PluginConfig:
    """次要机配置。只保存连接信息和截图目录，不保存任何主机侧数据。"""

    host: str = ""
    port: int = DEFAULT_PORT
    token: str = ""
    device_name: str = ""
    screenshot_root: str = ""
    auto_upload: bool = True
    paused: bool = False
    upload_concurrency: int = 1
    chunk_size: int = DEFAULT_CHUNK
    scan_on_start: bool = True

    @property
    def configured(self) -> bool:
        return bool(self.host.strip() and self.port and self.token.strip() and self.screenshot_root.strip())

    @property
    def base_url(self) -> str:
        host = self.host.strip().rstrip("/")
        if "://" not in host:
            host = "http://" + host
        parsed = urlparse(host)
        if parsed.port:
            host = f"{parsed.scheme}://{parsed.hostname}"
        return f"{host}:{self.port}"

    def public(self) -> dict[str, Any]:
        return asdict(self)


def _default_device_name() -> str:
    try:
        value = socket.gethostname().strip()
    except Exception:
        value = ""
    return value or "SteamOS 掌机"


def _clamp_int(value: Any, default: int, minimum: int, maximum: int) -> int:
    try:
        number = int(value)
    except (TypeError, ValueError):
        return default
    return max(minimum, min(maximum, number))


def _clean_host(value: Any) -> str:
    text = str(value or "").strip()
    if not text:
        return ""
    if "://" in text:
        parsed = urlparse(text)
        return (parsed.hostname or "").strip()
    # 允许用户误填 host:port；端口以单独字段为准。
    if text.count(":") == 1 and text.rsplit(":", 1)[1].isdigit():
        return text.rsplit(":", 1)[0].strip()
    return text


def _clean_root(value: Any) -> str:
    text = str(value or "").strip().strip('"')
    if not text:
        return ""
    return os.path.abspath(os.path.expanduser(text))


class SettingsStore:
    """config.json，使用临时文件 + 原子替换。"""

    def __init__(self, settings_dir: str):
        self.dir = Path(settings_dir)
        self.path = self.dir / "config.json"
        self._config = PluginConfig()
        self._load()

    @property
    def config(self) -> PluginConfig:
        return self._config

    def _load(self) -> None:
        try:
            if self.path.exists():
                data = json.loads(self.path.read_text(encoding="utf-8"))
                if isinstance(data, dict):
                    self._config = self._from_dict(data)
        except Exception:
            self._config = PluginConfig()
        if not self._config.device_name:
            self._config.device_name = _default_device_name()

    def _from_dict(self, data: dict[str, Any]) -> PluginConfig:
        config = PluginConfig()
        for item in fields(PluginConfig):
            if item.name in data:
                setattr(config, item.name, data[item.name])
        return self._sanitize(config)

    def _sanitize(self, config: PluginConfig) -> PluginConfig:
        config.host = _clean_host(config.host)
        config.port = _clamp_int(config.port, DEFAULT_PORT, 1, 65535)
        config.token = str(config.token or "").strip()
        config.device_name = str(config.device_name or "").strip() or _default_device_name()
        config.screenshot_root = _clean_root(config.screenshot_root)
        config.auto_upload = bool(config.auto_upload)
        config.paused = bool(config.paused)
        config.upload_concurrency = _clamp_int(config.upload_concurrency, 1, 1, 2)
        config.chunk_size = _clamp_int(config.chunk_size, DEFAULT_CHUNK, 1024 * 1024, DEFAULT_CHUNK)
        config.scan_on_start = bool(config.scan_on_start)
        return config

    def update(self, data: dict[str, Any]) -> PluginConfig:
        current = asdict(self._config)
        current.update({k: v for k, v in (data or {}).items() if k in current})
        self._config = self._sanitize(PluginConfig(**current))
        self.save()
        return self._config

    def save(self) -> None:
        self.dir.mkdir(parents=True, exist_ok=True)
        payload = json.dumps(asdict(self._config), ensure_ascii=False, indent=2)
        temp = self.path.with_name(self.path.name + ".tmp")
        temp.write_text(payload, encoding="utf-8")
        os.replace(temp, self.path)
