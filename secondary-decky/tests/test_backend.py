from __future__ import annotations

import asyncio
import hashlib
import json
import os
import sys
import tempfile
import threading
import types
import unittest
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

PLUGIN_DIR = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(PLUGIN_DIR))

# 伪 decky：让 backend 可以在普通 Python 下测试，不接触 Steam/Decky。
fake_decky = types.ModuleType("decky")
fake_decky.DECKY_PLUGIN_SETTINGS_DIR = ""
fake_decky.DECKY_PLUGIN_RUNTIME_DIR = ""
fake_decky.logger = types.SimpleNamespace(
    info=lambda *a, **k: None,
    warning=lambda *a, **k: None,
    error=lambda *a, **k: None,
)


async def fake_emit(*args, **kwargs):
    return None


fake_decky.emit = fake_emit
sys.modules.setdefault("decky", fake_decky)

from backend.config import SettingsStore  # noqa: E402
from backend.protocol import parse_screenshot  # noqa: E402
from backend.service import SecondaryService  # noqa: E402
from backend.state import StateStore  # noqa: E402
from backend.watcher import InotifyWatcher  # noqa: E402


class FakeHost(BaseHTTPRequestHandler):
    token = "test-token"
    files: dict[str, bytearray] = {}
    lock = threading.Lock()
    conflict = False
    excluded: set[str] = set()

    def log_message(self, *_args):
        pass

    def _auth(self) -> bool:
        return self.headers.get("X-Token") == self.token

    def _json(self, code: int, payload: dict):
        body = json.dumps(payload).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):  # noqa: N802
        if not self._auth():
            self._json(401, {"error": "unauthorized"})
            return
        if self.path == "/v1/ping":
            self._json(200, {"protocolVersion": 1, "device": "test", "port": 0})
        elif self.path == "/v1/exclusions":
            self._json(200, {
                "excluded": [
                    {"name": name, "appId": int(name.split("_", 1)[0]) if name.split("_", 1)[0].isdigit() else 0}
                    for name in sorted(FakeHost.excluded)
                ]
            })
        else:
            self._json(404, {"error": "not found"})

    def do_POST(self):  # noqa: N802
        if not self._auth():
            self._json(401, {"error": "unauthorized"})
            return
        length = int(self.headers.get("Content-Length", "0"))
        body = json.loads(self.rfile.read(length) or b"{}")
        if self.path != "/v1/manifest":
            self._json(404, {"error": "not found"})
            return
        missing = []
        have = []
        for item in body.get("files", []):
            fid = item.get("fileId", "")
            if fid in self.files:
                with self.lock:
                    if len(self.files[fid]) >= int(item.get("size", 0)):
                        have.append(fid)
                        continue
            missing.append(item)
        self._json(200, {"missing": missing, "have": have})

    def do_HEAD(self):  # noqa: N802
        if not self._auth():
            self.send_response(401)
            self.end_headers()
            return
        prefix = "/v1/file/"
        if not self.path.startswith(prefix):
            self.send_response(404)
            self.end_headers()
            return
        fid = self.path[len(prefix):]
        with self.lock:
            data = self.files.get(fid, bytearray())
        if not data:
            self.send_response(404)
            self.end_headers()
            return
        self.send_response(206)
        self.send_header("X-Received", str(len(data)))
        self.end_headers()

    def do_PUT(self):  # noqa: N802
        if not self._auth():
            self._json(401, {"error": "unauthorized"})
            return
        prefix = "/v1/file/"
        if not self.path.startswith(prefix):
            self._json(404, {"error": "not found"})
            return
        fid = self.path[len(prefix):]
        length = int(self.headers.get("Content-Length", "0"))
        chunk = self.rfile.read(length)
        with self.lock:
            data = self.files.setdefault(fid, bytearray())
            data.extend(chunk)
            total = len(data)
        # 测试里 manifest 已给 total；客户端分块后最后一包返回 200。
        content_range = self.headers.get("Content-Range", "")
        try:
            expected_total = int(content_range.rsplit("/", 1)[1])
        except (IndexError, ValueError):
            expected_total = total
        if total >= expected_total:
            if FakeHost.conflict:
                self._json(200, {"outcome": "Conflict", "path": "test"})
            else:
                self._json(200, {"outcome": "Added", "path": "test"})
        else:
            self._json(202, {"received": total})


class BackendTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name) / "screenshots"
        self.root.mkdir(parents=True)
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), FakeHost)
        self.port = self.server.server_address[1]
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        FakeHost.files.clear()
        FakeHost.token = "test-token"
        FakeHost.conflict = False
        FakeHost.excluded.clear()

    async def asyncTearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=2)
        self.temp.cleanup()

    def make_store(self):
        settings = SettingsStore(str(Path(self.temp.name) / "settings"))
        settings.update(
            {
                "host": "127.0.0.1",
                "port": self.port,
                "token": "test-token",
                "device_name": "test-deck",
                "screenshot_root": str(self.root),
            }
        )
        state = StateStore(str(Path(self.temp.name) / "state.db"))
        return settings, state

    async def test_parse_rules(self):
        item = parse_screenshot(str(self.root / "4115450_20261115123456_1.JPG"))
        self.assertIsNotNone(item)
        assert item is not None
        self.assertEqual(item.app_id, 4115450)
        self.assertEqual(item.extension, ".jpg")
        self.assertIsNone(parse_screenshot(str(self.root / "not-a-screenshot.jpg")))
        self.assertIsNone(parse_screenshot(str(self.root / "4115450_20261115123456_1.txt")))

    async def test_initial_scan_uploads(self):
        path = self.root / "4115450_20261115123456_1.jpg"
        payload = b"fake screenshot bytes"
        path.write_bytes(payload)

        settings, state = self.make_store()
        service = SecondaryService(settings, state)
        await service.start()
        try:
            for _ in range(100):
                record = state.get(str(path))
                if record is not None and record.status == "uploaded":
                    break
                await asyncio.sleep(0.1)
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertEqual(record.status, "uploaded")
            self.assertEqual(bytes(FakeHost.files[record.file_id or ""]), payload)
            self.assertTrue(path.exists(), "源截图不能被移动/删除")
        finally:
            await service.stop()

    async def test_scan_diagnostics_chinese_path(self):
        chinese = Path(self.temp.name) / "下载" / "测试截图根目录"
        chinese.mkdir(parents=True)
        (chinese / "4115450_20261116123456_1.jpg").write_bytes(b"ok")
        (chinese / "bad.jpg").write_bytes(b"bad")
        (chinese / "notes.txt").write_bytes(b"txt")
        (chinese / "nested").mkdir()
        (chinese / "nested" / "4115450_20261116123457_1.jpg").write_bytes(b"nested")

        from backend.protocol import scan_directory
        files, total, skipped, error = scan_directory(str(chinese) + "/")
        self.assertEqual(error, "")
        self.assertEqual(total, 3)
        self.assertEqual(len(files), 1)
        self.assertEqual(skipped, 2)

    async def test_state_persists_and_resumes(self):
        db = str(Path(self.temp.name) / "persist.db")
        from backend.state import StateStore
        state = StateStore(db)
        path = str(self.root / "4115450_20261116123456_9.jpg")
        state.upsert_seen(path, 4115450, os.path.basename(path), 10, 123.0)
        state.mark(path, "uploading")
        state.close()

        state2 = StateStore(db)
        state2.reset_inflight()
        pending = state2.pending()
        self.assertEqual(len(pending), 1)
        self.assertEqual(pending[0].status, "pending")
        state2.close()

    async def test_conflict_keeps_local_file(self):
        path = self.root / "4115450_20261116123456_4.jpg"
        payload = b"conflict payload"
        path.write_bytes(payload)
        FakeHost.conflict = True

        settings, state = self.make_store()
        service = SecondaryService(settings, state)
        await service.start()
        try:
            for _ in range(100):
                record = state.get(str(path))
                if record is not None and record.status in ("conflict", "failed"):
                    break
                await asyncio.sleep(0.1)
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertEqual(record.status, "conflict")
            self.assertTrue(path.exists())
        finally:
            await service.stop()

    async def test_resume_from_partial_upload(self):
        path = self.root / "4115450_20261116123456_5.jpg"
        payload = b"0123456789abcdef"
        path.write_bytes(payload)
        file_id = hashlib.sha256(payload).hexdigest()
        FakeHost.files[file_id] = bytearray(payload[:6])

        settings, state = self.make_store()
        service = SecondaryService(settings, state)
        await service.start()
        try:
            for _ in range(100):
                record = state.get(str(path))
                if record is not None and record.status == "uploaded":
                    break
                await asyncio.sleep(0.1)
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertEqual(record.status, "uploaded")
            self.assertEqual(bytes(FakeHost.files[file_id]), payload)
        finally:
            await service.stop()

    async def test_auto_upload_off_and_manual(self):
        path = self.root / "4115450_20261116123456_6.jpg"
        path.write_bytes(b"manual mode")
        settings, state = self.make_store()
        settings.update({"auto_upload": False})
        service = SecondaryService(settings, state)
        await service.start()
        try:
            await asyncio.sleep(0.8)
            self.assertEqual(FakeHost.files, {})
            await service.manual_upload()
            for _ in range(100):
                record = state.get(str(path))
                if record is not None and record.status == "uploaded":
                    break
                await asyncio.sleep(0.1)
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertEqual(record.status, "uploaded")
        finally:
            await service.stop()

    async def test_verify_host_missing_and_requeue(self):
        path = self.root / "4115450_20261116123456_7.jpg"
        payload = b"verify host missing"
        path.write_bytes(payload)

        settings, state = self.make_store()
        service = SecondaryService(settings, state)
        await service.start()
        try:
            for _ in range(100):
                record = state.get(str(path))
                if record is not None and record.status == "uploaded":
                    break
                await asyncio.sleep(0.1)
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertEqual(record.status, "uploaded")

            # 模拟主机器删除了归档文件。
            FakeHost.files.pop(record.file_id or "", None)
            result = await service.verify_uploaded()
            self.assertEqual(result["missing"], 1)
            record = state.get(str(path))
            assert record is not None
            self.assertEqual(record.status, "host_missing")

            requeue = await service.requeue_host_missing()
            self.assertEqual(requeue["queued"], 1)
            for _ in range(100):
                record = state.get(str(path))
                if record is not None and record.status == "uploaded":
                    break
                await asyncio.sleep(0.1)
            record = state.get(str(path))
            assert record is not None
            self.assertEqual(record.status, "uploaded")
        finally:
            await service.stop()

    async def test_delete_host_missing_local_copy(self):
        path = self.root / "4115450_20261116123456_8.jpg"
        path.write_bytes(b"delete local after host delete")

        settings, state = self.make_store()
        service = SecondaryService(settings, state)
        await service.start()
        try:
            for _ in range(100):
                record = state.get(str(path))
                if record is not None and record.status == "uploaded":
                    break
                await asyncio.sleep(0.1)
            record = state.get(str(path))
            assert record is not None
            FakeHost.files.pop(record.file_id or "", None)
            await service.verify_uploaded()
            result = await service.delete_host_missing()
            self.assertEqual(result["deleted"], 1)
            self.assertFalse(path.exists())
            record = state.get(str(path))
            assert record is not None
            self.assertEqual(record.status, "deleted")
        finally:
            await service.stop()

    async def test_zero_byte_file_is_not_uploaded(self):
        path = self.root / "4115450_20261116123456_10.jpg"
        path.write_bytes(b"")
        settings, state = self.make_store()
        service = SecondaryService(settings, state)
        await service.start()
        try:
            await asyncio.sleep(0.8)
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertEqual(record.status, "invalid")
            self.assertEqual(FakeHost.files, {})
            path.unlink()
            await service.scan_initial()
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertEqual(record.status, "gone")
        finally:
            await service.stop()

    async def test_deleted_pending_is_pruned(self):
        path = self.root / "4115450_20261116123456_11.jpg"
        path.write_bytes(b"pending then deleted")
        settings, state = self.make_store()
        settings.update({"auto_upload": False})
        service = SecondaryService(settings, state)
        await service.start()
        try:
            await asyncio.sleep(0.5)
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertIn(record.status, ("pending", "failed"))
            path.unlink()
            await service.scan_initial()
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertEqual(record.status, "gone")
        finally:
            await service.stop()

    async def test_root_switch_drops_old_pending(self):
        old_root = self.root
        new_root = Path(self.temp.name) / "screenshots-new"
        new_root.mkdir()
        old_path = old_root / "4115450_20261116123456_12.jpg"
        old_path.write_bytes(b"old root")
        new_path = new_root / "4115450_20261116123456_13.jpg"
        new_path.write_bytes(b"new root")

        settings, state = self.make_store()
        settings.update({"auto_upload": False})
        service = SecondaryService(settings, state)
        await service.start()
        try:
            await asyncio.sleep(0.5)
            self.assertIsNotNone(state.get(str(old_path)))
            await service.update_config({"screenshot_root": str(new_root)})
            old_record = state.get(str(old_path))
            self.assertIsNotNone(old_record)
            assert old_record is not None
            self.assertEqual(old_record.status, "gone")
            await service.manual_upload()
            for _ in range(100):
                record = state.get(str(new_path))
                if record is not None and record.status == "uploaded":
                    break
                await asyncio.sleep(0.1)
            new_record = state.get(str(new_path))
            self.assertIsNotNone(new_record)
            assert new_record is not None
            self.assertEqual(new_record.status, "uploaded")
            self.assertTrue(old_path.exists())
        finally:
            await service.stop()

    async def test_local_album_opens_serves_and_deletes(self):
        path = self.root / "4115450_20261116123456_14.png"
        path.write_bytes(b"album image")
        settings, state = self.make_store()
        settings.update({"auto_upload": False})
        service = SecondaryService(settings, state)
        await service.start()
        try:
            await asyncio.sleep(0.3)
            result = await service.open_album()
            self.assertTrue(result["ok"])
            self.assertEqual(result["count"], 1)
            item = result["items"][0]
            with urllib.request.urlopen(item["url"], timeout=3) as response:
                self.assertEqual(response.status, 200)
                self.assertEqual(response.read(), b"album image")

            deleted = await service.delete_album_items([str(path)])
            self.assertEqual(deleted["deleted"], 1)
            self.assertFalse(path.exists())
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertEqual(record.status, "gone")
            self.assertTrue((await service.close_album())["ok"])
            # 关闭相册后临时 HTTP 服务必须停止，不能留下后台监听。
            with self.assertRaises(Exception):
                urllib.request.urlopen(item["url"], timeout=1)
        finally:
            await service.stop()

    async def test_local_album_requires_root(self):
        settings, state = self.make_store()
        settings.update({"screenshot_root": ""})
        service = SecondaryService(settings, state)
        await service.start()
        try:
            result = await service.open_album()
            self.assertFalse(result["ok"])
            self.assertTrue(result["need_config"])
        finally:
            await service.stop()

    async def test_excluded_file_is_not_uploaded(self):
        path = self.root / "4115450_20261116123456_15.png"
        path.write_bytes(b"excluded image")
        FakeHost.excluded.add(path.name)
        settings, state = self.make_store()
        service = SecondaryService(settings, state)
        await service.start()
        try:
            await asyncio.sleep(0.8)
            record = state.get(str(path))
            self.assertIsNotNone(record)
            assert record is not None
            self.assertEqual(record.status, "excluded")
            self.assertEqual(FakeHost.files, {})
            self.assertTrue(path.exists())
        finally:
            await service.stop()

    async def test_watcher_sees_new_file(self):
        path = self.root / "1245620_20261115123456_2.png"
        events: list[str] = []
        watcher = InotifyWatcher(str(self.root), events.append)
        watcher.start()
        try:
            await asyncio.sleep(0.1)
            path.write_bytes(b"x")
            for _ in range(30):
                if events:
                    break
                await asyncio.sleep(0.1)
            self.assertTrue(any(os.path.basename(e) == path.name for e in events))
        finally:
            watcher.stop()

    async def test_game_exit_prioritizes_pending(self):
        path = self.root / "4115450_20261115123456_3.jpg"
        path.write_bytes(b"x")
        settings, state = self.make_store()
        service = SecondaryService(settings, state)
        await service.start()
        try:
            result = await service.notify_game_exit(4115450, "Test Game")
            self.assertTrue(result["ok"])
            self.assertGreaterEqual(result["queued"], 1)
        finally:
            await service.stop()


if __name__ == "__main__":
    unittest.main()
