using System.Net;
using System.Text.Json;
using CloudflareFastCDN.Services;
using CloudflareFastCDN.Settings;
using CloudflareFastCDN.Utils;
using CloudflareFastCDN.Web;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace CloudflareFastCDN.Tests;

public sealed class QuickToolsTests : IDisposable
{
    private readonly string _originalDirectory = Directory.GetCurrentDirectory();
    private readonly string _testDirectory = Path.Combine(Path.GetTempPath(), $"CloudflareFastCDN.QuickToolsTests-{Guid.NewGuid():N}");
    private readonly string _ipFile;
    private readonly string _cacheFile;

    public QuickToolsTests()
    {
        Directory.CreateDirectory(_testDirectory);
        Directory.SetCurrentDirectory(_testDirectory);
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);
        Program.CurrentSelection = SelectionResult.Empty;
        _ipFile = Path.Combine(_testDirectory, "ip.txt");
        _cacheFile = Path.Combine(_testDirectory, "subnet_cache.json");
        File.WriteAllLines(_ipFile, new[] { "104.16.0.0/13", "172.64.0.0/13" });
    }

    [Fact]
    public void TryParseTargetHandlesSingleIpAndCidrs()
    {
        Assert.True(QuickToolsApi.TryParseTarget("104.16.1.23", 5, out var single, out _));
        Assert.Single(single);
        Assert.Equal(IPAddress.Parse("104.16.1.23"), single[0].IP);
        Assert.Equal("指定 IP", single[0].Source);

        Assert.True(QuickToolsApi.TryParseTarget("104.16.1.99/24", 5, out var slash24, out _));
        Assert.Equal(5, slash24.Count);
        Assert.Equal(5, slash24.Select(item => item.IP).Distinct().Count());
        Assert.All(slash24, item =>
        {
            Assert.Equal("104.16.1.0/24", item.Source);
            var bytes = item.IP.GetAddressBytes();
            Assert.Equal(104, bytes[0]);
            Assert.Equal(16, bytes[1]);
            Assert.Equal(1, bytes[2]);
            Assert.InRange(bytes[3], 1, 254);
        });

        // /30 仅有 2 个可用主机地址，请求 5 个时最多返回 2 个不重复地址
        Assert.True(QuickToolsApi.TryParseTarget("192.0.2.0/30", 5, out var slash30, out _));
        Assert.Equal(2, slash30.Count);
        Assert.True(slash30.Select(item => item.IP.ToString()).ToHashSet().SetEquals(new[] { "192.0.2.1", "192.0.2.2" }));

        Assert.True(QuickToolsApi.TryParseTarget("192.0.2.5/32", 3, out var slash32, out _));
        Assert.Equal("192.0.2.5", Assert.Single(slash32).IP.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-ip")]
    [InlineData("256.1.1.1")]
    [InlineData("104.16.1")]
    [InlineData("::1")]
    [InlineData("104.16.1.0/33")]
    [InlineData("104.16.1.0/-1")]
    [InlineData("104.16.1.0/24/24")]
    public void TryParseTargetRejectsInvalidInputs(string input)
    {
        Assert.False(QuickToolsApi.TryParseTarget(input, 3, out var targets, out var error));
        Assert.Empty(targets);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public async Task ProbeAsyncSortsFastestFirstAndAveragesMultipleProbes()
    {
        var cache = new SubnetCache(_ipFile, _cacheFile);
        cache.Load();
        cache.AddOrUpdate("104.16.1.0/24", 90);
        cache.AddOrUpdate("172.64.2.0/24", 110);

        var probeAttempts = new Dictionary<IPAddress, int>();
        var response = await QuickToolsApi.ProbeAsync(
            new QuickHttpProbeRequest { Mode = "cache", Count = 3, Probes = 2 },
            CancellationToken.None,
            (ip, _) =>
            {
                lock (probeAttempts)
                {
                    probeAttempts[ip] = probeAttempts.GetValueOrDefault(ip) + 1;
                }

                var prefix = ip.GetAddressBytes()[0];
                if (prefix == 172)
                {
                    return Task.FromResult((false, TimeSpan.Zero, "Timeout"));
                }

                var delay = ip.GetAddressBytes()[3] % 2 == 0 ? 120 : 80;
                return Task.FromResult((true, TimeSpan.FromMilliseconds(delay), string.Empty));
            },
            cache);

        Assert.True(response.Ok);
        Assert.Equal(3, response.Results.Count);
        Assert.All(probeAttempts.Values, attempts => Assert.Equal(2, attempts));
        // 成功的排在前面且按延迟升序，失败的排在后面
        var successFlags = response.Results.Select(item => item.Success).ToList();
        Assert.True(successFlags.IndexOf(false) < 0 || successFlags.LastIndexOf(true) < successFlags.IndexOf(false));
        var delays = response.Results.Where(item => item.Success).Select(item => item.DelayMs!.Value).ToList();
        Assert.Equal(delays.OrderBy(value => value), delays);
    }

    [Fact]
    public async Task ProbeAsyncReturnsErrorWhenCacheIsEmpty()
    {
        var emptyCache = new SubnetCache(_ipFile, _cacheFile);
        emptyCache.Load();

        var response = await QuickToolsApi.ProbeAsync(
            new QuickHttpProbeRequest { Mode = "cache", Count = 3 },
            CancellationToken.None,
            (_, _) => Task.FromResult((true, TimeSpan.FromMilliseconds(50), string.Empty)),
            emptyCache);

        Assert.False(response.Ok);
        Assert.Contains("子网缓存为空", response.Message);
    }

    [Fact]
    public async Task ManualAssignUpdatesDnsSelectionAndDashboardWhilePreservingOtherRanks()
    {
        var top1Target = new DnsTarget("cloudflare-1", "top1.example.com", 1);
        var top2Target = new DnsTarget("cloudflare-1", "top2.example.com", 2);
        var oldTop1 = new AssignedIp(IPAddress.Parse("192.0.2.1"), TimeSpan.FromMilliseconds(120), 1, new[] { top1Target });
        var oldTop2 = new AssignedIp(IPAddress.Parse("192.0.2.2"), TimeSpan.FromMilliseconds(150), 2, new[] { top2Target });
        Program.CurrentSelection = new SelectionResult(new[] { oldTop1, oldTop2 });
        DashboardState.SetAssignedIps(new[] { (1, "192.0.2.1", 120d), (2, "192.0.2.2", 150d) });

        var manager = new FakeDnsManager();
        var setup = new DnsSetup(new[] { new DnsUpdateProvider("cloudflare-1", "Cloudflare", manager) }, new[] { top1Target, top2Target });
        var newIp = IPAddress.Parse("104.16.1.88");

        var (statusCode, response) = await Program.ManualAssignRankAsync(
            2,
            newIp,
            delayMs: 95.5,
            CancellationToken.None,
            dnsSetupOverride: setup);

        Assert.Equal(StatusCodes.Status200OK, statusCode);
        Assert.True(response.Ok);
        Assert.Equal(95.5, response.BaselineMs);
        Assert.Equal(("top2.example.com", "104.16.1.88"), Assert.Single(manager.Updates));

        // CurrentSelection 同步更新 Top2，Top1 保持不变
        var current = Program.CurrentSelection;
        Assert.Equal(oldTop1.IP, current.AssignedIps.Single(item => item.Rank == 1).IP);
        var updatedTop2 = current.AssignedIps.Single(item => item.Rank == 2);
        Assert.Equal(newIp, updatedTop2.IP);
        Assert.Equal(TimeSpan.FromMilliseconds(95.5), updatedTop2.BaselineDelay);

        var status = JsonSerializer.Deserialize(DashboardState.GetStatusJson(), WebJsonContext.Default.StatusResponse)!;
        Assert.Equal("192.0.2.1", status.AssignedIps.Single(item => item.Rank == 1).Ip);
        var statusTop2 = status.AssignedIps.Single(item => item.Rank == 2);
        Assert.Equal("104.16.1.88", statusTop2.Ip);
        Assert.Equal(95.5, statusTop2.BaselineMs);
        Assert.Equal(95.5, statusTop2.LastDelayMs);
        Assert.True(statusTop2.LastCheckOk);
    }

    [Fact]
    public async Task ManualAssignProbesBaselineWhenOmittedAndAllowsZeroBaselineEstablishmentOnNextRecheck()
    {
        var top1Target = new DnsTarget("cloudflare-1", "top1.example.com", 1);
        var manager = new FakeDnsManager();
        var setup = new DnsSetup(new[] { new DnsUpdateProvider("cloudflare-1", "Cloudflare", manager) }, new[] { top1Target });
        var newIp = IPAddress.Parse("104.16.2.10");

        // 探测失败时仍更新 DNS，基线记为 0
        var (statusCode, response) = await Program.ManualAssignRankAsync(
            1,
            newIp,
            delayMs: null,
            CancellationToken.None,
            (_, _) => Task.FromResult((false, TimeSpan.Zero, "Timeout")),
            setup);

        Assert.Equal(StatusCodes.Status200OK, statusCode);
        Assert.True(response.Ok);
        Assert.Null(response.BaselineMs);
        var assigned = Assert.Single(Program.CurrentSelection.AssignedIps);
        Assert.Equal(TimeSpan.Zero, assigned.BaselineDelay);

        // 下一次健康复检自动建立基线延迟
        var failures = await Program.ValidateAssignedIps(
            new[] { assigned },
            manual: true,
            _ => Task.FromResult((3, TimeSpan.FromMilliseconds(330), string.Empty)),
            _ => Task.CompletedTask);

        Assert.Empty(failures);
        Assert.Equal(TimeSpan.FromMilliseconds(110), assigned.BaselineDelay);
    }

    [Fact]
    public async Task ManualAssignRejectsUnconfiguredRankAndBusyState()
    {
        var top1Target = new DnsTarget("cloudflare-1", "top1.example.com", 1);
        var manager = new FakeDnsManager();
        var setup = new DnsSetup(new[] { new DnsUpdateProvider("cloudflare-1", "Cloudflare", manager) }, new[] { top1Target });

        var (missingStatus, missingResp) = await Program.ManualAssignRankAsync(
            3,
            IPAddress.Parse("104.16.1.1"),
            100,
            CancellationToken.None,
            dnsSetupOverride: setup);
        Assert.Equal(StatusCodes.Status400BadRequest, missingStatus);
        Assert.False(missingResp.Ok);
        Assert.Empty(manager.Updates);

        await Program.SelectionLock.WaitAsync();
        try
        {
            var (busyStatus, busyResp) = await Program.ManualAssignRankAsync(
                1,
                IPAddress.Parse("104.16.1.1"),
                100,
                CancellationToken.None,
                dnsSetupOverride: setup);
            Assert.Equal(StatusCodes.Status409Conflict, busyStatus);
            Assert.False(busyResp.Ok);
            Assert.Empty(manager.Updates);
        }
        finally
        {
            Program.SelectionLock.Release();
        }
    }

    public void Dispose()
    {
        Program.CurrentSelection = SelectionResult.Empty;
        if (File.Exists("settings.json"))
        {
            File.Delete("settings.json");
        }
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);
        Directory.SetCurrentDirectory(_originalDirectory);
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    private sealed class FakeDnsManager : IDnsRecordManager
    {
        public string ProviderName => "Cloudflare";
        public List<(string Domain, string Ip)> Updates { get; } = new();

        public Task<bool> AddOrUpdateARecord(string fullDomain, string ipAddress)
        {
            Updates.Add((fullDomain, ipAddress));
            return Task.FromResult(true);
        }
    }
}
