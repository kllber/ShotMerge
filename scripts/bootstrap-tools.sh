#!/usr/bin/env bash
# 把 .NET 8 SDK 与 Node LTS 安装到工程内 .tools/，不碰系统。
# 需在 Bazzite 桌面终端执行（不要在 Flatpak 沙箱内）。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TOOLS="$ROOT/.tools"
mkdir -p "$TOOLS"
TMPROOT="$TOOLS/tmp"
mkdir -p "$TMPROOT"
export TMPDIR="$TMPROOT"

DOTNET_DIR="$TOOLS/dotnet"
if [[ ! -x "$DOTNET_DIR/dotnet" ]]; then
  echo "安装 .NET 8 SDK -> $DOTNET_DIR"
  TMP="$(mktemp -d)"
  curl -sSL https://dot.net/v1/dotnet-install.sh -o "$TMP/dotnet-install.sh"
  bash "$TMP/dotnet-install.sh" --channel 8.0 --install-dir "$DOTNET_DIR"
  rm -rf "$TMP"
else
  echo ".NET 已存在：$DOTNET_DIR"
fi

NODE_VERSION="${NODE_VERSION:-20.18.0}"
NODE_DIR="$TOOLS/node"
if [[ ! -x "$NODE_DIR/bin/node" ]]; then
  echo "安装 Node $NODE_VERSION -> $NODE_DIR"
  TMP="$(mktemp -d)"
  URL="https://nodejs.org/dist/v${NODE_VERSION}/node-v${NODE_VERSION}-linux-x64.tar.xz"
  curl -sSL "$URL" -o "$TMP/node.tar.xz"
  mkdir -p "$NODE_DIR"
  tar -xJf "$TMP/node.tar.xz" -C "$NODE_DIR" --strip-components=1
  rm -rf "$TMP"
else
  echo "Node 已存在：$NODE_DIR"
fi

cat <<EOF

完成。把下面两行加入当前 shell：

  export DOTNET_ROOT="$DOTNET_DIR"
  export PATH="$DOTNET_DIR:$NODE_DIR/bin:\$PATH"

EOF
