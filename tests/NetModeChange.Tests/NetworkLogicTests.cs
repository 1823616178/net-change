using System.Diagnostics;
using System.Net;
using NetModeChange.Models;
using NetModeChange.Services;
using Xunit;
using Xunit.Abstractions;

namespace NetModeChange.Tests;

public sealed class NetworkLogicTests(ITestOutputHelper output)
{
    [Fact]
    public void BuildAndParseDns_ExtractsIpv4AddressesPastCnameAndCompressionPointers()
    {
        ushort id = 0x1234;
        var query = NetworkTestService.BuildDnsQuery("www.baidu.com", id);
        Assert.Equal(0x12, query[0]);
        Assert.Equal(0x34, query[1]);

        // Craft a realistic response: 1 Question (www.baidu.com), 2 Answers:
        //   Answer 1: CNAME -> www.a.shifen.com (using 0xC00C name pointer)
        //   Answer 2: A     -> 110.242.68.3     (using 0xC00C name pointer)
        var packet = new List<byte>
        {
            0x12, 0x34, // ID
            0x81, 0x80, // QR=1, Standard response, NoError
            0x00, 0x01, // QDCOUNT=1
            0x00, 0x02, // ANCOUNT=2
            0x00, 0x00, // NSCOUNT=0
            0x00, 0x00, // ARCOUNT=0
        };
        // Question: 3www5baidu3com0 + QTYPE(A) + QCLASS(IN)
        packet.AddRange(query.AsSpan(12).ToArray());

        // Answer 1: pointer 0xC00C, TYPE=5 (CNAME), CLASS=1, TTL=60, RDLENGTH=4, RDATA=2hi0
        packet.AddRange([0xC0, 0x0C, 0x00, 0x05, 0x00, 0x01, 0x00, 0x00, 0x00, 0x3C, 0x00, 0x04, 0x02, (byte)'h', (byte)'i', 0x00]);
        // Answer 2: pointer 0xC00C, TYPE=1 (A), CLASS=1, TTL=60, RDLENGTH=4, RDATA=110.242.68.3
        packet.AddRange([0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x3C, 0x00, 0x04, 110, 242, 68, 3]);

        var parsed = NetworkTestService.ParseDnsResponse(packet.ToArray(), id);
        Assert.Equal(2, parsed.AnswerCount);
        Assert.Single(parsed.IPv4Addresses);
        Assert.Equal(IPAddress.Parse("110.242.68.3"), parsed.IPv4Addresses[0]);
    }

    [Fact]
    public void ParseDnsResponse_RejectsMismatchedIdAndErrors()
    {
        byte[] nxDomain =
        [
            0x12, 0x34,
            0x81, 0x83, // RCODE=3 (NXDOMAIN)
            0x00, 0x00,
            0x00, 0x00,
            0x00, 0x00,
            0x00, 0x00,
        ];

        Assert.Throws<InvalidOperationException>(() => NetworkTestService.ParseDnsResponse(nxDomain, 0x9999));
        var ex = Assert.Throws<InvalidOperationException>(() => NetworkTestService.ParseDnsResponse(nxDomain, 0x1234));
        Assert.Contains("错误码 3", ex.Message);
    }

    [Fact]
    public void MergeBackup_PreservesOriginalAdaptersAndAppendsNewlyConnectedAdapters()
    {
        var originalEth = new RouteMetricSetting(7, "以太网", true, 25, "{AAA-111}", true, 25, 0, 0);
        var existing = new RouteBackup([originalEth]);

        var current = new[]
        {
            // Same adapter (case-insensitive GUID) after metric was already modified to 50 -> MUST NOT overwrite original!
            new RouteMetricSetting(7, "以太网", false, 50, "{aaa-111}", false, 50, 0, 0),
            // Newly plugged 4G RNDIS adapter -> MUST be appended so restore resets it too!
            new RouteMetricSetting(21, "以太网 2", true, 35, "{BBB-222}", true, 35, 0, 0),
        };

        var merged = NetworkAdapterService.MergeBackup(existing, current);
        Assert.Equal(2, merged.Settings.Count);
        Assert.True(merged.Settings[0].AutomaticMetric);
        Assert.Equal(25, merged.Settings[0].InterfaceMetric);
        Assert.Equal("{BBB-222}", merged.Settings[1].InterfaceGuid);
        Assert.True(merged.Settings[1].AutomaticMetric);
    }

