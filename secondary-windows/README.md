# ShotMerge Windows 次要机

这是 ShotMerge 的 **Windows 次要机器版本**，是主要机器版本的伴生软件。

它只负责：

- 监听本机 Steam 外部副本目录；
- 把截图上传到主要机器版本；
- 断点续传、冲突保留、排除名单同步；
- 游戏退出后优先上传；
- 查看/删除本机副本照片。

它不提供主机端的归档、相册、教程和完整管理功能；第一次使用请先安装主要机器版本，完整教程也在主要机器版本中。

## 与主端隔离

次端刻意使用独立应用身份，避免和主端冲突：

```text
显示名：ShotMerge 次要机
exe：ShotMerge.Secondary.exe
配置：<安装目录>\config\secondary.json
状态：<安装目录>\data\secondary-state.json
日志：<安装目录>\logs\secondary.log
开机启动值：ShotMergeSecondary
```

不要把它和主端放在同一个安装目录，也不要共用主端的 `config` / `data`。

## 构建

```bash
source scripts/env.sh
dotnet build secondary-windows/src/ShotMerge.Secondary/ShotMerge.Secondary.csproj
```

Windows 自包含发布：

```bash
dotnet publish secondary-windows/src/ShotMerge.Secondary/ShotMerge.Secondary.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=false \
  -o secondary-windows/publish/win-x64
```

## 验证

```bash
dotnet run --project secondary-windows/tests/ShotMerge.Secondary.Tests/ShotMerge.Secondary.Tests.csproj
```

测试覆盖文件名解析、状态迁移、manifest/HEAD/PUT 上传和主机缺失响应。

## 性能设计

- 空闲时不枚举进程、不扫描目录、不解码图片；
- 只有存在待判定截图时才调用主端的 Steam 只读检测逻辑；
- 上传按文件流式读取，不把整张图读进内存；
- 本机相册只在打开页面时扫描，按批加载缩略图；
- 不启动 Kestrel，不监听 HTTP 端口；
- UDP 8766 只负责主端“刷新在线状态”的一次性查询；
- 图片解码只在打开本机相册/大图时发生。

目标待机内存不接近主端的 200 MB；具体数值需在 Windows 实机测量。

## 首次使用

首次启动会先显示伴生软件提示：

> 这是 Windows 版本的次要机器版本，是主要机器版本的伴生软件。  
> 第一次使用请先安装主要机器版本；完整教程也在主要机器版本中。

确认后再填写主机 IP、端口、访问令牌、设备名和截图目录。

## 当前实机待验证

- Windows 首次启动提示和最小化托盘；
- `HKCU\...\Run\ShotMergeSecondary` 开机自启动；
- 与主端同机/虚拟机局域网联调；
- 游戏退出优先上传；
- AVIF/HEIC 等本机相册缩略图；
- 长时间待机内存和 CPU。
