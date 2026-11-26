using ShotMerge.Core;

namespace ShotMerge.Transport.Lan;

/// <summary>局域网传输适配器（HTTP/TLS + Token）。骨架，协议见 docs/传输协议规格.md。</summary>
public sealed class LanTransportAdapter : ITransportAdapter
{
    public string Name => "lan-http";

    public Task<IReadOnlyList<PeerInfo>> DiscoverAsync(CancellationToken ct)
    {
        // TODO: mDNS `_shotmerge._tcp` / UDP 广播 / 手动 IP
        throw new NotImplementedException();
    }

    public Task<PairResult> PairAsync(PeerInfo peer, string pairingCode, CancellationToken ct)
    {
        // TODO: POST /v1/pair，换取长期 Token，并固定服务端证书指纹
        throw new NotImplementedException();
    }

    public Task<ISession> OpenSessionAsync(PeerInfo peer, string token, CancellationToken ct)
    {
        // TODO: POST /v1/session
        throw new NotImplementedException();
    }
}

internal sealed class LanSession : ISession
{
    private readonly HttpClient _http;

    public LanSession(HttpClient http) => _http = http;

    public Task<ManifestResult> ExchangeManifestAsync(GameBatch batch, CancellationToken ct)
    {
        // TODO: POST /v1/manifest，分页提交
        throw new NotImplementedException();
    }

    public Task UploadFileAsync(ScreenshotFile file, Stream content, IProgress<long>? progress, CancellationToken ct)
    {
        // TODO: PUT /v1/file/{sha256}，Content-Range 分块；先 HEAD 查询续传 offset
        throw new NotImplementedException();
    }

    public Task<bool> VerifyAsync(string fileId, CancellationToken ct)
    {
        // TODO: 服务端校验 sha256
        throw new NotImplementedException();
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
