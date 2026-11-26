using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using ShotMerge.Core;
using ShotMerge.Secondary;

var failures = 0;
void Check(string name, bool condition, string? detail = null)
{
    if (condition)
    {
        Console.WriteLine("OK   " + name);
        return;
    }
    failures++;
    Console.WriteLine("FAIL " + name + (detail is null ? "" : " · " + detail));
}

// 文件名解析与扩展名筛选。
Check("14 位时间戳", ScreenshotName.TryParse("9999999_20261126180000_1.png", out var a1) && a1 == 9999999);
Check("13 位时间戳", ScreenshotName.TryParse("9999999_2026112618022_1.png", out var a2) && a2 == 9999999);
Check("12 位时间戳", ScreenshotName.TryParse("9999999_202611261802_1.png", out var a3) && a3 == 9999999);
Check("非法文件名", !ScreenshotName.TryParse("not_a_screenshot.png", out _));
Check("不存在的 ID 不是特殊过滤", ScreenshotName.TryParse("9999999_20261126180000_1.png", out var fake) && fake == 9999999);

// 状态库状态迁移。
var tempRoot = Path.Combine(Path.GetTempPath(), "shotmerge-secondary-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);
var statePath = Path.Combine(tempRoot, "state.json");
using (var state = new StateStore(statePath))
{
    var now = DateTime.UtcNow;
    var rec = state.UpsertSeen(
        Path.Combine(tempRoot, "x.png"), 9999999, "9999999_20261126180000_1.png", 10, now, "测试游戏");
    Check("状态初始 pending", rec.Status == "pending");
    state.MarkUploaded(rec.Path);
    Check("上传成功 uploaded", state.Get(rec.Path)?.Status == "uploaded");
    state.MarkHostMissing(rec.Path);
    Check("主机缺失 host_missing", state.Get(rec.Path)?.Status == "host_missing");
    state.MarkExcluded(rec.Path);
    Check("排除 excluded", state.Get(rec.Path)?.Status == "excluded");
}

// 本地 HTTP 假主机 + 真实次端服务，验证 manifest/HEAD/PUT/归档。
var port = FreePort();
await using var host = new FakeHost(port);
await host.StartAsync();

var shots = Path.Combine(tempRoot, "shots");
Directory.CreateDirectory(shots);
var png = Convert.FromBase64String(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
var screenshotPath = Path.Combine(shots, "9999999_20261126180000_1.png");
await File.WriteAllBytesAsync(screenshotPath, png);
File.SetLastWriteTimeUtc(screenshotPath, DateTime.UtcNow.AddSeconds(-20));

var gameExitPath = Path.Combine(shots, "9999998_20261126180000_1.png");
await File.WriteAllBytesAsync(gameExitPath, png);
File.SetLastWriteTimeUtc(gameExitPath, DateTime.UtcNow.AddSeconds(-20));
Environment.SetEnvironmentVariable("SHOTMERGE_TEST_GAME_RUNNING", "9999998");

var configDir = Path.Combine(tempRoot, "config");
Directory.CreateDirectory(configDir);
var config = new SecondaryConfig
{
    Host = "127.0.0.1",
    Port = port,
    Token = "test-token",
    DeviceName = "test-pc",
    ScreenshotRoot = shots,
    AutoUpload = true,
    ScanOnStart = true,
    SetupCompleted = true,
};
var configPath = Path.Combine(configDir, "secondary.json");
await File.WriteAllTextAsync(
    configPath,
    JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));

var configStore = new ConfigStore(configPath);
using var state2 = new StateStore(Path.Combine(tempRoot, "state2.json"));
await using var service = new UploadService(configStore, state2);

var uploaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
service.StatusChanged += status =>
{
    if (status.Uploaded >= 1) uploaded.TrySetResult(true);
};

await service.StartAsync();
var uploadOk = await Task.WhenAny(uploaded.Task, Task.Delay(TimeSpan.FromSeconds(20))) == uploaded.Task;
Check("服务上传到假主机", uploadOk);
Check("假主机收到文件内容", host.LastBytes is not null && host.LastBytes.SequenceEqual(png));
Check("状态为 uploaded", state2.Uploaded().Count >= 1);

// 游戏退出优先：9999998 先等游戏运行；模拟退出后应自动入队并上传。
await Task.Delay(TimeSpan.FromSeconds(2));
Check("游戏运行时不提前上传", state2.Uploaded().All(x => x.AppId != 9999998));
Environment.SetEnvironmentVariable("SHOTMERGE_TEST_GAME_RUNNING", "0");
var exitedUploaded = false;
for (var i = 0; i < 25; i++)
{
    await Task.Delay(200);
    if (state2.Uploaded().Any(x => x.AppId == 9999998))
    {
        exitedUploaded = true;
        break;
    }
}
Check("游戏退出后优先上传", exitedUploaded);
Environment.SetEnvironmentVariable("SHOTMERGE_TEST_GAME_RUNNING", null);
await service.StopAsync();

// 回归：测试连接不应被“截图目录还没选”拦住。
var savedRoot = configStore.Config.ScreenshotRoot;
configStore.Config.ScreenshotRoot = "";
var noRootStatus = await service.TestConnectionAsync();
Check("未选截图目录也能测试连接", string.IsNullOrWhiteSpace(noRootStatus.LastError));
configStore.Config.ScreenshotRoot = savedRoot;

var badConnection = await service.TestConnectionAsync(
    "127.0.0.1", FreePort(), "test-token", "test-pc");
Check("错误连接返回真实失败",
    !badConnection.Ok && badConnection.Message.Contains("连接失败", StringComparison.Ordinal),
    badConnection.Message);

// 主机缺失/排除的协议结果由 HostClient 单元级验证。
using (var client = new HostClient(config) { DeviceNameForRequest = "test-pc" })
{
    var manifest = await client.ManifestAsync(
        9999999,
        "测试游戏",
        new[] { new ManifestFile { FileId = new string('a', 64), Name = "9999999_20261126180000_1.png", Size = 1 } },
        CancellationToken.None);
    Check("manifest 响应 missing", manifest.Missing.Count == 1);
}

// UDP 在线查询响应器（端口被占用时跳过，避免环境相关失败）。
using (var ping = new PingService())
{
    if (ping.Start("test-token", "test-pc"))
    {
        using var udp = new UdpClient();
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "shotmerge-ping",
            token = "test-token",
            device = "host",
        });
        await udp.SendAsync(request, new IPEndPoint(IPAddress.Loopback, 8766));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var response = await udp.ReceiveAsync(cts.Token);
            using var doc = JsonDocument.Parse(response.Buffer);
            Check("UDP ping/pong",
                doc.RootElement.GetProperty("type").GetString() == "shotmerge-pong" &&
                doc.RootElement.GetProperty("device").GetString() == "test-pc");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("SKIP UDP 8766 未响应（端口可能被占用）");
        }
        ping.Stop();
    }
    else
    {
        Console.WriteLine("SKIP UDP 8766 监听失败（端口可能被占用）");
    }
}

