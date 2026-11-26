using System.Net.Http;
using System.Text.Json;
using ShotMerge.Core;

namespace ShotMerge.Server;

/// <summary>
/// 游戏名解析：按 AppID 联网查询 Steam 商店。
/// - 优先使用配置语言；
/// - 如果商店返回“没有”，再用美区英文试一次（部分游戏有区域限制）；
/// - 网络失败/商店查不到时，只读本地 Steam appmanifest 的 name 兜底；
/// - 只缓存成功结果；旧的“查不到”缓存会被忽略并清除。
/// 本地兜底只读单个 AppID 的 manifest，不扫描截图/游戏文件。
/// </summary>
public sealed class GameNameResolver : IDisposable
{
    public sealed class CacheEntry
    {
        public string? Name { get; set; }
        public DateTime FetchedAt { get; set; }
        public bool Found { get; set; }
    }

    private enum QueryOutcome
    {
        Found,
        NotFound,
        Error,
    }

    private readonly record struct QueryResult(QueryOutcome Outcome, string? Name);

    private static readonly SemaphoreSlim CacheFileLock = new(1, 1);

    private readonly HttpClient _http;
    private readonly string _cachePath;
    private readonly string _language;
    private readonly Dictionary<long, CacheEntry> _cache = new();
    private readonly object _cacheLock = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly bool _networkDisabled;

    private DateTime _lastNetworkCall = DateTime.MinValue;
    private DateTime _networkCooldownUntil = DateTime.MinValue;

    public GameNameResolver()
        : this(
            AppConfig.GameNameLanguage,
            Path.Combine(AppConfig.DataRoot, "config", "game-names.json"))
    {
    }

    public GameNameResolver(string language, string cachePath)
    {
        _language = string.IsNullOrWhiteSpace(language) ? "schinese" : language;
        _cachePath = cachePath;
        _networkDisabled = Environment.GetEnvironmentVariable("SHOTMERGE_DISABLE_NETWORK") == "1";
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        LoadCache();
    }

