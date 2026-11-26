using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ShotMerge.Core;

namespace ShotMerge.Server;

/// <summary>
/// 主机接收服务（Kestrel）。
/// 开发模式默认只监听 127.0.0.1，且读写限定在工程内 .sandbox/，
/// 不修改任何系统网络配置，也不会碰真实 Steam 截图目录。
/// </summary>
public static class ServerHost
{
    public static async Task RunAsync(CancellationToken ct)
    {
        var guard = new SafetyGuard(AppConfig.DataRoot, AppConfig.AllowExternalRoot);
        var root = Path.GetFullPath(AppConfig.ScreenshotRoot);
        var work = Path.GetFullPath(AppConfig.WorkRoot);
        guard.EnsureWritable(root);
        guard.EnsureWritable(work);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(work);

        using var autoOrganizer = new HostAutoOrganizer(root);
        autoOrganizer.Start(ct);

        var archive = new ArchiveStore(root);
        await ArchiveStore.ArchiveLock.WaitAsync(ct);
        try
        {
            archive.EnsureSpecialFolderName(Naming.SteamShellAppId);
        }
        finally
        {
            ArchiveStore.ArchiveLock.Release();
        }
        var indexPath = Path.Combine(work, "index.json");
        HashIndex index;
        try
        {
            index = await HashIndex.LoadAsync(root, indexPath, ct);
            // 索引文件丢失/被清空但归档仍有内容时重建，避免客户端把历史图重新上传。
            if (index.Count == 0 && Directory.Exists(root) &&
                (Directory.EnumerateDirectories(root).Any() ||
                 Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly).Any()))
            {
                AppLog.Warn("哈希索引为空，开始扫描归档目录重建索引");
                index = await HashIndex.RebuildAsync(root, indexPath, ct);
                AppLog.Info($"哈希索引重建完成：{index.Count} 条");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("哈希索引读取失败，开始重建：" + ex.Message);
            index = await HashIndex.RebuildAsync(root, indexPath, ct);
            AppLog.Info($"哈希索引重建完成：{index.Count} 条");
        }
        var sources = SourceRegistry.Load(work, root);
        var devices = DeviceRegistry.Load(work);
        using var nameResolver = new GameNameResolver();
        var pending = new ConcurrentDictionary<string, PendingFile>(StringComparer.OrdinalIgnoreCase);
        var uploadLock = new SemaphoreSlim(AppConfig.MaxParallelUploads);
        var dirty = 0;

        // 批量上传时不要每张图都重写整个索引；最多 2 秒落一次盘。
        var flushTask = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(2000, ct);
                    if (Interlocked.Exchange(ref dirty, 0) == 1)
                    {
                        await index.SaveAsync(ct);
                        await sources.SaveAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLog.Error("flush error", ex); }
        }, ct);

        // 客户端可能 manifest 后断线/重装，pending 不能永久占着“正在进行”。
        var pendingMaxAge = TimeSpan.FromMinutes(5);
        var pendingReaper = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    var now = DateTime.UtcNow;
                    foreach (var pair in pending)
                    {
                        if (now - pair.Value.LastSeenUtc < pendingMaxAge) continue;
                        if (pending.TryRemove(pair.Key, out var stale))
                        {
                            TransferCenter.Update(
                                stale.RecordId,
                                TransferState.Failed,
                                100,
                                "等待超时（客户端未继续上传）");
                        }
                    }
                    TransferCenter.ExpireWaiting(pendingMaxAge);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLog.Error("pending reaper error", ex); }
        }, ct);

        var builder = WebApplication.CreateBuilder();

        // 绿色版：Data Protection 密钥也放在软件目录，不写系统盘。
        builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(AppConfig.DataRoot, "data", "keys")))
            .SetApplicationName("ShotMerge");

        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Listen(IPAddress.Parse(AppConfig.ListenAddress), AppConfig.Port);
            o.Limits.MaxRequestBodySize = 64L * 1024 * 1024;
        });

        var app = builder.Build();

        static bool Auth(HttpRequest r, string expected) =>
            r.Headers.TryGetValue("X-Token", out var v) &&
            string.Equals(v.ToString(), expected, StringComparison.Ordinal);

        app.MapGet("/v1/ping", (HttpRequest req) =>
            Auth(req, AppConfig.Token)
                ? Results.Ok(new { protocolVersion = 1, device = Environment.MachineName, port = AppConfig.Port })
                : Results.Unauthorized());

        app.MapPost("/v1/session", (HttpRequest req) =>
            Auth(req, AppConfig.Token)
                ? Results.Ok(new
                {
                    sessionId = Guid.NewGuid().ToString("N"),
                    capabilities = new
                    {
                        maxChunk = 4 * 1024 * 1024,
                        maxParallel = AppConfig.MaxParallelUploads,
                    },
                })
                : Results.Unauthorized());

        app.MapGet("/v1/exclusions", (HttpRequest req) =>
            Auth(req, AppConfig.Token)
                ? Results.Ok(new
                {
                    excluded = ExclusionStore.Load(work).Snapshot()
                        .Select(x => new { name = x.Name, appId = x.AppId })
                        .ToArray(),
                })
                : Results.Unauthorized());

        // 清单交换：只回缺失项；已拥有项直接跳过。
        app.MapPost("/v1/manifest", async (ManifestRequest body, HttpRequest req, CancellationToken token) =>
        {
            if (!Auth(req, AppConfig.Token)) return Results.Unauthorized();
            if (body.AppId <= 0) return Results.BadRequest(new { error = "invalid appId" });

            var have = new List<string>();
            var excluded = new List<string>();
            var missingFiles = new List<ManifestFile>();
            var exclusions = ExclusionStore.Load(work);

            foreach (var f in body.Files ?? new List<ManifestFile>())
            {
                if (string.IsNullOrWhiteSpace(f.FileId) || string.IsNullOrWhiteSpace(f.Name))
                    continue;

                // fileId 会直接拼进 work/<hash>.part；必须是完整 SHA-256，
                // 不能接受 ../ 或任意字符串，否则可越界写入工作目录。
                if (!IsSha256Hex(f.FileId))
                    return Results.BadRequest(new { error = "invalid fileId" });

                // 只接受该 AppID 的合法截图文件名，避免异常文件名污染归档目录
                if (!ScreenshotName.TryParse(f.Name, out var nameAppId) || nameAppId != body.AppId)
                    continue;

                // 用户在主机器删除并标记“永不上传”的照片，不再进入待传队列。
                if (exclusions.IsExcluded(f.Name))
                {
                    excluded.Add(f.Name);
                    continue;
                }

                var indexedPath = index.GetPath(f.FileId);
                if (indexedPath is not null && File.Exists(indexedPath))
                {
                    have.Add(f.FileId);
                    continue;
                }

                missingFiles.Add(f);
            }

            // 全部已拥有时不必联网解析游戏名。
            var deviceName = string.IsNullOrWhiteSpace(body.DeviceName)
                ? "未知设备"
                : body.DeviceName!;
            var ip = req.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";

            devices.Record(deviceName, ip, missingFiles.Count);
            await devices.SaveAsync(token);

            if (missingFiles.Count == 0)
                return Results.Ok(new { missing = Array.Empty<object>(), have, excluded });

            var resolvedName = await nameResolver.ResolveAsync(body.AppId, token) ?? body.AppName;

            var missing = new List<object>();
            foreach (var f in missingFiles)
            {
                // 同一文件重复 manifest（重装插件、重新扫描）复用原传输记录，
                // 避免“待上传”卡片越积越多。
                pending.TryGetValue(f.FileId, out var previous);
                var recordId = previous?.RecordId ?? TransferCenter.Add(
                    TransferKind.Upload,
                    deviceName,
                    resolvedName ?? $"AppID {body.AppId}",
                    f.Name);

                if (previous is not null)
                    TransferCenter.Update(recordId, TransferState.Waiting, 0, "等待上传");

                pending[f.FileId] = new PendingFile(
                    body.AppId, resolvedName, deviceName, f.Name, f.Size,
                    recordId, DateTime.UtcNow);
                missing.Add(new { fileId = f.FileId, name = f.Name, size = f.Size });
            }

            return Results.Ok(new { missing, have, excluded });
        });

        // 续传查询：返回已收到的字节数。
        app.MapMethods("/v1/file/{hash}", new[] { "HEAD" }, (HttpContext ctx, string hash) =>
        {
            if (!Auth(ctx.Request, AppConfig.Token))
            {
                ctx.Response.StatusCode = 401;
                return Task.CompletedTask;
            }

            if (!IsSha256Hex(hash))
            {
                ctx.Response.StatusCode = 400;
                return Task.CompletedTask;
            }

            if (pending.TryGetValue(hash, out var headMeta))
                pending[hash] = headMeta with { LastSeenUtc = DateTime.UtcNow };

            var part = PartPath(work, hash);
            if (!File.Exists(part))
            {
                ctx.Response.StatusCode = 404;
                return Task.CompletedTask;
            }

            ctx.Response.StatusCode = 206;
            ctx.Response.Headers["X-Received"] = new FileInfo(part).Length.ToString();
            return Task.CompletedTask;
        });

        // 分块上传：Content-Range: bytes start-end/total，可断点续传。
        app.MapPut("/v1/file/{hash}", async (string hash, HttpRequest req, CancellationToken token) =>
        {
            if (!Auth(req, AppConfig.Token)) return Results.Unauthorized();
            if (!IsSha256Hex(hash))
                return Results.BadRequest(new { error = "invalid fileId" });
            if (!pending.TryGetValue(hash, out var meta))
                return Results.BadRequest(new { error = "manifest required" });
            meta = meta with { LastSeenUtc = DateTime.UtcNow };
            pending[hash] = meta;

            if (ExclusionStore.Load(work).IsExcluded(meta.Name))
            {
                pending.TryRemove(hash, out _);
                TransferCenter.Update(
                    meta.RecordId,
                    TransferState.Failed,
                    100,
                    "已被主机器标记为永不上传");
                return Results.Ok(new { outcome = "Excluded", path = "" });
            }

            if (!TryParseRange(req.Headers.ContentRange.ToString(), out var start, out var total))
                return Results.BadRequest(new { error = "invalid Content-Range" });

            var part = PartPath(work, hash);
            await uploadLock.WaitAsync(token);
            try
            {
                var current = File.Exists(part) ? new FileInfo(part).Length : 0;
                if (start > current)
                    return Results.Conflict(new { received = current });

                var mode = start == 0 ? FileMode.Create : FileMode.OpenOrCreate;
                await using (var fs = new FileStream(part, mode, FileAccess.Write, FileShare.Read, 81920, useAsync: true))
                {
                    fs.Seek(start, SeekOrigin.Begin);
                    await req.Body.CopyToAsync(fs, token);
                    await fs.FlushAsync(token);
                    fs.Flush(flushToDisk: true);
                }

                var received = new FileInfo(part).Length;
                if (received > total)
                    return Results.BadRequest(new { error = "received exceeds total" });

                TransferCenter.Update(
                    meta.RecordId,
                    TransferState.Running,
                    total > 0 ? received * 100.0 / total : 0);

                if (received < total)
                    return Results.Accepted(value: new { received });

                CommitResult result;
                try
                {
                    result = await archive.CommitFromTempAsync(
                        meta.AppId, meta.AppName, meta.Name, part, hash, token);
                }
                catch (InvalidDataException)
                {
                    TransferCenter.Update(meta.RecordId, TransferState.Failed, 100, "哈希校验失败");
                    return Results.BadRequest(new { error = "hash mismatch" });
                }

                if (result.Outcome == CommitOutcome.Conflict)
                {
                    AppLog.Warn($"文件冲突，未覆盖：{result.Path}");
                    TransferCenter.Update(meta.RecordId, TransferState.Failed, 100, "同名不同内容，未覆盖");
                }
                else if (result.Outcome == CommitOutcome.Duplicate)
                {
                    TransferCenter.Update(meta.RecordId, TransferState.Completed, 100, "已存在，已跳过");
                }
                else
                {
                    TransferCenter.Update(meta.RecordId, TransferState.Completed, 100, "上传完成");
                }

                if (result.Outcome != CommitOutcome.Conflict)
                    index.Add(hash, result.Path);

                if (result.Outcome == CommitOutcome.Added)
                    sources.Set(result.Path, meta.DeviceName);

                pending.TryRemove(hash, out _);

                Interlocked.Exchange(ref dirty, 1);

                // 当前批次已全部收完时立即落盘；否则交给后台定时器批量保存。
                if (pending.IsEmpty)
                {
                    await index.SaveAsync(token);
                    await sources.SaveAsync(token);
                    Interlocked.Exchange(ref dirty, 0);
                }

                return Results.Ok(new
                {
                    outcome = result.Outcome.ToString(),
                    path = result.Path,
                });
            }
            finally
            {
                uploadLock.Release();
            }
        });

        AppLog.Info(
            $"接收服务启动: data={AppConfig.DataRoot} root={root} " +
            $"listen={AppConfig.ListenAddress}:{AppConfig.Port}");

        try
        {
            await ((IHost)app).RunAsync(ct);
        }
        finally
        {
            try { await pendingReaper; } catch { }
            try { await flushTask; } catch { }
            try
            {
                await index.SaveAsync(CancellationToken.None);
                await sources.SaveAsync(CancellationToken.None);
            }
            catch { }

            // 释放 Kestrel 监听端口；软重启同一端口时这很重要。
            try { await app.DisposeAsync(); } catch { }
            AppLog.Info("接收服务停止");
        }
    }

    private static string PartPath(string work, string hash) => Path.Combine(work, hash + ".part");

    /// <summary>只接受完整 SHA-256（64 位十六进制），防止 fileId 被当作路径穿越。</summary>
    private static bool IsSha256Hex(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (var c in value)
            if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }

    /// <summary>解析 "bytes start-end/total"，只需要 start 与 total。</summary>
    private static bool TryParseRange(string? range, out long start, out long total)
    {
        start = 0;
        total = -1;
        if (string.IsNullOrWhiteSpace(range)) return false;
        if (!range.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase)) return false;

        var s = range[6..];
        var slash = s.IndexOf('/');
        if (slash < 0) return false;
        if (!long.TryParse(s[(slash + 1)..], out total)) return false;

        var dash = s.IndexOf('-');
        if (dash < 0) return false;
        if (!long.TryParse(s[..dash], out start)) return false;

        return start >= 0 && total >= 0 && start <= total;
    }
}
