from __future__ import annotations

import asyncio
import os
import sys
from pathlib import Path

import decky

PLUGIN_DIR = Path(__file__).resolve().parent
if str(PLUGIN_DIR) not in sys.path:
    sys.path.insert(0, str(PLUGIN_DIR))

from backend.config import SettingsStore  # noqa: E402
from backend.service import SecondaryService  # noqa: E402
from backend.state import StateStore  # noqa: E402


def _settings_dir() -> str:
    value = getattr(decky, "DECKY_PLUGIN_SETTINGS_DIR", "") or ""
    if value:
        Path(value).mkdir(parents=True, exist_ok=True)
        return value
    fallback = Path.home() / ".config" / "shotmerge-secondary"
    fallback.mkdir(parents=True, exist_ok=True)
    return str(fallback)


def _runtime_dir() -> str:
    value = getattr(decky, "DECKY_PLUGIN_RUNTIME_DIR", "") or ""
    if value:
        Path(value).mkdir(parents=True, exist_ok=True)
        return value
    fallback = Path.home() / ".local" / "share" / "shotmerge-secondary"
    fallback.mkdir(parents=True, exist_ok=True)
    return str(fallback)


class Plugin:
    def __init__(self) -> None:
        self._service: SecondaryService | None = None

    async def _main(self) -> None:
        settings = SettingsStore(_settings_dir())
        state = StateStore(os.path.join(_runtime_dir(), "upload-state.db"))
        self._service = SecondaryService(settings, state)
        await self._service.start()
        decky.logger.info("ShotMerge secondary started")

    async def _unload(self) -> None:
        if self._service is not None:
            try:
                await self._service.stop()
            except Exception as exc:
                decky.logger.error(f"ShotMerge secondary stop failed: {exc}")
            self._service = None
        decky.logger.info("ShotMerge secondary stopped")

    async def _uninstall(self) -> None:
        # 只停任务；状态库留在 Decky runtime 目录，卸载器会处理。
        await self._unload()

    # ---- 前端 API ----

    async def get_status(self) -> dict:
        if self._service is None:
            return {
                "configured": False,
                "paused": True,
                "pending": 0,
                "queued": 0,
                "last_error": "插件尚未启动",
            }
        return self._service.status()

    async def get_config(self) -> dict:
        if self._service is None:
            return {}
        return self._service.get_config()

    async def update_config(self, config: dict) -> dict:
        if self._service is None:
            return {"ok": False, "message": "插件尚未启动"}
        try:
            return await self._service.update_config(config or {})
        except Exception as exc:
            decky.logger.error(f"更新配置失败：{exc}")
            return {"ok": False, "message": str(exc)}

    async def set_paused(self, paused: bool) -> bool:
        if self._service is None:
            return True
        return await self._service.set_paused(bool(paused))

    async def test_connection(self) -> dict:
        if self._service is None:
            return {"ok": False, "message": "插件尚未启动"}
        return await self._service.test_connection()

    async def manual_upload(self) -> dict:
        if self._service is None:
            return {"ok": False, "queued": 0}
        return await self._service.manual_upload()

    async def rescan(self) -> dict:
        if self._service is None:
            return {"ok": False, "queued": 0}
        queued = await self._service.scan_initial()
        return {"ok": True, "queued": queued}

    async def notify_game_exit(self, appid: int, app_name: str | None = None) -> dict:
        if self._service is None:
            return {"ok": False, "queued": 0, "pending": 0}
        return await self._service.notify_game_exit(appid, app_name)

    async def verify_uploaded(self) -> dict:
        if self._service is None:
            return {"ok": False, "checked": 0, "missing": 0, "errors": 0}
        return await self._service.verify_uploaded()

    async def requeue_host_missing(self) -> dict:
        if self._service is None:
            return {"ok": False, "queued": 0}
        return await self._service.requeue_host_missing()

    async def delete_host_missing(self) -> dict:
        if self._service is None:
            return {"ok": False, "deleted": 0, "errors": 0}
        return await self._service.delete_host_missing()

    # ---- 本机副本相册（仅在页面打开期间启动临时图片服务器） ----

    async def open_album(self) -> dict:
        if self._service is None:
            return {"ok": False, "need_config": True, "message": "插件尚未启动"}
        return await self._service.open_album()

    async def close_album(self) -> dict:
        if self._service is None:
            return {"ok": True}
        return await self._service.close_album()

    async def delete_album_items(self, paths: list[str]) -> dict:
        if self._service is None:
            return {"ok": False, "deleted": 0, "errors": 0}
        return await self._service.delete_album_items(paths or [])
