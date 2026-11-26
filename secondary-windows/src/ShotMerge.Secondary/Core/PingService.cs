using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ShotMerge.Secondary;

/// <summary>
/// 与 Decky 次端一致的 UDP 在线查询响应器。
/// 只在次端启动时监听 8766；无后台轮询，不影响上传。
/// 主机器点击连接页“刷新”时发来带访问令牌的 ping，正确则回 pong。
/// </summary>
public sealed class PingService : IDisposable
{
    private const int Port = 8766;
    private readonly object _gate = new();
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private string _token = "";
    private string _deviceName = "";

    public bool Start(string token, string deviceName)
    {
        Stop();
        if (string.IsNullOrWhiteSpace(token)) return false;

        lock (_gate)
        {
            try
            {
                _token = token;
                _deviceName = deviceName;
                _cts = new CancellationTokenSource();
                _udp = new UdpClient(new IPEndPoint(IPAddress.Any, Port));
                _loop = Task.Run(() => LoopAsync(_udp, _cts.Token));
                return true;
            }
            catch (Exception ex)
            {
                SecondaryLog.Warn("在线查询 UDP 8766 监听失败：" + ex.Message);
                _udp?.Dispose();
                _udp = null;
                _cts?.Dispose();
                _cts = null;
                return false;
            }
        }
    }

    public void UpdateTokenAndDevice(string token, string deviceName)
    {
        lock (_gate)
        {
            _token = token;
            _deviceName = deviceName;
        }
    }

    private async Task LoopAsync(UdpClient udp, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try { result = await udp.ReceiveAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { continue; }

                try
                {
                    using var doc = JsonDocument.Parse(result.Buffer);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    if (doc.RootElement.TryGetProperty("type", out var type) &&
                        !string.Equals(type.GetString(), "shotmerge-ping", StringComparison.Ordinal))
                        continue;
                    if (!doc.RootElement.TryGetProperty("token", out var token) ||
                        !string.Equals(token.GetString(), _token, StringComparison.Ordinal))
                        continue;

                    var reply = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        type = "shotmerge-pong",
                        device = _deviceName,
                    });
                    await udp.SendAsync(reply, result.RemoteEndPoint, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    // 单个畸形请求不能杀掉监听。
                }
            }
        }
        finally
        {
            try { udp.Dispose(); } catch { }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            try { _cts?.Cancel(); } catch { }
            try { _udp?.Close(); } catch { }
            _udp = null;
            _cts?.Dispose();
            _cts = null;
            _loop = null;
        }
    }

    public void Dispose() => Stop();
}