    public async Task<string?> ResolveAsync(long appId, CancellationToken ct = default)
    {
        var special = Naming.SpecialGameName(appId);
        if (special is not null) return special;

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(appId, out var cached) &&
                cached.Found &&
                !string.IsNullOrWhiteSpace(cached.Name))
            {
                return cached.Name;
            }
        }

        if (_networkDisabled)
            return await TryLocalFallbackAsync(appId, ct);

        if (DateTime.UtcNow < _networkCooldownUntil)
            return await TryLocalFallbackAsync(appId, ct);

        var result = await QueryNetworkAsync(appId, ct);
        if (result.Outcome == QueryOutcome.Found && !string.IsNullOrWhiteSpace(result.Name))
        {
            await StoreAsync(appId, result.Name!, ct);
            return result.Name;
        }

        if (result.Outcome == QueryOutcome.Error)
            _networkCooldownUntil = DateTime.UtcNow.AddSeconds(60);

        // 商店网络失败（例如 Schannel/代理/证书问题）或查不到时，
        // 使用本地安装清单里的官方名字。只读 appmanifest，不扫描库。
        return await TryLocalFallbackAsync(appId, ct);
    }

    private async Task<QueryResult> QueryNetworkAsync(long appId, CancellationToken ct)
    {
        var primary = await QueryOnceAsync(appId, _language, cc: null, ct);
        if (primary.Outcome != QueryOutcome.NotFound)
            return primary;

        // 当前区域/语言下商店没有返回时，用美区英文再试一次。
        return await QueryOnceAsync(appId, "english", "us", ct);
    }

    private async Task<QueryResult> QueryOnceAsync(
        long appId,
        string language,
        string? cc,
        CancellationToken ct)
    {
        try
        {
            var since = DateTime.UtcNow - _lastNetworkCall;
            var minInterval = TimeSpan.FromMilliseconds(150);
            if (since < minInterval) await Task.Delay(minInterval - since, ct);
            _lastNetworkCall = DateTime.UtcNow;

            var url = $"https://store.steampowered.com/api/appdetails?appids={appId}" +
                      $"&l={Uri.EscapeDataString(language)}&filters=basic";

            if (!string.IsNullOrWhiteSpace(cc))
                url += $"&cc={Uri.EscapeDataString(cc)}";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("ShotMerge/0.1");

            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!response.IsSuccessStatusCode)
                return new QueryResult(QueryOutcome.Error, null);

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

            if (!doc.RootElement.TryGetProperty(appId.ToString(), out var entry))
                return new QueryResult(QueryOutcome.NotFound, null);

            if (!entry.TryGetProperty("success", out var success) ||
                success.ValueKind != JsonValueKind.True)
            {
                return new QueryResult(QueryOutcome.NotFound, null);
            }

            if (!entry.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("name", out var nameElement))
            {
                return new QueryResult(QueryOutcome.NotFound, null);
            }

            var name = nameElement.GetString();
            return string.IsNullOrWhiteSpace(name)
                ? new QueryResult(QueryOutcome.NotFound, null)
                : new QueryResult(QueryOutcome.Found, name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var reason = ex is TaskCanceledException
                ? "网络超时或无法连接 Steam 商店"
                : ex.Message;
            var inner = ex.InnerException?.Message;
            AppLog.Warn(
                $"查询游戏名失败 appId={appId}: {reason}" +
                (string.IsNullOrWhiteSpace(inner) ? "" : $" ({inner})"));
            return new QueryResult(QueryOutcome.Error, null);
        }
    }

    private async Task<string?> TryLocalFallbackAsync(long appId, CancellationToken ct)
    {
        var localName = SteamGameLibrary.TryGetGameName(appId);
        if (string.IsNullOrWhiteSpace(localName)) return null;

        AppLog.Info($"本地 Steam 清单补名：appId={appId} -> {localName}");
        await StoreAsync(appId, localName!, ct);
        return localName;
    }

    private async Task StoreAsync(long appId, string name, CancellationToken ct)
    {
        lock (_cacheLock)
        {
            _cache[appId] = new CacheEntry
            {
                Name = name,
                Found = true,
                FetchedAt = DateTime.UtcNow,
            };
        }

        await SaveCacheAsync(ct);
    }

    private void LoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath)) return;
            var map = JsonSerializer.Deserialize<Dictionary<long, CacheEntry>>(
                File.ReadAllText(_cachePath));
            if (map is null) return;

            lock (_cacheLock)
            {
                foreach (var kv in map)
                {
                    // 忽略旧的“查不到”缓存，避免一次临时失败永久锁死。
                    if (kv.Value.Found && !string.IsNullOrWhiteSpace(kv.Value.Name))
                        _cache[kv.Key] = kv.Value;
                }
            }
        }
        catch
        {
            // 缓存损坏则忽略
        }
    }

    private async Task SaveCacheAsync(CancellationToken ct)
    {
        await CacheFileLock.WaitAsync(ct);
        await _saveLock.WaitAsync(ct);
        try
        {
            var merged = new Dictionary<string, CacheEntry>();

            try
            {
                if (File.Exists(_cachePath))
                {
                    var disk = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(
                        File.ReadAllText(_cachePath));
                    if (disk is not null)
                    {
                        foreach (var kv in disk)
                        {
                            if (kv.Value.Found && !string.IsNullOrWhiteSpace(kv.Value.Name))
                                merged[kv.Key] = kv.Value;
                        }
                    }
                }
            }
            catch { }

            lock (_cacheLock)
            {
                foreach (var kv in _cache)
                    merged[kv.Key.ToString()] = kv.Value;
            }

            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(
                merged, new JsonSerializerOptions { WriteIndented = true });
            var temp = _cachePath + ".tmp";
            await File.WriteAllTextAsync(temp, json, ct);
            File.Move(temp, _cachePath, overwrite: true);
        }
        catch
        {
            // 缓存写入失败不影响主流程
        }
        finally
        {
            _saveLock.Release();
            CacheFileLock.Release();
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _saveLock.Dispose();
    }
}
