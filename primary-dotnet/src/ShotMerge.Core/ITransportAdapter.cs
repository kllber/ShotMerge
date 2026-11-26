namespace ShotMerge.Core;

/// <summary>
/// 传输适配器抽象。业务层只依赖本接口，
/// 未来新增 云 / USB / Tailscale 等传输方式时只需实现新适配器。
/// </summary>
public interface ITransportAdapter
{
    string Name { get; }

    Task<IReadOnlyList<PeerInfo>> DiscoverAsync(CancellationToken ct);

    Task<PairResult> PairAsync(PeerInfo peer, string pairingCode, CancellationToken ct);

    Task<ISession> OpenSessionAsync(PeerInfo peer, string token, CancellationToken ct);
}

public interface ISession : IAsyncDisposable
{
    Task<ManifestResult> ExchangeManifestAsync(GameBatch batch, CancellationToken ct);

    /// <summary>流式分块上传，可断点续传。</summary>
    Task UploadFileAsync(ScreenshotFile file, Stream content, IProgress<long>? progress, CancellationToken ct);

    Task<bool> VerifyAsync(string fileId, CancellationToken ct);
}
