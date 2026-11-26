#!/usr/bin/env bash
# 一次性编译（代码改动后运行它，然后再用 run-*.sh 启动）。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/env.sh"

dotnet build "$ROOT/primary-dotnet/ShotMerge.sln" -v m
