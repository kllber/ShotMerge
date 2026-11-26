#!/usr/bin/env bash
# 统一的本地工具链环境（全部指向工程内，避免写入用户目录）。
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

export DOTNET_ROOT="$ROOT/.tools/dotnet"
export PATH="$DOTNET_ROOT:$ROOT/.tools/node/bin:$PATH"

export DOTNET_CLI_HOME="$ROOT/.tools/home"
export NUGET_PACKAGES="$ROOT/.tools/nuget"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

# 避免反复构建留下大量 MSBuild 复用节点（每个都占一点 CPU）。
export MSBUILDDISABLENODEREUSE=1
export DOTNET_CLI_USE_MSBUILD_SERVER=0

# 开发模式：软件数据根目录指向仓库根目录（便携版默认用 exe 所在目录）。
export SHOTMERGE_DATA_ROOT="${SHOTMERGE_DATA_ROOT:-$ROOT}"

mkdir -p "$DOTNET_CLI_HOME" "$NUGET_PACKAGES"
