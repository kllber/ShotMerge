from __future__ import annotations

import os
import sqlite3
import threading
import time
from dataclasses import dataclass
from pathlib import Path


@dataclass
class FileRecord:
    path: str
    file_id: str | None
    app_id: int
    name: str
    size: int
    mtime: float
    status: str
    offset: int
    retry_count: int
    last_error: str
    app_name: str
    updated_at: float


class StateStore:
    """
    SQLite WAL 状态库。

    只记录“上传状态”，不记录宿主机的归档路径；截图目录本身永远不被修改。
    status:
      pending / uploading / uploaded / conflict / failed / gone
    """

    def __init__(self, db_path: str):
        self.path = Path(db_path)
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self._lock = threading.RLock()
        self._db = sqlite3.connect(str(self.path), check_same_thread=False)
        self._db.row_factory = sqlite3.Row
        self._db.execute("PRAGMA journal_mode=WAL")
        self._db.execute("PRAGMA synchronous=NORMAL")
        self._db.execute("PRAGMA busy_timeout=5000")
        self._create_schema()

    def _create_schema(self) -> None:
        with self._lock, self._db:
            self._db.executescript(
                """
                CREATE TABLE IF NOT EXISTS files (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    path TEXT NOT NULL UNIQUE,
                    file_id TEXT,
                    app_id INTEGER NOT NULL,
                    name TEXT NOT NULL,
                    size INTEGER NOT NULL,
                    mtime REAL NOT NULL,
                    status TEXT NOT NULL DEFAULT 'pending',
                    offset INTEGER NOT NULL DEFAULT 0,
                    retry_count INTEGER NOT NULL DEFAULT 0,
                    last_error TEXT NOT NULL DEFAULT '',
                    app_name TEXT NOT NULL DEFAULT '',
                    updated_at REAL NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_files_app_status
                    ON files(app_id, status);
                CREATE INDEX IF NOT EXISTS idx_files_status
                    ON files(status);
                CREATE INDEX IF NOT EXISTS idx_files_file_id
                    ON files(file_id);
                """
            )

    @staticmethod
    def _record(row: sqlite3.Row | None) -> FileRecord | None:
        if row is None:
            return None
        return FileRecord(
            path=row["path"],
            file_id=row["file_id"],
            app_id=int(row["app_id"]),
            name=row["name"],
            size=int(row["size"]),
            mtime=float(row["mtime"]),
            status=row["status"],
            offset=int(row["offset"]),
            retry_count=int(row["retry_count"]),
            last_error=row["last_error"] or "",
            app_name=row["app_name"] or "",
            updated_at=float(row["updated_at"]),
        )

    def get(self, path: str) -> FileRecord | None:
        with self._lock:
            row = self._db.execute(
                "SELECT * FROM files WHERE path = ?", (path,)
            ).fetchone()
            return self._record(row)

    def upsert_seen(
        self,
        path: str,
        app_id: int,
        name: str,
        size: int,
        mtime: float,
        app_name: str = "",
    ) -> FileRecord:
        now = time.time()
        with self._lock, self._db:
            row = self._db.execute(
                "SELECT * FROM files WHERE path = ?", (path,)
            ).fetchone()
            if row is None:
                self._db.execute(
                    """
                    INSERT INTO files
                        (path, file_id, app_id, name, size, mtime, status,
                         offset, retry_count, last_error, app_name, updated_at)
                    VALUES (?, NULL, ?, ?, ?, ?, 'pending', 0, 0, '', ?, ?)
                    """,
                    (path, app_id, name, size, mtime, app_name, now),
                )
            else:
                changed = (
                    int(row["app_id"]) != app_id
                    or row["name"] != name
                    or int(row["size"]) != size
                    or abs(float(row["mtime"]) - mtime) > 0.001
                )
                if changed:
                    # 文件被替换/改写：旧哈希和旧 offset 都失效。
                    self._db.execute(
                        """
                        UPDATE files SET
                            file_id = NULL, app_id = ?, name = ?, size = ?, mtime = ?,
                            status = 'pending', offset = 0, retry_count = 0,
                            last_error = '', app_name = ?, updated_at = ?
                        WHERE path = ?
                        """,
                        (app_id, name, size, mtime, app_name, now, path),
                    )
                elif row["status"] in ("gone", "deleted"):
                    # 文件重新出现（例如用户切回旧目录）：恢复为待上传。
                    self._db.execute(
                        """
                        UPDATE files SET status = 'pending', offset = 0,
                            retry_count = 0, last_error = '', updated_at = ?
                        WHERE path = ?
                        """,
                        (now, path),
                    )
                elif app_name and row["app_name"] != app_name:
                    self._db.execute(
                        "UPDATE files SET app_name = ?, updated_at = ? WHERE path = ?",
                        (app_name, now, path),
                    )
            row = self._db.execute(
                "SELECT * FROM files WHERE path = ?", (path,)
            ).fetchone()
            return self._record(row)  # type: ignore[return-value]

    def set_hash(self, path: str, file_id: str) -> None:
        with self._lock, self._db:
            self._db.execute(
                "UPDATE files SET file_id = ?, updated_at = ? WHERE path = ?",
                (file_id, time.time(), path),
            )

    def set_offset(self, path: str, offset: int) -> None:
        with self._lock, self._db:
            self._db.execute(
                "UPDATE files SET offset = ?, updated_at = ? WHERE path = ?",
                (max(0, int(offset)), time.time(), path),
            )

    def mark(self, path: str, status: str, error: str = "", retry: int | None = None) -> None:
        with self._lock, self._db:
            if retry is None:
                self._db.execute(
                    "UPDATE files SET status = ?, last_error = ?, updated_at = ? WHERE path = ?",
                    (status, error, time.time(), path),
                )
            else:
                self._db.execute(
                    """
                    UPDATE files SET status = ?, last_error = ?, retry_count = ?,
                        updated_at = ? WHERE path = ?
                    """,
                    (status, error, retry, time.time(), path),
                )

    def mark_uploaded(self, path: str) -> None:
        with self._lock, self._db:
            self._db.execute(
                """
                UPDATE files SET status = 'uploaded', offset = size,
                    last_error = '', retry_count = 0, updated_at = ?
                WHERE path = ?
                """,
                (time.time(), path),
            )

    def mark_conflict(self, path: str, error: str) -> None:
        self.mark(path, "conflict", error)

    def mark_failed(self, path: str, error: str, retry_count: int) -> None:
        self.mark(path, "failed", error, retry_count)

    def mark_gone(self, path: str) -> None:
        self.mark(path, "gone", "源文件不存在")

    def reset_inflight(self) -> None:
        with self._lock, self._db:
            self._db.execute(
                """
                UPDATE files SET status = 'pending', offset = 0, updated_at = ?
                WHERE status = 'uploading'
                """,
                (time.time(),),
            )

    def uploaded(self) -> list[FileRecord]:
        with self._lock:
            rows = self._db.execute(
                "SELECT * FROM files WHERE status = 'uploaded' ORDER BY app_id, name"
            ).fetchall()
            return [self._record(row) for row in rows]  # type: ignore[misc]

    def host_missing(self) -> list[FileRecord]:
        with self._lock:
            rows = self._db.execute(
                "SELECT * FROM files WHERE status = 'host_missing' ORDER BY app_id, name"
            ).fetchall()
            return [self._record(row) for row in rows]  # type: ignore[misc]

    def invalid(self) -> list[FileRecord]:
        """只用于清理已删除的 0 字节/损坏记录，不代表可上传。"""
        with self._lock:
            rows = self._db.execute(
                "SELECT * FROM files WHERE status = 'invalid' ORDER BY app_id, name"
            ).fetchall()
            return [self._record(row) for row in rows]  # type: ignore[misc]

    def mark_host_missing(self, path: str) -> None:
        self.mark(path, "host_missing", "主机已删除该文件", 0)

    def mark_excluded(self, path: str) -> None:
        self.mark(path, "excluded", "主机器要求永不上传", 0)

    def mark_pending(self, path: str) -> None:
        with self._lock, self._db:
            self._db.execute(
                """
                UPDATE files SET status = 'pending', offset = 0, retry_count = 0,
                    last_error = '', updated_at = ? WHERE path = ?
                """,
                (time.time(), path),
            )

    def mark_deleted(self, path: str) -> None:
        self.mark(path, "deleted", "本地副本已删除", 0)

    def mark_invalid(self, path: str, error: str) -> None:
        self.mark(path, "invalid", error, 0)

    def pending(self, limit: int | None = None, app_id: int | None = None) -> list[FileRecord]:
        query = (
            "SELECT * FROM files WHERE status IN ('pending', 'failed', 'uploading')"
        )
        params: list[object] = []
        if app_id is not None:
            query += " AND app_id = ?"
            params.append(app_id)
        query += " ORDER BY app_id, updated_at"
        if limit is not None:
            query += " LIMIT ?"
            params.append(max(1, int(limit)))
        with self._lock:
            rows = self._db.execute(query, params).fetchall()
            return [self._record(row) for row in rows]  # type: ignore[misc]

    def counts(self) -> dict[str, int]:
        with self._lock:
            rows = self._db.execute(
                "SELECT status, COUNT(*) AS n FROM files GROUP BY status"
            ).fetchall()
            return {row["status"]: int(row["n"]) for row in rows}

    def close(self) -> None:
        with self._lock:
            try:
                self._db.close()
            except Exception:
                pass
