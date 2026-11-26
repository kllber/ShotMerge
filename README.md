<p align="center">
  <img src="docs/assets/readme-banner.png" alt="ShotMerge - 多设备 Steam 截图汇聚" width="100%">
</p>

<p align="center">
  <a href="https://github.com/kllber/ShotMerge/releases/tag/v0.1.0">
    <img src="https://img.shields.io/badge/version-v0.1.0-4C8DFF?style=flat-square" alt="version">
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/badge/license-Apache--2.0-4C8DFF?style=flat-square" alt="license">
  </a>
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-4C8DFF?style=flat-square" alt="Windows">
  <img src="https://img.shields.io/badge/platform-SteamOS%20%2F%20Decky-7A8CFF?style=flat-square" alt="SteamOS / Decky">
  <img src="https://img.shields.io/badge/.NET-8-512BD4?style=flat-square" alt=".NET 8">
  <a href="https://github.com/kllber/ShotMerge/releases">
    <img src="https://img.shields.io/github/downloads/kllber/ShotMerge/total?style=flat-square" alt="downloads">
  </a>
</p>

# ShotMerge

**把散落在不同设备上的 Steam 截图，收进一个完整的游戏相册。**

同一款游戏，白天在 Windows 电脑上玩，晚上又在 Steam Deck 或另一台电脑上玩；截图因此分散在不同设备、不同目录里，时间线断了，手动合并还容易重名覆盖。

ShotMerge 用一个 **Windows 主要机器版本** 作为汇聚点，再用 **Windows 或 SteamOS 次要机器版本** 把其他设备的截图自动送回来。归档、去重、相册和封面统一由主端完成，原截图文件名保持不变。

## 它解决什么问题？

- **截图不再分散**：Windows 电脑、另一台 Windows 电脑、SteamOS 掌机的截图都能汇总到一个相册。
- **同一游戏只有一个文件夹**：按 `游戏名_AppID` 归档，不再靠手工整理。
- **不会重名覆盖**：原文件名保留；同名同内容只留一份，同名不同内容会报告冲突。
- **不用云盘**：局域网直连，截图始终在自己的电脑上。
- **边玩边收**：次端监听新截图，游戏退出后优先上传，已经传过的不会重复传。

## 下载哪个版本？

> **第一次使用，请先安装 Windows 主要机器版本。完整图文教程在主端软件里。**

| 你的设备 | 下载安装包 | 它做什么 |
| --- | --- | --- |
| Windows 主电脑 | **[ShotMerge-Windows-Primary-v0.1.0.zip](https://github.com/kllber/ShotMerge/releases/download/v0.1.0/ShotMerge-Windows-Primary-v0.1.0.zip)** | 接收、归档、相册、封面、教程；所有截图的汇聚点 |
| 另一台 Windows 电脑 | **[ShotMerge-Windows-Secondary-v0.1.0.zip](https://github.com/kllber/ShotMerge/releases/download/v0.1.0/ShotMerge-Windows-Secondary-v0.1.0.zip)** | 只负责监听本机截图并上传到主端，带托盘和开机自启动 |
| SteamOS / Steam Deck / Bazzite | **[ShotMerge-SteamOS-Decky-v0.1.0.zip](https://github.com/kllber/ShotMerge/releases/download/v0.1.0/ShotMerge-SteamOS-Decky-v0.1.0.zip)** | Decky 插件，负责掌机截图上传 |

一台设备安装一个角色：主电脑装主端，其他电脑/掌机装对应的次端。

不想自己挑？直接去 **[最新 Release](https://github.com/kllber/ShotMerge/releases/latest)** 下载。

## 三步开始

### 1. 安装主端

把 `ShotMerge-Windows-Primary` 解压到可写目录，运行 `ShotMerge.App.exe`。  
第一次打开会显示图文教程，建议按教程选择 Steam 外部副本目录。

### 2. 配置主端连接

在主端打开 **连接 → 局域网配置**：

- 打开“允许局域网访问”
- 确认端口，默认 `8765`
- 设置一个访问令牌
- 重启主端让监听生效
- 记下页面显示的局域网 IP

### 3. 配置次端

在另一台电脑或掌机上安装对应的次端，填写：

```text
主端 IP
端口
访问令牌
设备名
```

次端选择自己的 Steam 截图外部副本目录，保存后点“测试连接”。  
之后正常游戏、截图，退出游戏时次端会优先上传，主端自动归档。

## 主要功能

### Windows 主端

- 常驻托盘，接收次端上传
- 按 `游戏名_AppID` 归档，保留原文件名
- 哈希去重、冲突不覆盖
- 游戏相册、全屏看图、搜索、日期排序
- 自定义游戏封面
- 游戏退出后自动整理新截图
- 同名多格式旧图清理（只移动，不删除）
- 用户数据备份/恢复
- 首次使用图文教程

### Windows 次端

- 独立伴生应用，带托盘和开机自启动
- 监听本机截图目录，自动上传
- 游戏退出后优先上传
- 断点续传、失败重试、排除名单
- 校验主机文件是否还存在
- 本机副本相册，可主动删除本机原图
- 显示当前运行中的 Steam 游戏

### SteamOS Decky 次端

- QAM 状态面板 + 全屏控制面板
- 监听 Steam 外部副本目录
- 游戏退出后优先上传
- SQLite 状态 + 断点续传
- 排除名单同步
- 本机副本相册管理

## 不做什么

ShotMerge 不注入游戏、不读写游戏内存、不做 Overlay、不挂钩键鼠、不装驱动、不修改游戏文件、不拦截游戏网络，也不需要管理员权限。

主端和次端只通过局域网通信，不需要注册账号，不需要上传到云盘。

## 文档与教程

- **完整图文教程在 Windows 主要机器版本内**，左侧底部“使用教程”。
- 次端是伴生上传工具，不包含主端的完整教程。
- 主端连接页会显示当前局域网 IP 和访问令牌。

## 构建

<details>
<summary>给开发者：从源码构建</summary>

需要 .NET 8 SDK。

```bash
dotnet build primary-dotnet/ShotMerge.sln
dotnet run --project primary-dotnet/tests/ShotMerge.Smoke/ShotMerge.Smoke.csproj
```

Windows 次端：

```bash
dotnet build secondary-windows/ShotMerge.Secondary.sln
dotnet run --project secondary-windows/tests/ShotMerge.Secondary.Tests/ShotMerge.Secondary.Tests.csproj
```

SteamOS Decky 次端见 `secondary-decky/README.md`。

</details>

## 许可证

Apache-2.0。欢迎在遵守许可证的前提下使用、修改和分发。