// 相册必须按文件名里的拍摄时间新→旧排序，不能按复制/写入时间排序。
var sortRoot = Path.Combine(tempRoot, "sort-shots");
Directory.CreateDirectory(sortRoot);
var sortNames = new[]
{
    "3321460_20261126170000_1.png",
    "3321460_20261126190000_1.png",
    "3321460_20261126180000_1.png",
};
for (var i = 0; i < sortNames.Length; i++)
{
    var path = Path.Combine(sortRoot, sortNames[i]);
    await File.WriteAllBytesAsync(path, png);
    // 故意让文件修改时间与文件名拍摄时间相反。
    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(10 - i));
}
var albumOrder = LocalAlbum.Scan(sortRoot).Select(x => x.Name).ToList();
Check("相册按拍摄时间新到旧",
    albumOrder.SequenceEqual(new[]
    {
        "3321460_20261126190000_1.png",
        "3321460_20261126180000_1.png",
        "3321460_20261126170000_1.png",
    }),
    string.Join(", ", albumOrder));

// Headless 仅验证窗口 XAML 可实例化，不启动真实 GUI/托盘。
App.SetRuntime(configStore, state2, service);
var builder = AppBuilder.Configure<App>()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true });
builder.SetupWithoutStarting();
var window = new MainWindow(configStore, state2, service);
Check("次端主窗口可实例化", window is not null);
window!.Close();

