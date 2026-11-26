#!/usr/bin/env bash
# 无界面运行主机接收服务（用于本地测试，不开 UI）。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/env.sh"

export SHOTMERGE_SCREENSHOT_ROOT="${SHOTMERGE_SCREENSHOT_ROOT:-$ROOT/.sandbox/screenshots}"
export SHOTMERGE_WORK_ROOT="${SHOTMERGE_WORK_ROOT:-$ROOT/.sandbox/work}"
export SHOTMERGE_LISTEN="${SHOTMERGE_LISTEN:-127.0.0.1}"
export SHOTMERGE_PORT="${SHOTMERGE_PORT:-8765}"

cd "$ROOT/primary-dotnet"
dotnet run --no-restore --project src/ShotMerge.Headless
