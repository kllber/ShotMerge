from __future__ import annotations

import asyncio
import hashlib
import itertools
import logging
import os
import time
from typing import Any

from .album import AlbumServer, image_url
from .config import PluginConfig, SettingsStore
from .host_client import HostClient, HostError
from .ping import PingServer
from .protocol import Screenshot, parse_screenshot, scan_directory
from .state import FileRecord, StateStore
from .watcher import InotifyWatcher

try:  # 在 Decky 里是真实模块；本地测试时允许不存在。
    import decky
except Exception:  # pragma: no cover - 本地测试/非 Decky 环境
    decky = None


LOG = logging.getLogger("shotmerge.secondary")
PRIORITY_GAME_EXIT = 0
PRIORITY_MANUAL = 10
PRIORITY_NORMAL = 100
MAX_RETRY = 6
CHUNK_MIN = 1024 * 1024


def sha256_file(path: str) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        while True:
            block = handle.read(1024 * 1024)
            if not block:
                break
            digest.update(block)
    return digest.hexdigest()


class SecondaryService:
    """
    次要机业务核心。

    设计边界：
    - 只读截图目录，绝不移动/改名/删除；
    - 只入队、算哈希、上传；
    - 上传状态持久化到 SQLite，插件重载后可继续；
    - 游戏退出事件只通过前端调用 `notify_game_exit` 进入，不碰游戏进程。
    """

    def __init__(self, settings: SettingsStore, state: StateStore):
        self.settings = settings
        self.state = state
        self.config: PluginConfig = settings.config
        self._host: HostClient | None = None
        self._ping: PingServer | None = None
        self._watcher: InotifyWatcher | None = None
        self._album: AlbumServer | None = None
        self._watch_error = ""
        self._scan_total = 0
        self._scan_valid = 0
        self._scan_skipped = 0
        self._scan_at = 0.0
        self._scan_error = ""
        self._queue: asyncio.PriorityQueue[tuple[int, int, str]] = asyncio.PriorityQueue()
        self._seq = itertools.count()
        self._queued: dict[str, int] = {}
        self._event_paths: set[str] = set()
        self._event_task: asyncio.Task[Any] | None = None
        self._workers: list[asyncio.Task[Any]] = []
        self._retry_tasks: set[asyncio.Task[Any]] = set()
        self._path_locks: dict[str, asyncio.Lock] = {}
        self._app_names: dict[int, str] = {}
        self._excluded: set[str] = set()
        self._excluded_at = 0.0
        self._stopping = False
        self._resume = asyncio.Event()
        self._current_file = ""
        self._last_error = ""

    # ---------------------------------------------------------------- lifecycle

    async def start(self) -> None:
        self.state.reset_inflight()
        self.config = self.settings.config
        self._host = HostClient(self.config) if self.config.configured else None
        self._sync_ping_server()
        if not self.config.paused:
            self._resume.set()
        for _ in range(self.config.upload_concurrency):
            self._workers.append(asyncio.create_task(self._worker()))

        await self._refresh_exclusions(force=True)
        self._prune_outside_root()
        self._start_watcher()
        if self.config.scan_on_start and self.config.screenshot_root:
            await self.scan_initial()
        await self._emit_status()

    async def stop(self) -> None:
        self._stopping = True
        self._resume.set()
        self._stop_watcher()
        self._stop_ping_server()
        if self._event_task is not None:
            self._event_task.cancel()
            self._event_task = None
        for task in self._retry_tasks:
            task.cancel()
        self._retry_tasks.clear()
        for worker in self._workers:
            worker.cancel()
        if self._workers:
            await asyncio.gather(*self._workers, return_exceptions=True)
        self._workers.clear()
        await self.close_album()
        self.state.close()

    def _log_info(self, message: str) -> None:
        try:
            if decky is not None:
                decky.logger.info(message)
                return
        except Exception:
            pass
        LOG.info(message)

    def _log_warn(self, message: str) -> None:
        try:
            if decky is not None:
                decky.logger.warning(message)
                return
        except Exception:
            pass
        LOG.warning(message)

    def _log_error(self, message: str) -> None:
        try:
            if decky is not None:
                decky.logger.error(message)
                return
        except Exception:
            pass
        LOG.error(message)

    # ---------------------------------------------------------------- config

    def get_config(self) -> dict[str, Any]:
        return self.config.public()

    async def update_config(self, data: dict[str, Any]) -> dict[str, Any]:
        old = self.config
        self.config = self.settings.update(data or {})
        self._host = HostClient(self.config) if self.config.configured else None
        self._sync_ping_server()

        if self.config.paused:
            self._resume.clear()
        else:
            self._resume.set()

        if old.screenshot_root != self.config.screenshot_root:
            await self.close_album()
            self._stop_watcher()
            await self._reset_queue_for_root_change()
            self._start_watcher()
            if self.config.scan_on_start and self.config.screenshot_root:
                await self.scan_initial()
        elif old.scan_on_start != self.config.scan_on_start:
            self._stop_watcher()
            self._start_watcher()
            if self.config.scan_on_start and self.config.screenshot_root:
                await self.scan_initial()

        if old.host != self.config.host or old.port != self.config.port or old.token != self.config.token:
            self._excluded_at = 0.0
            await self._refresh_exclusions(force=True)
            # 新主机配置下，之前失败的项重新尝试。
            for record in self.state.pending():
                self._enqueue(record.path, PRIORITY_NORMAL)

        if not old.auto_upload and self.config.auto_upload:
            for record in self.state.pending():
                self._enqueue(record.path, PRIORITY_NORMAL)

        if old.upload_concurrency != self.config.upload_concurrency:
            await self._restart_workers()

        self._last_error = ""
        await self._emit_status()
        return {"ok": True, "config": self.get_config()}

    async def set_paused(self, paused: bool) -> bool:
        self.config = self.settings.update({"paused": bool(paused)})
        if self.config.paused:
            self._resume.clear()
        else:
            self._resume.set()
        await self._emit_status()
        return self.config.paused

    async def test_connection(self) -> dict[str, Any]:
        if not self.config.host or not self.config.token:
            return {"ok": False, "message": "请先填写主机地址和令牌"}
        client = HostClient(self.config)
        try:
            result = await asyncio.to_thread(client.ping)
            return {"ok": True, "message": "连接成功", "info": result}
        except Exception as exc:
            self._last_error = str(exc)
            return {"ok": False, "message": str(exc)}

    # ---------------------------------------------------------------- local album

    async def open_album(self) -> dict[str, Any]:
        """打开本机副本相册：只在用户点击入口时启动临时图片服务器。"""
        return await asyncio.to_thread(self._open_album_sync)

    def _open_album_sync(self) -> dict[str, Any]:
        root = os.path.abspath(self.config.screenshot_root) if self.config.screenshot_root else ""
        if not root or not os.path.isdir(root):
            self._close_album_sync()
            return {
                "ok": False,
                "need_config": True,
                "message": "还没有设置本机副本截图目录，请先进入「完整控制面板 → 截图目录」设置。",
            }

        self._close_album_sync()
        server = AlbumServer(root)
        try:
            base_url = server.start()
        except Exception as exc:
            self._log_warn(f"本机相册图片服务器启动失败：{exc}")
            return {"ok": False, "need_config": False, "message": f"相册服务启动失败：{exc}"}

        # 先登记再扫描：如果用户扫描期间关闭页面，close_album 能停掉这个 server。
        self._album = server
        files, total, skipped, scan_error = scan_directory(root)
        if self._album is not server:
            # 页面已经关闭/另一个相册请求替换了它，不能再把 server 挂回 service。
            return {"ok": False, "need_config": False, "message": "相册已关闭"}
        if scan_error:
            self._album = None
            server.stop()
            return {"ok": False, "need_config": False, "message": scan_error}

        items: list[dict[str, Any]] = []
        for item in files:
            try:
                stat = os.stat(item.path)
            except OSError:
                continue
            items.append(
                {
                    "path": item.path,
                    "name": item.name,
                    "app_id": item.app_id,
                    "size": int(stat.st_size),
                    "mtime": float(stat.st_mtime),
                    "url": image_url(base_url, root, item.path),
                }
            )

        # 新的在上、旧的在下；同一时间按文件名稳定排序。
        items.sort(key=lambda x: (-x["mtime"], x["name"]))
        self._album = server
        self._log_info(f"本机副本相册已打开：{len(items)} 张，root={root}")
        return {
            "ok": True,
            "root": root,
            "base_url": base_url,
            "items": items,
            "total": total,
            "skipped": skipped,
            "count": len(items),
        }

    async def close_album(self) -> dict[str, Any]:
        """关闭相册页面时调用：停止临时图片服务器，不留下后台线程。"""
        return await asyncio.to_thread(self._close_album_sync)

    def _close_album_sync(self) -> dict[str, Any]:
        server = self._album
        self._album = None
        if server is not None:
            server.stop()
            self._log_info("本机副本相册已关闭，图片服务器已停止")
        return {"ok": True}

    async def delete_album_items(self, paths: list[str]) -> dict[str, Any]:
        """删除本机副本原图；只允许当前截图根目录内的文件。"""
        return await asyncio.to_thread(self._delete_album_items_sync, paths)

    def _delete_album_items_sync(self, paths: list[str]) -> dict[str, Any]:
        root = os.path.realpath(self.config.screenshot_root) if self.config.screenshot_root else ""
        if not root or not os.path.isdir(root):
            return {"ok": False, "deleted": 0, "errors": 1, "message": "截图目录不可用"}

        deleted = 0
        errors = 0
        for raw in paths or []:
            candidate = os.path.realpath(os.path.abspath(str(raw)))
            try:
                inside = os.path.commonpath([root, candidate]) == root
            except (ValueError, OSError):
                inside = False
            if not inside or not os.path.isfile(candidate):
                errors += 1
                continue
            try:
                os.remove(candidate)
                deleted += 1
                record = self.state.get(str(raw))
                if record is not None:
                    self.state.mark_gone(str(raw))
            except OSError as exc:
                errors += 1
                self._last_error = f"删除本机副本失败：{exc}"

        self._log_info(f"本机副本相册删除：成功 {deleted}，失败 {errors}")
        return {"ok": errors == 0, "deleted": deleted, "errors": errors}

    # ---------------------------------------------------------------- ping

    def _sync_ping_server(self) -> None:
        """按当前 Token/设备名维护 UDP 查询响应器；只在配置变化时重建。"""
        if not self.config.token:
            self._stop_ping_server()
            return
        if self._ping is None:
            ping = PingServer(self.config.token, self.config.device_name)
            if ping.start():
                self._ping = ping
            else:
                self._log_warn("在线查询监听启动失败（UDP 8766 可能被占用）")
            return
        self._ping.update(self.config.token, self.config.device_name)

    def _stop_ping_server(self) -> None:
        ping = self._ping
        self._ping = None
        if ping is not None:
            ping.stop()

    # ---------------------------------------------------------------- exclusions

    async def _refresh_exclusions(self, force: bool = False) -> None:
        """批量拉取主机器排除名单；默认 60 秒最多一次，绝不按文件请求。"""
        if self._host is None or not self.config.configured:
            return
        now = time.time()
        if not force and now - self._excluded_at < 60:
            return
        try:
            names = await asyncio.to_thread(self._host.exclusions)
        except Exception as exc:
            # 失败也进入冷却，避免每个文件都重试网络请求。
            self._excluded_at = now - 45
            self._log_warn(f"获取主机器排除名单失败：{exc}")
            return
        self._excluded = {name.casefold() for name in names if name}
        self._excluded_at = now

    def _is_excluded(self, name: str) -> bool:
        return name.casefold() in self._excluded

    # ---------------------------------------------------------------- scan/event

    def _start_watcher(self) -> None:
        root = self.config.screenshot_root
        if not root:
            self._watch_error = "未选择截图目录"
            return
        try:
            watcher = InotifyWatcher(
                root,
                on_file=self._on_file_event_sync,
                on_delete=self._on_deleted_sync,
                on_overflow=self._on_overflow,
            )
            watcher.start()
            self._watcher = watcher
            self._watch_error = ""
        except Exception as exc:
            self._watcher = None
            self._watch_error = str(exc)
            self._log_warn(f"截图监听启动失败：{exc}")

    def _stop_watcher(self) -> None:
        watcher = self._watcher
        self._watcher = None
        if watcher is not None:
            try:
                watcher.stop()
            except Exception:
                pass

    def _on_file_event_sync(self, path: str) -> None:
        try:
            self._event_paths.add(path)
            if self._event_task is None or self._event_task.done():
                self._event_task = asyncio.get_running_loop().create_task(
                    self._drain_file_events()
                )
        except RuntimeError:
            pass

    def _on_overflow(self) -> None:
        try:
            asyncio.get_running_loop().create_task(self.scan_initial())
        except RuntimeError:
            pass

    def _on_deleted_sync(self, path: str) -> None:
        self._event_paths.discard(path)
        self._queued.pop(path, None)
        record = self.state.get(path)
        if record is not None and record.status in (
            "pending", "uploading", "failed", "host_missing", "invalid"
        ):
            self.state.mark_gone(path)
        try:
            asyncio.get_running_loop().create_task(self._emit_status())
        except RuntimeError:
            pass

    def _prune_missing_pending(self) -> None:
        """本地删除后把旧 pending/failed 清掉，避免任务永远卡住。"""
        for record in list(self.state.pending()) + list(self.state.invalid()):
            if not os.path.isfile(record.path):
                self._queued.pop(record.path, None)
                self.state.mark_gone(record.path)

    def _is_under_root(self, path: str) -> bool:
        root = os.path.abspath(self.config.screenshot_root) if self.config.screenshot_root else ""
        if not root:
            return False
        try:
            candidate = os.path.abspath(path)
            return os.path.commonpath([root, candidate]) == root
        except (ValueError, OSError):
            return False

    def _prune_outside_root(self) -> None:
        """切换截图目录后，旧目录的待传任务必须立即失效，不能继续上传。"""
        for record in list(self.state.pending()) + list(self.state.host_missing()):
            if self._is_under_root(record.path):
                continue
            self._queued.pop(record.path, None)
            self.state.mark_gone(record.path)

    async def _reset_queue_for_root_change(self) -> None:
        self._event_paths.clear()
        if self._event_task is not None:
            self._event_task.cancel()
            self._event_task = None
        for task in self._retry_tasks:
            task.cancel()
        self._retry_tasks.clear()
        self._queue = asyncio.PriorityQueue()
        self._queued.clear()
        self.state.reset_inflight()
        self._prune_outside_root()
        await self._restart_workers()

    async def _drain_file_events(self) -> None:
        """把一波 inotify 事件合并成一次处理，避免几千张图创建几千个任务。"""
        try:
            await asyncio.sleep(1.0)
            paths = list(self._event_paths)
            self._event_paths.clear()
            for path in paths:
                if self._stopping:
                    return
                await self._register_file(path)
        finally:
            self._event_task = None
            if self._event_paths and not self._stopping:
                try:
                    self._event_task = asyncio.get_running_loop().create_task(
                        self._drain_file_events()
                    )
                except RuntimeError:
                    pass

    async def _register_file(self, path: str) -> None:
        item = parse_screenshot(path)
        if item is None:
            return
        try:
            stat = os.stat(path)
        except OSError:
            return
        record = self.state.upsert_seen(
            path=item.path,
            app_id=item.app_id,
            name=item.name,
            size=stat.st_size,
            mtime=stat.st_mtime,
        )
        if self._is_excluded(item.name):
            self.state.mark_excluded(path)
        elif stat.st_size == 0:
            self.state.mark_invalid(path, "文件为 0 字节，跳过上传")
        elif self.config.auto_upload and record.status in ("pending", "failed"):
            self._enqueue(path, PRIORITY_NORMAL)
        await self._emit_status()

    async def scan_initial(self) -> int:
        await self._refresh_exclusions()
        root = self.config.screenshot_root
        if not root:
            return 0
        try:
            files, total, skipped, scan_error = await asyncio.to_thread(
                scan_directory, root
            )
        except Exception as exc:
            self._scan_error = f"扫描失败：{exc}"
            self._watch_error = self._scan_error
            return 0

        self._scan_total = total
        self._scan_valid = len(files)
        self._scan_skipped = skipped
        self._scan_at = time.time()
        self._scan_error = scan_error
        if scan_error:
            self._watch_error = scan_error
        elif self._watcher is not None:
            self._watch_error = ""

        self._prune_missing_pending()
        self._prune_outside_root()
        queued = 0
        for item in files:
            try:
                stat = os.stat(item.path)
            except OSError:
                continue
            record = self.state.upsert_seen(
                path=item.path,
                app_id=item.app_id,
                name=item.name,
                size=stat.st_size,
                mtime=stat.st_mtime,
            )
            if self._is_excluded(item.name):
                self.state.mark_excluded(item.path)
            elif stat.st_size == 0:
                self.state.mark_invalid(item.path, "文件为 0 字节，跳过上传")
            elif self.config.auto_upload and record.status in ("pending", "failed"):
                self._enqueue(item.path, PRIORITY_NORMAL)
                queued += 1
        self._log_info(f"扫描截图目录：{len(files)} 张，待上传 {queued} 张")
        await self._emit_status()
        return queued

    # ---------------------------------------------------------------- queue

    def _enqueue(self, path: str, priority: int) -> None:
        if not path or self._stopping:
            return
        current = self._queued.get(path)
        if current is not None and current <= priority:
            return
        self._queued[path] = priority
        self._queue.put_nowait((priority, next(self._seq), path))

    async def _restart_workers(self) -> None:
        for worker in self._workers:
            worker.cancel()
        if self._workers:
            await asyncio.gather(*self._workers, return_exceptions=True)
        self._workers = [
            asyncio.create_task(self._worker())
            for _ in range(self.config.upload_concurrency)
        ]

    async def _worker(self) -> None:
        while not self._stopping:
            if self.config.paused:
                self._resume.clear()
                await self._resume.wait()
                continue

            try:
                priority, _seq, path = await self._queue.get()
            except asyncio.CancelledError:
                return

            try:
                if self._queued.get(path) != priority:
                    # 有更高优先级任务替换了它。
                    continue
                self._queued.pop(path, None)
                await self._upload_path(path, priority)
            except asyncio.CancelledError:
                return
            except Exception as exc:
                self._log_error(f"上传任务异常：{path}: {exc}")
            finally:
                self._queue.task_done()

    async def notify_game_exit(self, appid: int, app_name: str | None = None) -> dict[str, Any]:
        try:
            app_id = int(appid)
        except (TypeError, ValueError):
            return {"ok": False, "message": "无效 AppID", "queued": 0, "pending": 0}
        name = (app_name or "").strip()
        if name:
            self._app_names[app_id] = name

        await self._refresh_exclusions()
        self._prune_missing_pending()
        self._prune_outside_root()
        if not self.config.auto_upload:
            return {
                "ok": True,
                "app_id": app_id,
                "app_name": name,
                "queued": 0,
                "pending": sum(self.state.counts().get(k, 0) for k in ("pending", "failed", "uploading")),
                "message": "自动上传已关闭",
            }

        # 只使用 watcher/状态库已有的待传项，避免每次游戏退出都全目录扫描。
        # watcher 漏事件时，用户可在控制面板点“重新扫描未传截图”。
        paths = {record.path for record in self.state.pending(app_id=app_id)}
        for path in paths:
            self._enqueue(path, PRIORITY_GAME_EXIT)

        await self._emit_status()
        return {
            "ok": True,
            "app_id": app_id,
            "app_name": name,
            "queued": len(paths),
            "pending": sum(self.state.counts().get(k, 0) for k in ("pending", "failed", "uploading")),
        }

    async def manual_upload(self) -> dict[str, Any]:
        await self._refresh_exclusions()
        self._prune_missing_pending()
        self._prune_outside_root()
        records = self.state.pending()
        for record in records:
            self._enqueue(record.path, PRIORITY_MANUAL)
        await self._emit_status()
        return {"ok": True, "queued": len(records)}

    async def verify_uploaded(self) -> dict[str, Any]:
        """校验本地“已上传”记录在主机上是否还存在；只标记，不自动重传/删除。"""
        if self._host is None or not self.config.configured:
            return {"ok": False, "checked": 0, "missing": 0, "errors": 0,
                    "message": "请先配置主机和令牌"}

        await self._refresh_exclusions()
        records = [r for r in self.state.uploaded() if r.file_id]
        grouped: dict[int, list[FileRecord]] = {}
        for record in records:
            grouped.setdefault(record.app_id, []).append(record)

        checked = 0
        missing = 0
        errors = 0
        batch_size = 400
        for app_id, group in grouped.items():
            for start in range(0, len(group), batch_size):
                batch = group[start : start + batch_size]
                files = [
                    {"fileId": record.file_id, "name": record.name, "size": record.size}
                    for record in batch
                ]
                try:
                    payload = await asyncio.to_thread(
                        self._host.manifest,
                        app_id,
                        self._app_names.get(app_id, ""),
                        files,
                    )
                except Exception as exc:
                    errors += len(batch)
                    self._last_error = f"校验已上传失败：{exc}"
                    continue

                have = {str(value).lower() for value in payload.get("have", [])}
                for record in batch:
                    checked += 1
                    if (record.file_id or "").lower() not in have:
                        if self._is_excluded(record.name):
                            self.state.mark_excluded(record.path)
                        elif os.path.isfile(record.path):
                            self.state.mark_host_missing(record.path)
                        else:
                            self.state.mark_gone(record.path)
                        missing += 1
                # 让出事件循环，避免几千张校验时卡住其他上传/UI。
                await asyncio.sleep(0)

        await self._emit_status()
        return {"ok": True, "checked": checked, "missing": missing, "errors": errors}

    async def requeue_host_missing(self) -> dict[str, Any]:
        """用户明确要求：把主机缺失的文件重新放回上传队列。"""
        await self._refresh_exclusions()
        records = self.state.host_missing()
        queued = 0
        gone = 0
        for record in records:
            if self._is_excluded(record.name):
                self.state.mark_excluded(record.path)
                continue
            if os.path.isfile(record.path):
                self.state.mark_pending(record.path)
                self._enqueue(record.path, PRIORITY_MANUAL)
                queued += 1
            else:
                self.state.mark_gone(record.path)
                gone += 1
        await self._emit_status()
        return {"ok": True, "queued": queued, "gone": gone}

    async def delete_host_missing(self) -> dict[str, Any]:
        """用户明确确认后，删除“主机已删除”的本地副本；不做自动删除。"""
        root = os.path.abspath(self.config.screenshot_root) if self.config.screenshot_root else ""
        deleted = 0
        errors = 0
        for record in self.state.host_missing():
            path = os.path.abspath(record.path)
            if not root or os.path.commonpath([root, path]) != root:
                errors += 1
                continue
            try:
                if os.path.isfile(path):
                    os.remove(path)
                self.state.mark_deleted(path)
                deleted += 1
            except OSError as exc:
                errors += 1
                self._last_error = f"删除本地副本失败：{exc}"
        await self._emit_status()
        return {"ok": errors == 0, "deleted": deleted, "errors": errors}

    # ---------------------------------------------------------------- upload

    def _path_lock(self, path: str) -> asyncio.Lock:
        lock = self._path_locks.get(path)
        if lock is None:
            lock = asyncio.Lock()
            self._path_locks[path] = lock
        return lock

    async def _upload_path(self, path: str, priority: int) -> None:
        async with self._path_lock(path):
            await self._upload_path_locked(path, priority)

    async def _upload_path_locked(self, path: str, priority: int) -> None:
        if self.config.paused or self._stopping:
            self._enqueue(path, priority)
            return

        await self._refresh_exclusions()
        record = self.state.get(path)
        if record is not None and record.size == 0:
            self.state.mark_invalid(path, "文件为 0 字节，跳过上传")
            await self._emit_status()
            return
        if record is None:
            item = parse_screenshot(path)
            if item is None:
                return
            try:
                stat = os.stat(path)
            except OSError:
                return
            record = self.state.upsert_seen(item.path, item.app_id, item.name, stat.st_size, stat.st_mtime)

        if record.status in ("uploaded", "conflict", "gone", "excluded"):
            return
        if self._is_excluded(record.name):
            self.state.mark_excluded(path)
            await self._emit_status()
            return

        if not os.path.isfile(path):
            self.state.mark_gone(path)
            await self._emit_status()
            return
        if not self._is_under_root(path):
            self.state.mark_gone(path)
            await self._emit_status()
            return

        if not self.config.configured or self._host is None:
            self.state.mark_failed(path, "未配置主机/令牌/截图目录", record.retry_count)
            self._last_error = "未配置主机/令牌/截图目录"
            await self._emit_status()
            return

        item = parse_screenshot(path)
        if item is None:
            return

        try:
            stat = os.stat(path)
        except OSError:
            self.state.mark_gone(path)
            return

        record = self.state.upsert_seen(
            path=item.path,
            app_id=item.app_id,
            name=item.name,
            size=stat.st_size,
            mtime=stat.st_mtime,
            app_name=self._app_names.get(item.app_id, record.app_name),
        )
        if record.status == "uploaded":
            return

        self._current_file = item.name
        try:
            file_id = record.file_id
            if not file_id or record.size != stat.st_size:
                file_id = await asyncio.to_thread(sha256_file, path)
                self.state.set_hash(path, file_id)
            record = self.state.get(path) or record

            app_name = self._app_names.get(item.app_id) or record.app_name
            manifest = await asyncio.to_thread(
                self._host.manifest,
                item.app_id,
                app_name,
                [{"fileId": file_id, "name": item.name, "size": stat.st_size}],
            )
            excluded_names = {
                str(value).casefold() for value in manifest.get("excluded", [])
            }
            if item.name.casefold() in excluded_names:
                self.state.mark_excluded(path)
                await self._emit_status()
                return

            have = {str(value) for value in manifest.get("have", [])}
            if file_id in have:
                self.state.mark_uploaded(path)
                await self._emit_status()
                return

            missing = {str(item.get("fileId")) for item in manifest.get("missing", [])}
            if file_id not in missing:
                raise HostError("主机既没有 have 也没有 missing 该文件", body=manifest)

            offset = await asyncio.to_thread(self._host.head, file_id)
            # .part 已收满但上次服务在提交前中断时，HEAD 会返回 total；
            # 这时重新从 0 上传一次，让服务端走最终提交，而不是空转。
            if offset >= stat.st_size and stat.st_size > 0:
                offset = 0
            self.state.mark(path, "uploading")
            self.state.set_offset(path, offset)
            await self._emit_status()

            with open(path, "rb") as handle:
                handle.seek(offset)
                while offset < stat.st_size:
                    if self._stopping:
                        self._enqueue(path, priority)
                        return
                    if not self._is_under_root(path):
                        self.state.mark_gone(path)
                        return
                    if self.config.paused:
                        self.state.mark(path, "pending")
                        self._enqueue(path, priority)
                        await self._emit_status()
                        return

                    chunk = await asyncio.to_thread(handle.read, self.config.chunk_size)
                    if not chunk:
                        break
                    start = offset
                    end = offset + len(chunk)
                    status, payload = await asyncio.to_thread(
                        self._host.put, file_id, chunk, start, end, stat.st_size
                    )
                    offset = end
                    self.state.set_offset(path, offset)

                    if status == 202:
                        await self._emit_status()
                        continue
                    if status != 200:
                        raise HostError(f"上传返回 HTTP {status}", status=status, body=payload)

                    outcome = str((payload or {}).get("outcome", "")) if isinstance(payload, dict) else ""
                    if outcome == "Excluded":
                        self.state.mark_excluded(path)
                        self._last_error = ""
                        await self._emit_status()
                        return
                    if outcome == "Conflict":
                        self.state.mark_conflict(path, "同名不同内容，主机未覆盖")
                        self._last_error = f"冲突：{item.name}"
                        await self._emit_status()
                        return
                    if outcome in ("Added", "Duplicate"):
                        self.state.mark_uploaded(path)
                        self._last_error = ""
                        await self._emit_status()
                        return
                    raise HostError(f"未知上传结果：{outcome}", body=payload)

            # 收齐但没有 200 结果（异常情况）：重新查一次主机状态。
            raise HostError("上传结束但主机没有返回完成结果")
        except asyncio.CancelledError:
            raise
        except Exception as exc:
            retry = (record.retry_count if record else 0) + 1
            message = str(exc)
            self._last_error = message
            if retry <= MAX_RETRY:
                self.state.mark_failed(path, message, retry)
                self._schedule_retry(path, priority, retry)
            else:
                self.state.mark_failed(path, message, retry)
            self._log_warn(f"上传失败：{item.name}: {message}")
            await self._emit_status()
        finally:
            self._current_file = ""

    def _schedule_retry(self, path: str, priority: int, retry: int) -> None:
        delay = min(300, 5 * (2 ** min(retry - 1, 6)))

        async def later() -> None:
            try:
                await asyncio.sleep(delay)
                if not self._stopping:
                    self._enqueue(path, priority)
            except asyncio.CancelledError:
                pass

        task = asyncio.create_task(later())
        self._retry_tasks.add(task)
        task.add_done_callback(self._retry_tasks.discard)

    # ---------------------------------------------------------------- status

    def status(self) -> dict[str, Any]:
        counts = self.state.counts()
        pending = sum(counts.get(key, 0) for key in ("pending", "failed", "uploading"))
        root = self.config.screenshot_root
        return {
            "configured": self.config.configured,
            "host": self.config.host,
            "port": self.config.port,
            "device_name": self.config.device_name,
            "screenshot_root": root,
            "root_exists": bool(root and os.path.isdir(root)),
            "paused": bool(self.config.paused),
            "auto_upload": bool(self.config.auto_upload),
            "queued": self._queue.qsize(),
            "pending": pending,
            "uploading": counts.get("uploading", 0),
            "uploaded": counts.get("uploaded", 0),
            "conflict": counts.get("conflict", 0),
            "host_missing": counts.get("host_missing", 0),
            "deleted": counts.get("deleted", 0),
            "invalid": counts.get("invalid", 0),
            "failed": counts.get("failed", 0),
            "gone": counts.get("gone", 0),
            "excluded": counts.get("excluded", 0),
            "current_file": self._current_file,
            "watch_error": self._watch_error,
            "scan_total": self._scan_total,
            "scan_valid": self._scan_valid,
            "scan_skipped": self._scan_skipped,
            "scan_at": self._scan_at,
            "scan_error": self._scan_error,
            "last_error": self._last_error,
            "upload_concurrency": self.config.upload_concurrency,
            "chunk_size": self.config.chunk_size,
        }

    async def _emit_status(self) -> None:
        if decky is None:
            return
        try:
            await decky.emit("shotmerge_status", self.status())
        except Exception:
            pass