try { Directory.Delete(tempRoot, recursive: true); } catch { }
Console.WriteLine(failures == 0 ? "TESTS OK" : $"TESTS FAILED: {failures}");
var exitCode = failures == 0 ? 0 : 1;
Environment.Exit(exitCode);
return exitCode;

static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

sealed class FakeHost : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, byte[]> _bytes = new(StringComparer.OrdinalIgnoreCase);
    private Task? _loop;
    public byte[]? LastBytes { get; private set; }

    public FakeHost(int port)
    {
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    public Task StartAsync()
    {
        _listener.Start();
        _loop = Task.Run(LoopAsync);
        return Task.CompletedTask;
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var req = context.Request;
        var res = context.Response;
        try
        {
            if (req.Headers["X-Token"] != "test-token")
            {
                res.StatusCode = 401;
                await WriteAsync(res, "{}");
                return;
            }

            if (req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/v1/ping")
            {
                await WriteAsync(res, "{\"protocolVersion\":1}");
                return;
            }
            if (req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/v1/exclusions")
            {
                await WriteAsync(res, "{\"excluded\":[]}");
                return;
            }
            if (req.HttpMethod == "HEAD" && req.Url?.AbsolutePath.StartsWith("/v1/file/") == true)
            {
                var id = req.Url.AbsolutePath["/v1/file/".Length..];
                if (_bytes.TryGetValue(id, out var b) && b.Length > 0)
                {
                    res.StatusCode = 206;
                    res.Headers["X-Received"] = b.Length.ToString();
                }
                else res.StatusCode = 404;
                res.Close();
                return;
            }
            if (req.HttpMethod == "POST" && req.Url?.AbsolutePath == "/v1/manifest")
            {
                using var doc = await JsonDocument.ParseAsync(req.InputStream);
                var missing = new List<object>();
                var have = new List<string>();
                var files = doc.RootElement.GetProperty("files");
                foreach (var f in files.EnumerateArray())
                {
                    var id = f.GetProperty("fileId").GetString() ?? "";
                    if (_bytes.TryGetValue(id, out var b) && b.Length > 0)
                    {
                        have.Add(id);
                        continue;
                    }
                    missing.Add(new
                    {
                        fileId = id,
                        name = f.GetProperty("name").GetString(),
                        size = f.GetProperty("size").GetInt64(),
                    });
                }
                await WriteAsync(res, JsonSerializer.Serialize(new { missing, have, excluded = Array.Empty<string>() }));
                return;
            }
            if (req.HttpMethod == "PUT" && req.Url?.AbsolutePath.StartsWith("/v1/file/") == true)
            {
                var id = req.Url.AbsolutePath["/v1/file/".Length..];
                var range = req.Headers["Content-Range"] ?? "";
                var slash = range.LastIndexOf('/');
                var total = long.Parse(range[(slash + 1)..]);
                using var ms = new MemoryStream();
                await req.InputStream.CopyToAsync(ms);
                var data = ms.ToArray();
                var current = _bytes.GetOrAdd(id, _ => Array.Empty<byte>());
                _bytes[id] = current.Concat(data).ToArray();
                LastBytes = data;
                if (_bytes[id].Length >= total)
                {
                    res.StatusCode = 200;
                    await WriteAsync(res, "{\"outcome\":\"Added\"}");
                }
                else
                {
                    res.StatusCode = 202;
                    await WriteAsync(res, "{\"received\":" + _bytes[id].Length + "}");
                }
                return;
            }

            res.StatusCode = 404;
            await WriteAsync(res, "{}");
        }
        catch (Exception)
        {
            try { res.StatusCode = 500; res.Close(); } catch { }
        }
    }

    private static async Task WriteAsync(HttpListenerResponse res, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        res.ContentType = "application/json";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        if (_loop is not null) try { await _loop; } catch { }
        _cts.Dispose();
    }
}
