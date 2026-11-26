#!/usr/bin/env python3
"""
本地模拟上传器（仅用于验证主机接收链路）。
- 生成合法的 PNG 图片（可被相册显示缩略图），不接触真实截图目录；
- 走 manifest → HEAD 续传 → PUT 分块 的流程。

用法：
  python3 scripts/mock-upload.py --app-id 4115450 --game "测试游戏" --count 3
  python3 scripts/mock-upload.py --device "我的掌机" --count 2
"""
import argparse
import hashlib
import json
import os
import struct
import urllib.error
import urllib.request
import zlib

SERVER = os.environ.get("SHOTMERGE_SERVER", "http://127.0.0.1:8765")
TOKEN = os.environ.get("SHOTMERGE_TOKEN", "dev-token")
DEVICE = os.environ.get("SHOTMERGE_DEVICE", "我的掌机")
CHUNK = 4 * 1024 * 1024


def req(method, path, data=None, headers=None):
    h = {"X-Token": TOKEN}
    if headers:
        h.update(headers)
    r = urllib.request.Request(SERVER + path, data=data, headers=h, method=method)
    try:
        with urllib.request.urlopen(r) as resp:
            body = resp.read()
            return resp.status, json.loads(body) if body else None, dict(resp.headers)
    except urllib.error.HTTPError as e:
        body = e.read()
        try:
            parsed = json.loads(body) if body else None
        except Exception:
            parsed = body
        return e.code, parsed, dict(e.headers)


def make_png(seed: int, width: int = 480, height: int = 270) -> bytes:
    r = (seed * 47 + 40) % 256
    g = (seed * 91 + 70) % 256
    b = (seed * 137 + 110) % 256

    rows = []
    for y in range(height):
        k = y / max(1, height - 1)
        rr = int(r * (1 - k) + 20 * k)
        gg = int(g * (1 - k) + 24 * k)
        bb = int(b * (1 - k) + 32 * k)
        rows.append(b"\x00" + bytes((rr, gg, bb)) * width)
    raw = b"".join(rows)

    def chunk(t: bytes, d: bytes) -> bytes:
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xFFFFFFFF)

    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
        + chunk(b"IDAT", zlib.compress(raw, 6))
        + chunk(b"IEND", b"")
    )


def upload_one(app_id, game, name, data, resume_demo=False):
    file_id = hashlib.sha256(data).hexdigest()
    size = len(data)

    status, manifest, _ = req(
        "POST", "/v1/manifest",
        json.dumps({
            "appId": app_id,
            "appName": game,
            "deviceName": DEVICE,
            "files": [{"fileId": file_id, "name": name, "size": size}],
        }).encode(),
        {"Content-Type": "application/json"},
    )
    if status != 200:
        print(f"[manifest] {name} -> {status} {manifest}")
        return False

    need = any(f["fileId"] == file_id for f in manifest.get("missing", []))
    if not need:
        print(f"[skip] {name} 已存在")
        return True

    offset = 0
    if resume_demo:
        st, _, hdrs = req("HEAD", f"/v1/file/{file_id}")
        if st == 206:
            offset = int(hdrs.get("X-Received", "0"))

    while offset < size:
        end = min(offset + CHUNK, size)
        chunk = data[offset:end]
        st, body, _ = req(
            "PUT", f"/v1/file/{file_id}", chunk,
            {
                "Content-Type": "application/octet-stream",
                "Content-Range": f"bytes {offset}-{end - 1}/{size}",
            },
        )
        if st not in (200, 202, 204):
            print(f"[put] {name} @{offset} -> {st} {body}")
            return False
        offset = end
        print(f"[put] {name} {offset}/{size}")

    print(f"[done] {name} ({file_id[:12]}…) 来源={DEVICE}")
    return True


def main():
    global DEVICE

    ap = argparse.ArgumentParser()
    ap.add_argument("--app-id", type=int, default=4115450)
    ap.add_argument("--game", default="测试游戏")
    ap.add_argument("--count", type=int, default=3)
    ap.add_argument("--size", type=int, default=0, help="忽略（保留兼容）")
    ap.add_argument("--device", default=DEVICE)
    ap.add_argument("--resume-demo", action="store_true")
    args = ap.parse_args()
    DEVICE = args.device

    st, ping, _ = req("GET", "/v1/ping")
    print("ping:", st, ping)
    if st != 200:
        return

    base = f"{args.app_id}_20261029"
    ok = 0
    for i in range(args.count):
        name = f"{base}{210000 + i:06d}_{i + 1}.png"
        data = make_png(args.app_id + i)
        if upload_one(args.app_id, args.game, name, data, args.resume_demo):
            ok += 1
    print(f"完成 {ok}/{args.count}")


if __name__ == "__main__":
    main()
