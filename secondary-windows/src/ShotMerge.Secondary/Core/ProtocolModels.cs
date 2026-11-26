using System.Text;
using System.Text.Json;

namespace ShotMerge.Secondary;

public sealed class ManifestFile
{
    public string FileId { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
}

public sealed class ManifestRequest
{
    public long AppId { get; set; }
    public string AppName { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public List<ManifestFile> Files { get; set; } = new();
}

public sealed class ManifestResponse
{
    public List<ManifestFile> Missing { get; set; } = new();
    public List<string> Have { get; set; } = new();
    public List<string> Excluded { get; set; } = new();
}

public sealed class ExclusionItem
{
    public string Name { get; set; } = "";
    public long AppId { get; set; }
}

public sealed class ExclusionsResponse
{
    public List<ExclusionItem> Excluded { get; set; } = new();
}

public sealed record PutResult(int Status, string Outcome, string RawBody);

public sealed class HostException : Exception
{
    public HostException(string message, int? status = null, string? body = null)
        : base(message)
    {
        Status = status;
        Body = body;
    }

    public int? Status { get; }
    public string? Body { get; }
}

public sealed class HostClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _token;

    public HostClient(SecondaryConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Host))
            throw new InvalidOperationException("主机地址为空");

        _baseUrl = $"http://{config.Host.Trim()}:{Math.Clamp(config.Port, 1, 65535)}";
        _token = config.Token.Trim();
        DeviceNameForRequest = config.DeviceName;

        var handler = new HttpClientHandler
        {
            // 次端只访问局域网主机；不跟随系统代理，避免被代理/企业网络配置误伤。
            UseProxy = false,
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
    }

    public async Task<string> PingAsync(CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Get, "/v1/ping");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(response, body, "/v1/ping");
        return body;
    }

    public async Task<ManifestResponse> ManifestAsync(
        long appId,
        string appName,
        IReadOnlyList<ManifestFile> files,
        CancellationToken ct)
    {
        var payload = new ManifestRequest
        {
            AppId = appId,
            AppName = appName ?? "",
            DeviceName = DeviceNameForRequest,
            Files = files.ToList(),
        };
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        using var request = CreateRequest(HttpMethod.Post, "/v1/manifest");
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(response, body, "/v1/manifest");
        return JsonSerializer.Deserialize<ManifestResponse>(body, JsonOptions)
               ?? throw new HostException("主机返回空 manifest 响应", (int)response.StatusCode, body);
    }

    public async Task<HashSet<string>> ExclusionsAsync(CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Get, "/v1/exclusions");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(response, body, "/v1/exclusions");
        var parsed = JsonSerializer.Deserialize<ExclusionsResponse>(body, JsonOptions);
        return new HashSet<string>(
            parsed?.Excluded.Select(x => x.Name).Where(x => !string.IsNullOrWhiteSpace(x))
                ?? Enumerable.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>返回已收字节；404 视为 0。</summary>
    public async Task<long> HeadAsync(string fileId, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Head, "/v1/file/" + Uri.EscapeDataString(fileId));
        using var response = await _http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if ((int)response.StatusCode == 404) return 0;
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(response, body, "/v1/file/{hash}");

        if ((int)response.StatusCode != 206) return 0;
        if (response.Headers.TryGetValues("X-Received", out var values))
        {
            var value = values.FirstOrDefault();
            if (long.TryParse(value, out var received)) return Math.Max(0, received);
        }
        return 0;
    }

    public async Task<PutResult> PutAsync(
        string fileId,
        byte[] chunk,
        long start,
        long endExclusive,
        long total,
        CancellationToken ct)
    {
        using var request = CreateRequest(
            HttpMethod.Put, "/v1/file/" + Uri.EscapeDataString(fileId));
        request.Content = new ByteArrayContent(chunk);
        request.Content.Headers.ContentType =
            new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.TryAddWithoutValidation(
            "Content-Range", $"bytes {start}-{endExclusive - 1}/{total}");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureSuccess(response, body, "/v1/file/{hash}");

        var outcome = "";
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("outcome", out var outcomeElement))
                    outcome = outcomeElement.GetString() ?? "";
            }
            catch
            {
                // 202 等响应可能不是 JSON；保留原始 body 让上层判断状态。
            }
        }

        return new PutResult((int)response.StatusCode, outcome, body);
    }

    public string DeviceNameForRequest { get; set; } = "";

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        if (string.IsNullOrWhiteSpace(_token))
            throw new HostException("令牌为空");
        var request = new HttpRequestMessage(method, _baseUrl + path);
        request.Headers.TryAddWithoutValidation("X-Token", _token);
        return request;
    }

    private static void EnsureSuccess(HttpResponseMessage response, string body, string path)
    {
        if (response.IsSuccessStatusCode) return;
        throw new HostException(
            $"HTTP {(int)response.StatusCode} {path}: {TrimBody(body)}",
            (int)response.StatusCode,
            body);
    }

    private static string TrimBody(string body) =>
        string.IsNullOrWhiteSpace(body) ? "" :
        body.Length <= 300 ? body : body[..300] + "...";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public void Dispose() => _http.Dispose();
}
