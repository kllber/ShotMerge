#!/usr/bin/env bash
# 运行主机端（开发模式，仅本机回环 + 工程内 .sandbox）
# 使用 --no-restore 避免每次启动都去联网检查 NuGet，启动更快。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/env.sh"

export SHOTMERGE_SCREENSHOT_ROOT="${SHOTMERGE_SCREENSHOT_ROOT:-$ROOT/.sandbox/screenshots}"
export SHOTMERGE_WORK_ROOT="${SHOTMERGE_WORK_ROOT:-$ROOT/.sandbox/work}"
export SHOTMERGE_LISTEN="${SHOTMERGE_LISTEN:-127.0.0.1}"
export SHOTMERGE_PORT="${SHOTMERGE_PORT:-8765}"

cd "$ROOT/primary-dotnet"
dotnet run --no-restore --project src/ShotMerge.App
