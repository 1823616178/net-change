using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using NetModeChange.Models;

namespace NetModeChange.Services;

internal sealed record DnsParseResult(int AnswerCount, IReadOnlyList<IPAddress> IPv4Addresses);

public sealed class NetworkTestService
{
    private const string PublicPingTarget = "223.5.5.5";
    private const int IpUnicastIfSocketOption = 31; // IP_UNICAST_IF (IPPROTO_IP)
    private static readonly Uri TestUri = new("https://www.baidu.com/");

    public async Task<IReadOnlyList<NetworkTestResult>> RunTestsAsync(
        NetworkAdapterInfo adapter,
        IProgress<NetworkTestResult>? progress,
        CancellationToken ct)
    {
        var results = new List<NetworkTestResult>();

        if (!IPAddress.TryParse(adapter.IPv4Address, out var localAddress)
            || localAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            var invalid = new NetworkTestResult(
                "本机配置",
                false,
                $"所选网卡缺少有效的 IPv4 地址（当前值：{adapter.IPv4Address}），请先刷新网卡列表。");
            results.Add(invalid);
            progress?.Report(invalid);
            return results;
        }

        IReadOnlyList<IPAddress> resolvedIps = [];

        await RunStepAsync("本机配置", _ => Task.FromResult(
            $"源地址 {adapter.IPv4Address}，网关 {adapter.Gateway}，DNS {FormatDnsServers(adapter)}"), results, progress, ct).ConfigureAwait(false);
        await RunStepAsync("网关连通", token => TestGatewayAsync(adapter, localAddress, token), results, progress, ct).ConfigureAwait(false);
        await RunStepAsync("公网 Ping", token => PingAsync(PublicPingTarget, localAddress, token), results, progress, ct).ConfigureAwait(false);
        await RunStepAsync("DNS 解析", async token =>
        {
            var (detail, addresses) = await ResolveWithAdapterDnsAsync(adapter, TestUri.Host, localAddress, token).ConfigureAwait(false);
            resolvedIps = addresses;
            return detail;
        }, results, progress, ct).ConfigureAwait(false);
        await RunStepAsync("HTTPS 访问", token => TestHttpsAsync(adapter, localAddress, resolvedIps, token), results, progress, ct).ConfigureAwait(false);

        return results;
    }

    private static string FormatDnsServers(NetworkAdapterInfo adapter) =>
        adapter.DnsServers.Count == 0 ? "未分配" : string.Join(" / ", adapter.DnsServers);

