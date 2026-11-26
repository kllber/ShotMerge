#!/usr/bin/env bash
# 开发期把 Decky 插件链接到 ~/homebrew/plugins（唯一会在工程外创建的东西）。
# 卸载：rm -f "$HOME/homebrew/plugins/shotmerge"
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SRC="$ROOT/secondary-decky"
DEST="$HOME/homebrew/plugins/shotmerge"

echo "!! 这会在工程外创建一个符号链接：$DEST"
echo "!! 仅用于 Decky 加载插件，可随时删除。"
read -r -p "继续? [y/N] " ans
[[ "$ans" == "y" || "$ans" == "Y" ]] || { echo "已取消"; exit 0; }

mkdir -p "$HOME/homebrew/plugins"
ln -sfn "$SRC" "$DEST"
echo "已链接：$DEST -> $SRC"
echo "请到 Decky 设置中重载插件。"
