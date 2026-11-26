#!/usr/bin/env bash
# 初始化 .NET 解决方案并添加项目（不修改工程外任何内容）。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/scripts/env.sh"
cd "$ROOT/primary-dotnet"

if [[ ! -f ShotMerge.sln ]]; then
  dotnet new sln -n ShotMerge
fi

dotnet sln ShotMerge.sln add \
  src/ShotMerge.Core/ShotMerge.Core.csproj \
  src/ShotMerge.Transport.Lan/ShotMerge.Transport.Lan.csproj \
  src/ShotMerge.App/ShotMerge.App.csproj

echo "已生成 primary-dotnet/ShotMerge.sln"
