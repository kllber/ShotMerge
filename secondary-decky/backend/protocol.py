from __future__ import annotations

import os
import re
from dataclasses import dataclass

# Steam 外部副本命名：AppID_时间戳_序号.扩展名。
# 次要机只负责按此规则识别，不改名、不移动。
SCREENSHOT_RE = re.compile(r"^(\d+)_(\d{10,16})_(\d+)\.([A-Za-z0-9]+)$", re.IGNORECASE)

IMAGE_EXTENSIONS = {
    ".png",
    ".jpg",
    ".jpeg",
    ".webp",
    ".bmp",
    ".gif",
    ".avif",
    ".jxr",
    ".jxl",
    ".exr",
    ".hdr",
}


@dataclass(frozen=True)
class Screenshot:
    path: str
    app_id: int
    name: str
    timestamp: str
    index: str
    extension: str

    @property
    def size(self) -> int:
        return os.path.getsize(self.path)

    @property
    def mtime(self) -> float:
        return os.path.getmtime(self.path)


def parse_screenshot(path: str) -> Screenshot | None:
    name = os.path.basename(path)
    match = SCREENSHOT_RE.match(name)
    if not match:
        return None
    extension = "." + match.group(4).lower()
    if extension not in IMAGE_EXTENSIONS:
        return None
    try:
        app_id = int(match.group(1))
    except ValueError:
        return None
    if app_id <= 0:
        return None
    return Screenshot(
        path=os.path.abspath(path),
        app_id=app_id,
        name=name,
        timestamp=match.group(2),
        index=match.group(3),
        extension=extension,
    )


def scan_directory(root: str) -> tuple[list[Screenshot], int, int, str]:
    """
    扫描截图根目录第一层并返回诊断信息：
    (有效截图, 文件总数, 跳过数, 错误信息)

    只读、不递归、不碰 Steam 自己的 userdata。
    """
    if not root:
        return [], 0, 0, "未选择截图目录"
    if not os.path.isdir(root):
        return [], 0, 0, f"目录不存在：{root}"

    result: list[Screenshot] = []
    total = 0
    skipped = 0
    try:
        entries = os.scandir(root)
    except OSError as exc:
        return [], 0, 0, f"无法读取目录：{exc}"

    with entries:
        for entry in entries:
            try:
                if not entry.is_file(follow_symlinks=False):
                    continue
                total += 1
            except OSError:
                continue
            item = parse_screenshot(entry.path)
            if item is None:
                skipped += 1
                continue
            result.append(item)
    result.sort(key=lambda item: (item.app_id, item.name))
    return result, total, skipped, ""


def iter_screenshots(root: str) -> list[Screenshot]:
    """兼容旧调用：只返回有效截图。"""
    result, _total, _skipped, _error = scan_directory(root)
    return result