    [Fact]
    public async Task NetworkTestService_InvalidAdapterIp_FailsGracefullyWithoutThrowing()
    {
        var badAdapter = new NetworkAdapterInfo(
            InterfaceIndex: 99,
            InterfaceGuid: "{00000000-0000-0000-0000-000000000000}",
            Name: "BrokenNIC",
            Description: "Test",
            IPv4Address: string.Empty,
            Gateway: "192.168.1.1",
            DnsServers: [],
            AutomaticMetric: true,
            InterfaceMetric: 25,
            RouteMetric: 0,
            IsDefault: false);

        var service = new NetworkTestService();
        var results = await service.RunTestsAsync(badAdapter, null, CancellationToken.None);

        Assert.Single(results);
        Assert.False(results[0].Success);
        Assert.Equal("本机配置", results[0].StepName);
    }

    [Fact]
    public void NativeIpHelper_LoopbackPing_SucceedsWithoutSubprocess()
    {
        var ping = NativeIpHelper.SendIcmpEcho(IPAddress.Loopback, IPAddress.Loopback, timeoutMs: 1000);
        Assert.True(ping.Success, ping.StatusMessage);
        Assert.True(ping.RoundTripMs >= 0);
    }

    [Fact]
    public async Task NativeNetworkAdapterDiscovery_CompletesFastAndReturnsValidMetadata()
    {
        var service = new NetworkAdapterService();
        var sw = Stopwatch.StartNew();
        var (adapters, health) = await service.GetAdaptersWithHealthAsync(CancellationToken.None);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 5000, $"Native adapter discovery took too long: {sw.ElapsedMilliseconds}ms");
        Assert.NotNull(health);
        output.WriteLine($"Discovery took {sw.ElapsedMilliseconds} ms; WCM running={health.IsServiceRunning}, err={health.ServiceWin32Error}");

        foreach (var adapter in adapters)
        {
            output.WriteLine(
                $"ifIndex={adapter.InterfaceIndex} Name={adapter.Name} Guid={adapter.InterfaceGuid} "
                + $"IP={adapter.IPv4Address} GW={adapter.Gateway} Auto={adapter.AutomaticMetric} IfMetric={adapter.InterfaceMetric} "
                + $"RouteMetric={adapter.RouteMetric} Default={adapter.IsDefault} Type={adapter.InterfaceType} "
                + $"HW={adapter.HardwareInterface} Virtual={adapter.IsVirtual} HasV6={adapter.HasIPv6} "
                + $"V6Auto={adapter.IPv6AutomaticMetric} V6Metric={adapter.IPv6InterfaceMetric} WCM={adapter.WcmTracking} "
                + $"DNS=[{string.Join(',', adapter.DnsServers)}]");

            Assert.True(adapter.InterfaceIndex > 0);
            Assert.True(Guid.TryParse(adapter.InterfaceGuid, out _), $"Invalid GUID: {adapter.InterfaceGuid}");
            Assert.True(IPAddress.TryParse(adapter.IPv4Address, out _), $"Invalid IPv4: {adapter.IPv4Address}");
            Assert.True(IPAddress.TryParse(adapter.Gateway, out _), $"Invalid Gateway: {adapter.Gateway}");

            if (IPAddress.TryParse(adapter.Gateway, out var gwIp))
            {
                var neighbor = NativeIpHelper.GetNeighborState(adapter.InterfaceIndex, gwIp);
                output.WriteLine($"  Neighbor({gwIp}): Found={neighbor.Found} State={neighbor.StateName} Reachable={neighbor.IsReachable}");
            }
        }

        // Verify at most one adapter is marked default
        Assert.True(adapters.Count(a => a.IsDefault) <= 1);
    }

    [Fact]
    public void UsbDeviceDiscovery_EnumeratesCleanly()
    {
        var ports = UsbDeviceDiscovery.GetSerialPorts();
        var usbIfaces = UsbDeviceDiscovery.GetQuectelUsbInterfaces();
        Assert.NotNull(ports);
        Assert.NotNull(usbIfaces);
    }
}
