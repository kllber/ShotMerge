from __future__ import annotations

import asyncio
import ctypes
import os
import struct
from collections.abc import Callable

IN_MODIFY = 0x00000002
IN_CLOSE_WRITE = 0x00000008
IN_MOVED_TO = 0x00000080
IN_CREATE = 0x00000100
IN_DELETE = 0x00000200
IN_DELETE_SELF = 0x00000400
IN_MOVED_FROM = 0x00000040
IN_Q_OVERFLOW = 0x00004000
IN_IGNORED = 0x00008000
IN_ISDIR = 0x40000000

WATCH_MASK = IN_CREATE | IN_MOVED_TO | IN_CLOSE_WRITE | IN_DELETE | IN_MOVED_FROM


class InotifyWatcher:
    """
    直接用 libc inotify，不依赖第三方 Python 包。

    只监听截图根目录第一层；Steam 外部副本就是平铺文件，不需要递归。
    事件回调只把路径交给上层，具体去抖/解析/入队由 Service 处理。
    """

    def __init__(
        self,
        root: str,
        on_file: Callable[[str], None],
        on_delete: Callable[[str], None] | None = None,
        on_overflow: Callable[[], None] | None = None,
    ):
        self.root = os.path.abspath(root)
        self._on_file = on_file
        self._on_delete = on_delete
        self._on_overflow = on_overflow
        self._fd: int | None = None
        self._wd: int | None = None
        self._loop: asyncio.AbstractEventLoop | None = None
        self._libc: ctypes.CDLL | None = None

    def start(self) -> None:
        if self._fd is not None:
            return
        if not os.path.isdir(self.root):
            raise FileNotFoundError(self.root)

        libc = ctypes.CDLL("libc.so.6", use_errno=True)
        libc.inotify_init1.argtypes = [ctypes.c_int]
        libc.inotify_init1.restype = ctypes.c_int
        libc.inotify_add_watch.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_uint32]
        libc.inotify_add_watch.restype = ctypes.c_int
        libc.inotify_rm_watch.argtypes = [ctypes.c_int, ctypes.c_int]
        libc.inotify_rm_watch.restype = ctypes.c_int

        fd = libc.inotify_init1(os.O_NONBLOCK | os.O_CLOEXEC)
        if fd < 0:
            errno = ctypes.get_errno()
            raise OSError(errno, os.strerror(errno))

        wd = libc.inotify_add_watch(fd, os.fsencode(self.root), WATCH_MASK)
        if wd < 0:
            errno = ctypes.get_errno()
            os.close(fd)
            raise OSError(errno, os.strerror(errno))

        self._libc = libc
        self._fd = fd
        self._wd = wd
        self._loop = asyncio.get_running_loop()
        self._loop.add_reader(fd, self._read_ready)

    def stop(self) -> None:
        fd = self._fd
        wd = self._wd
        loop = self._loop
        self._fd = None
        self._wd = None
        self._loop = None

        if loop is not None and fd is not None:
            try:
                loop.remove_reader(fd)
            except Exception:
                pass
        if self._libc is not None and fd is not None and wd is not None:
            try:
                self._libc.inotify_rm_watch(fd, wd)
            except Exception:
                pass
        if fd is not None:
            try:
                os.close(fd)
            except Exception:
                pass

    def _read_ready(self) -> None:
        fd = self._fd
        if fd is None:
            return
        try:
            data = os.read(fd, 64 * 1024)
        except BlockingIOError:
            return
        except OSError:
            return

        offset = 0
        while offset + 16 <= len(data):
            wd, mask, _cookie, length = struct.unpack_from("iIII", data, offset)
            offset += 16
            name_bytes = data[offset : offset + length]
            offset += length

            if mask & IN_Q_OVERFLOW:
                if self._on_overflow is not None:
                    try:
                        self._on_overflow()
                    except Exception:
                        pass
                continue
            if mask & IN_IGNORED:
                continue
            if mask & IN_ISDIR:
                continue
            deleted = bool(mask & (IN_DELETE | IN_MOVED_FROM))
            created = bool(mask & (IN_CREATE | IN_MOVED_TO | IN_CLOSE_WRITE))
            if not deleted and not created:
                continue

            name = os.fsdecode(name_bytes.split(b"\0", 1)[0])
            if not name:
                continue
            path = os.path.join(self.root, name)
            try:
                if deleted and self._on_delete is not None:
                    self._on_delete(path)
                elif created:
                    self._on_file(path)
            except Exception:
                # 单个事件失败不能杀掉 watcher。
                pass