    private static async Task RunStepAsync(
        string stepName,
        Func<CancellationToken, Task<string>> test,
        ICollection<NetworkTestResult> results,
        IProgress<NetworkTestResult>? progress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        NetworkTestResult result;
        try
        {
            result = new NetworkTestResult(stepName, true, await test(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = new NetworkTestResult(stepName, false, ex.Message);
        }

        results.Add(result);
        progress?.Report(result);
    }

    private static async Task<string> TestGatewayAsync(NetworkAdapterInfo adapter, IPAddress localAddress, CancellationToken ct)
    {
        if (!IPAddress.TryParse(adapter.Gateway, out var gatewayIp) || gatewayIp.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new InvalidOperationException($"网关地址无效：{adapter.Gateway}");
        }

        try
        {
            return await PingAsync(adapter.Gateway, localAddress, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException pingError)
        {
            var neighbor = await Task.Run(
                () => NativeIpHelper.GetNeighborState(adapter.InterfaceIndex, gatewayIp),
                ct).ConfigureAwait(false);

            if (neighbor.Found && neighbor.IsReachable)
            {
                return $"邻居状态 {neighbor.StateName}，链路可达；网关未响应 Ping（可能禁用 ICMP）";
            }

            throw new InvalidOperationException(pingError.Message, pingError);
        }
    }

    private static async Task<string> PingAsync(string target, IPAddress localAddress, CancellationToken ct)
    {
        if (!IPAddress.TryParse(target, out var targetIp) || targetIp.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new InvalidOperationException($"目标 IPv4 地址无效：{target}");
        }

        var pingTask = Task.Run(() => NativeIpHelper.SendIcmpEcho(localAddress, targetIp, timeoutMs: 2500), CancellationToken.None);
        var pingResult = await pingTask.WaitAsync(ct).ConfigureAwait(false);

        if (!pingResult.Success)
        {
            throw new InvalidOperationException($"从 {localAddress} 到 {target} 的 Ping 失败（{pingResult.StatusMessage}）。");
        }

        return $"从 {localAddress} 到 {target} 正常，{pingResult.RoundTripMs} ms";
    }

    private static async Task<(string Detail, IReadOnlyList<IPAddress> Addresses)> ResolveWithAdapterDnsAsync(
        NetworkAdapterInfo adapter,
        string host,
        IPAddress localAddress,
        CancellationToken ct)
    {
        var servers = adapter.DnsServers
            .Select(value => IPAddress.TryParse(value, out var address) ? address : null)
            .Where(address => address is not null && address.AddressFamily == AddressFamily.InterNetwork)
            .Cast<IPAddress>()
            .ToList();
        if (servers.Count == 0)
        {
            throw new InvalidOperationException("所选网卡没有可用的 IPv4 DNS 服务器。");
        }

        var failures = new List<string>();
        foreach (var server in servers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var stopwatch = Stopwatch.StartNew();
                var parsed = await QueryDnsAsync(server, host, localAddress, adapter.InterfaceIndex, ct).ConfigureAwait(false);
                var ipSummary = parsed.IPv4Addresses.Count > 0 ? $" -> {parsed.IPv4Addresses[0]}" : string.Empty;
                return (
                    $"{host} 经 {server} 解析成功{ipSummary}（{parsed.AnswerCount} 条应答），{stopwatch.ElapsedMilliseconds} ms",
                    parsed.IPv4Addresses);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures.Add($"{server}: {ex.Message}");
            }
        }

        throw new InvalidOperationException(string.Join("；", failures));
    }

    private static async Task<DnsParseResult> QueryDnsAsync(
        IPAddress server,
        string host,
        IPAddress localAddress,
        int interfaceIndex,
        CancellationToken ct)
    {
        var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        var query = BuildDnsQuery(host, id);

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        TryPinSocketToInterface(udp.Client, interfaceIndex);
        udp.Client.Bind(new IPEndPoint(localAddress, 0));
        udp.Connect(server, 53);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

        try
        {
            await udp.SendAsync(query, timeoutCts.Token).ConfigureAwait(false);
            var response = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
            return ParseDnsResponse(response.Buffer, id);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("DNS 查询超时（>3s）。");
        }
    }

    internal static byte[] BuildDnsQuery(string host, ushort id)
    {
        var query = new List<byte>
        {
            (byte)(id >> 8), (byte)id,
            0x01, 0x00,
            0x00, 0x01,
            0x00, 0x00,
            0x00, 0x00,
            0x00, 0x00,
        };

        foreach (var label in host.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63)
            {
                throw new InvalidOperationException($"测试域名无效：{host}");
            }
            query.Add((byte)bytes.Length);
            query.AddRange(bytes);
        }

        query.AddRange([0x00, 0x00, 0x01, 0x00, 0x01]);
        return query.ToArray();
    }

    internal static DnsParseResult ParseDnsResponse(ReadOnlySpan<byte> data, ushort expectedId)
    {
        if (data.Length < 12 || data[0] != (byte)(expectedId >> 8) || data[1] != (byte)expectedId)
        {
            throw new InvalidOperationException("DNS 应答标识不匹配。");
        }
        if ((data[2] & 0x80) == 0)
        {
            throw new InvalidOperationException("收到的不是 DNS 应答。");
        }

        int responseCode = data[3] & 0x0F;
        if (responseCode != 0)
        {
            throw new InvalidOperationException($"DNS 返回错误码 {responseCode}。");
        }

        int questionCount = (data[4] << 8) | data[5];
        int answerCount = (data[6] << 8) | data[7];
        if (answerCount == 0)
        {
            throw new InvalidOperationException("DNS 未返回解析记录。");
        }

        int offset = 12;
        for (int q = 0; q < questionCount; q++)
        {
            if (!TrySkipDnsName(data, ref offset) || offset + 4 > data.Length)
            {
                return new DnsParseResult(answerCount, []);
            }
            offset += 4; // QTYPE + QCLASS
        }

        var ipv4Addresses = new List<IPAddress>();
        for (int a = 0; a < answerCount; a++)
        {
            if (!TrySkipDnsName(data, ref offset) || offset + 10 > data.Length)
            {
                break;
            }

            ushort type = (ushort)((data[offset] << 8) | data[offset + 1]);
            ushort @class = (ushort)((data[offset + 2] << 8) | data[offset + 3]);
            ushort rdLength = (ushort)((data[offset + 8] << 8) | data[offset + 9]);
            offset += 10;

            if (offset + rdLength > data.Length)
            {
                break;
            }

            // Type A (1), Class IN (1), 4-byte IPv4 address
            if (type == 1 && @class == 1 && rdLength == 4)
            {
                ipv4Addresses.Add(new IPAddress(data.Slice(offset, 4)));
            }

            offset += rdLength;
        }

        return new DnsParseResult(answerCount, ipv4Addresses);
    }

    private static bool TrySkipDnsName(ReadOnlySpan<byte> data, ref int offset)
    {
        int safety = 0;
        while (offset < data.Length && safety++ < 128)
        {
            byte len = data[offset];
            if (len == 0)
            {
                offset++;
                return true;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (offset + 2 > data.Length)
                {
                    return false;
                }
                offset += 2;
                return true;
            }
            if ((len & 0xC0) != 0)
            {
                return false;
            }
            offset += 1 + len;
            if (offset > data.Length)
            {
                return false;
            }
        }
        return false;
    }

    private static async Task<string> TestHttpsAsync(
        NetworkAdapterInfo adapter,
        IPAddress localAddress,
        IReadOnlyList<IPAddress> resolvedIps,
        CancellationToken ct)
    {
        bool usedFallbackDns = false;
        var candidateIps = resolvedIps;

        // If the adapter's own DNS didn't yield an IPv4 A record, still isolate DNS to this exact adapter
        // by querying public DNS (223.5.5.5) over the bound socket instead of leaking to system default DNS.
        if (candidateIps.Count == 0)
        {
            try
            {
                var fallback = await QueryDnsAsync(
                    IPAddress.Parse(PublicPingTarget),
                    TestUri.Host,
                    localAddress,
                    adapter.InterfaceIndex,
                    ct).ConfigureAwait(false);
                if (fallback.IPv4Addresses.Count > 0)
                {
                    candidateIps = fallback.IPv4Addresses;
                    usedFallbackDns = true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        if (candidateIps.Count == 0)
        {
            throw new InvalidOperationException($"未能通过该网卡解析 {TestUri.Host} 的 IPv4 地址，已避免回退到系统默认 DNS。");
        }

        IPAddress? remoteAddress = null;
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (context, token) =>
            {
                Exception? lastError = null;
                foreach (var targetIp in candidateIps)
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        TryPinSocketToInterface(socket, adapter.InterfaceIndex);
                        socket.Bind(new IPEndPoint(localAddress, 0));
                        await socket.ConnectAsync(targetIp, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                        remoteAddress = (socket.RemoteEndPoint as IPEndPoint)?.Address ?? targetIp;
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        socket.Dispose();
                        lastError = ex;
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }

                throw lastError ?? new SocketException((int)SocketError.HostUnreachable);
            },
        };

        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NetModeChange/1.0");
        using var request = new HttpRequestMessage(HttpMethod.Get, TestUri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        var stopwatch = Stopwatch.StartNew();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        int statusCode = (int)response.StatusCode;
        var remote = remoteAddress is null ? string.Empty : $"，服务器 {remoteAddress}";
        var dnsNote = usedFallbackDns ? "，经该网卡备用 DNS 解析" : string.Empty;

        if (statusCode is < 200 or >= 400)
        {
            throw new InvalidOperationException($"HTTP {statusCode} {response.ReasonPhrase}{remote}，{stopwatch.ElapsedMilliseconds} ms（源 {localAddress}{dnsNote}）");
        }

        return $"HTTP {statusCode} {response.ReasonPhrase}{remote}，{stopwatch.ElapsedMilliseconds} ms（源 {localAddress}{dnsNote}）";
    }

    private static void TryPinSocketToInterface(Socket socket, int interfaceIndex)
    {
        if (interfaceIndex <= 0)
        {
            return;
        }

        try
        {
            // On Windows, IP_UNICAST_IF expects the interface index in network byte order.
            int networkOrderIndex = IPAddress.HostToNetworkOrder(interfaceIndex);
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IpUnicastIfSocketOption, networkOrderIndex);
        }
        catch
        {
            // Fall back to source-IP Bind if socket option is unsupported.
        }
    }
}
