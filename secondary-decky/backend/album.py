from __future__ import annotations

import mimetypes
import os
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import quote, unquote, urlparse


class _AlbumHandler(BaseHTTPRequestHandler):
    """只读的本地图片服务器；只允许读取指定截图根目录内的文件。"""

    root: str = ""

    def log_message(self, *_args) -> None:
        pass

    def _not_found(self) -> None:
        self.send_error(404, "Not Found")

    def do_GET(self) -> None:  # noqa: N802
        path = urlparse(self.path).path
        if not path.startswith("/image/"):
            self._not_found()
            return

        relative = unquote(path[len("/image/") :])
        candidate = os.path.realpath(os.path.join(self.root, relative))
        root = os.path.realpath(self.root)
        try:
            if os.path.commonpath([root, candidate]) != root:
                self._not_found()
                return
        except (ValueError, OSError):
            self._not_found()
            return

        if not os.path.isfile(candidate):
            self._not_found()
            return

        try:
            size = os.path.getsize(candidate)
            content_type = mimetypes.guess_type(candidate)[0] or "application/octet-stream"
            if content_type == "application/octet-stream":
                ext = os.path.splitext(candidate)[1].lower()
                content_type = {
                    ".png": "image/png",
                    ".jpg": "image/jpeg",
                    ".jpeg": "image/jpeg",
                    ".webp": "image/webp",
                    ".gif": "image/gif",
                    ".bmp": "image/bmp",
                    ".avif": "image/avif",
                    ".jxr": "image/vnd.ms-photo",
                    ".jxl": "image/jxl",
                }.get(ext, content_type)

            self.send_response(200)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(size))
            self.send_header("Cache-Control", "no-store")
            self.send_header("Access-Control-Allow-Origin", "*")
            self.end_headers()

            with open(candidate, "rb") as handle:
                while True:
                    chunk = handle.read(256 * 1024)
                    if not chunk:
                        break
                    self.wfile.write(chunk)
        except (BrokenPipeError, ConnectionResetError):
            return
        except OSError:
            self._not_found()


class AlbumServer:
    """
    本机副本相册的临时只读图片服务器。

    生命周期：只在用户打开相册页面时 start；关闭页面/插件卸载时 stop。
    不扫描、不监听、不常驻；没有页面请求时也没有后台任务。
    """

    def __init__(self, root: str):
        self.root = os.path.realpath(root)
        self._httpd: ThreadingHTTPServer | None = None
        self._thread: threading.Thread | None = None

    @property
    def port(self) -> int:
        return int(self._httpd.server_address[1]) if self._httpd is not None else 0

    def start(self) -> str:
        if self._httpd is not None:
            return f"http://127.0.0.1:{self.port}"

        handler = type(
            "ShotMergeAlbumHandler",
            (_AlbumHandler,),
            {"root": self.root},
        )
        httpd = ThreadingHTTPServer(("127.0.0.1", 0), handler)
        httpd.daemon_threads = True
        self._httpd = httpd
        self._thread = threading.Thread(
            target=httpd.serve_forever,
            name="shotmerge-album-server",
            daemon=True,
        )
        self._thread.start()
        return f"http://127.0.0.1:{self.port}"

    def stop(self) -> None:
        httpd = self._httpd
        thread = self._thread
        self._httpd = None
        self._thread = None
        if httpd is not None:
            try:
                httpd.shutdown()
            except Exception:
                pass
            try:
                httpd.server_close()
            except Exception:
                pass
        if thread is not None:
            try:
                thread.join(timeout=1.5)
            except Exception:
                pass


def image_url(base_url: str, root: str, path: str) -> str:
    relative = os.path.relpath(path, root)
    return base_url.rstrip("/") + "/image/" + quote(relative, safe="/")
