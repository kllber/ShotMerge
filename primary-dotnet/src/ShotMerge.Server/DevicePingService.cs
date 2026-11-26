using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ShotMerge.Server;

/// <summary>
/// 主机器“刷新”按钮使用的一次性 UDP 探测。
/// 只在用户点击刷新时调用；不会后台轮询，也不会修改设备记录。
/// </summary>
public static class DevicePingService
{
    public const int PingPort = 8766;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(900);

    public static async Task<HashSet<string>> QueryAsync(
        IReadOnlyList<DeviceRecord> devices,
        string token,
        CancellationToken ct = default)
    {
        var online = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(token) || devices.Count == 0)
            return online;

        var tasks = devices.Select(device => QueryOneAsync(device, token, ct)).ToArray();
        var results = await Task.WhenAll(tasks);
        foreach (var name in results)
        {
            if (!string.IsNullOrWhiteSpace(name))
                online.Add(name);
        }

        return online;
    }

    private static async Task<string?> QueryOneAsync(
        DeviceRecord device,
        string token,
        CancellationToken ct)
    {
        if (!IPAddress.TryParse(device.LastIp, out var ip))
            return null;

        try
        {
            using var udp = new UdpClient(ip.AddressFamily);
            var payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "shotmerge-ping",
                token,
                device = AppConfig.DeviceName,
            });

            await udp.SendAsync(
                payload,
                new IPEndPoint(ip, PingPort),
                ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            var response = await udp.ReceiveAsync(timeout.Token);
            if (!response.RemoteEndPoint.Address.Equals(ip))
                return null;

            using var json = JsonDocument.Parse(response.Buffer);
            if (json.RootElement.TryGetProperty("type", out var type) &&
                string.Equals(type.GetString(), "shotmerge-pong", StringComparison.Ordinal))
            {
                return device.DeviceName;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 单台设备超时视为离线，不影响其他设备。
        }
        catch
        {
            // 网络错误/响应格式错误都按未响应处理。
        }

        return null;
    }
}
