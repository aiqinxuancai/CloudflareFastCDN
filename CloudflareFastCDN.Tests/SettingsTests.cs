using System.Text.Json;
using CloudflareFastCDN.Services;
using CloudflareFastCDN.Settings;
using CloudflareFastCDN.Utils;
using Xunit;

namespace CloudflareFastCDN.Tests;

public sealed class SettingsTests : IDisposable
{
    private const string SettingsFile = "settings.json";
    private readonly string _originalDirectory = Directory.GetCurrentDirectory();
    private readonly string _testDirectory = Path.Combine(Path.GetTempPath(), $"CloudflareFastCDN.SettingsTests-{Guid.NewGuid():N}");

    public SettingsTests()
    {
        Directory.CreateDirectory(_testDirectory);
        Directory.SetCurrentDirectory(_testDirectory);
    }

    [Fact]
    public void EnvironmentVariablesAreMigratedOnceIntoSettingsFile()
    {
        var environment = new Dictionary<string, string>
        {
            ["CLOUDFLARE_KEY"] = "cf-token-1234",
            ["DOMAINS"] = "a.example.com, B.example.com.",
            ["CLOUDFLARE_DOMAINS2"] = "c.example.com",
            ["CLOUDFLARE_DOMAINS3"] = "a.example.com",
            ["TENCENTCLOUD_SECRET_ID"] = "tc-id",
            ["TENCENTCLOUD_SECRET_KEY"] = "tc-key",
            ["TENCENTCLOUD_DOMAINS3"] = "t.example.cn",
            ["MAX_IPS"] = "123",
            ["BANDWIDTH_PRIORITY"] = "true",
            ["HTTP_PROBE_HEADERS"] = "X-Probe:one;X-Token:two",
            ["WEB_PORT"] = "8080",
            ["PING_THREADS"] = "not-a-number"
        };

        SettingsManager.Initialize(new[] { "--RUN_MINUTES=15" }, isDocker: false, environment.GetValueOrDefault);

        var settings = SettingsManager.Current;
        Assert.True(File.Exists(SettingsFile));
        Assert.Equal(AppSettings.CurrentVersion, JsonDocument.Parse(File.ReadAllText(SettingsFile)).RootElement.GetProperty("version").GetInt32());
        Assert.Equal("cf-token-1234", settings.Dns.Cloudflare.ApiToken);
        Assert.Equal(new[] { ("a.example.com", (int?)1), ("b.example.com", 1), ("c.example.com", 2) },
            settings.Dns.Cloudflare.Domains.Select(domain => (domain.Name, domain.Rank)));
        Assert.Equal(("t.example.cn", (int?)3), Assert.Single(settings.Dns.TencentCloud.Domains.Select(domain => (domain.Name, domain.Rank))));
        Assert.Equal(123, settings.Selection.MaxIps);
        Assert.Equal(8, settings.Selection.PingThreads);
        Assert.True(settings.Selection.BandwidthPriority);
        Assert.Equal("two", settings.Http.ProbeHeaders["X-Token"]);
        Assert.Equal(15, settings.Schedule.RunMinutes);
        Assert.Equal(8080, AppConfig.WebPort);

        // 迁移只进行一次：之后环境变量不再生效
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false,
            new Dictionary<string, string> { ["CLOUDFLARE_KEY"] = "other", ["MAX_IPS"] = "999" }.GetValueOrDefault);
        Assert.Equal("cf-token-1234", SettingsManager.Current.Dns.Cloudflare.ApiToken);
        Assert.Equal(123, SettingsManager.Current.Selection.MaxIps);
    }

    [Fact]
    public void DockerIgnoresCommandLineArguments()
    {
        SettingsManager.Initialize(new[] { "--RUN_MINUTES=15" }, isDocker: true, _ => null);

        Assert.Equal(60, SettingsManager.Current.Schedule.RunMinutes);
        Assert.Equal("0.0.0.0", AppConfig.WebHost);
    }

    [Fact]
    public void LegacySettingsFileIsMigratedWithEnvironmentTakingPrecedence()
    {
        File.WriteAllText(SettingsFile, """
            {
              "values": {
                "CLOUDFLARE_KEY": "file-token",
                "CLOUDFLARE_DOMAINS": "a.example.com",
                "MAX_IPS": "200",
                "RUN_MINUTES": "30"
              }
            }
            """);

        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false,
            new Dictionary<string, string> { ["MAX_IPS"] = "300" }.GetValueOrDefault);

        var settings = SettingsManager.Current;
        Assert.Equal(300, settings.Selection.MaxIps);
        Assert.Equal(30, settings.Schedule.RunMinutes);
        Assert.Equal("file-token", settings.Dns.Cloudflare.ApiToken);
        Assert.Equal(1, Assert.Single(settings.Dns.Cloudflare.Domains).Rank);
        Assert.True(File.Exists(SettingsFile + ".v1.bak"));
        Assert.Contains("\"version\"", File.ReadAllText(SettingsFile));
    }

    [Fact]
    public void HandEditedSettingsFileIsSanitized()
    {
        File.WriteAllText(SettingsFile, """
            {
              // 手工编辑的配置文件
              "version": 2,
              "selection": { "maxIps": 0, "pingThreads": "16", },
              "http": { "probeUrl": "ftp://example.com" },
              "dns": {
                "cloudflare": {
                  "apiToken": "token",
                  "domains": [
                    { "name": "Bad Domain", "rank": 1 },
                    { "name": "ok.example.com", "rank": 99 },
                    { "name": "OK.example.com.", "rank": 2 },
                    { "name": "top2.example.com", "rank": 2 }
                  ]
                }
              }
            }
            """);

        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);

        var settings = SettingsManager.Current;
        Assert.Equal(400, settings.Selection.MaxIps);
        Assert.Equal(16, settings.Selection.PingThreads);
        Assert.Equal("https://www.visa.cn/", settings.Http.ProbeUrl);
        Assert.Equal("admin", settings.Web.Username);
        Assert.Equal(new[] { ("ok.example.com", (int?)null), ("top2.example.com", 2) },
            settings.Dns.Cloudflare.Domains.Select(domain => (domain.Name, domain.Rank)));
        // 读取时不会重写用户的文件
        Assert.Contains("手工编辑", File.ReadAllText(SettingsFile));
    }

    [Fact]
    public void InvalidJsonIsBackedUpAndReplaced()
    {
        File.WriteAllText(SettingsFile, "{ not json");

        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false,
            new Dictionary<string, string> { ["RUN_MINUTES"] = "5" }.GetValueOrDefault);

        Assert.Equal("{ not json", File.ReadAllText(SettingsFile + ".invalid"));
        Assert.Equal(5, SettingsManager.Current.Schedule.RunMinutes);
        Assert.Contains("\"version\"", File.ReadAllText(SettingsFile));
    }

    [Fact]
    public void OnlyRankedDomainChangesTriggerReselection()
    {
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);

        var added = Update(domains: new[] { Domain("Cloudflare", "a.example.com", null) });
        Assert.True(added.Ok);
        Assert.False(added.DnsChanged);
        Assert.Equal("a.example.com", Assert.Single(SettingsManager.Current.Dns.Cloudflare.Domains).Name);
        Assert.Empty(SettingsManager.GetDnsTargets());

        var ranked = Update(domains: new[] { Domain("Cloudflare", "a.example.com", 5) });
        Assert.True(ranked.DnsChanged);
        Assert.Equal(new DnsTarget("Cloudflare", "a.example.com", 5), Assert.Single(SettingsManager.GetDnsTargets()));

        Assert.True(Update(new() { ["dns.cloudflare.apiToken"] = "token" }).DnsChanged);
        // 没有已排名域名的服务商，凭证变化不影响当前的DNS更新
        Assert.False(Update(new() { ["dns.tencentCloud.secretId"] = "id" }).DnsChanged);
        Assert.False(Update(new() { ["selection.maxIps"] = "100" }).DnsChanged);

        var unchanged = Update(domains: new[] { Domain("Cloudflare", "A.EXAMPLE.COM", 5) });
        Assert.Equal("设置没有变化", unchanged.Message);

        var saved = JsonDocument.Parse(File.ReadAllText(SettingsFile)).RootElement;
        var domain = saved.GetProperty("dns").GetProperty("cloudflare").GetProperty("domains")[0];
        Assert.Equal("a.example.com", domain.GetProperty("name").GetString());
        Assert.Equal(5, domain.GetProperty("rank").GetInt32());
    }

    [Theory]
    [InlineData("Cloudflare", "a.example.com", 0)]
    [InlineData("Cloudflare", "a.example.com", SettingDefinitions.MaxRank + 1)]
    [InlineData("Cloudflare", "not a domain", 1)]
    [InlineData("UnknownCloud", "a.example.com", 1)]
    public void InvalidDomainsAreRejectedWithoutSaving(string provider, string name, int rank)
    {
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);
        var before = File.ReadAllText(SettingsFile);

        var response = Update(new() { ["selection.maxIps"] = "100" }, new[] { Domain(provider, name, rank) });

        Assert.False(response.Ok);
        Assert.Contains("domains", response.Errors.Keys);
        Assert.Equal(400, SettingsManager.Current.Selection.MaxIps);
        Assert.Equal(before, File.ReadAllText(SettingsFile));
    }

    [Fact]
    public void DuplicateDomainsInSameProviderAreRejected()
    {
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);

        var response = Update(domains: new[] { Domain("Cloudflare", "a.example.com", 1), Domain("Cloudflare", "A.example.com", 2) });
        Assert.False(response.Ok);

        // 不同服务商可以各自维护同名域名
        Assert.True(Update(domains: new[] { Domain("Cloudflare", "a.example.com", 1), Domain("TencentCloud", "a.example.com", 2) }).Ok);
    }

    [Fact]
    public void CandidateCountsAreSavedAndValidatedTogether()
    {
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);
        Assert.Equal(10, AppConfig.HttpCandidateCount);
        Assert.Equal(3, AppConfig.CachedCandidateCount);

        Assert.True(Update(new() { ["selection.httpCandidateCount"] = "6", ["selection.cachedCandidateCount"] = "0" }).Ok);
        Assert.Equal(6, AppConfig.HttpCandidateCount);
        Assert.Equal(0, AppConfig.CachedCandidateCount);

        // 子网缓存名额不能超过候选总数
        var cachedTooLarge = Update(new() { ["selection.cachedCandidateCount"] = "7" });
        Assert.False(cachedTooLarge.Ok);
        Assert.Contains("selection.cachedCandidateCount", cachedTooLarge.Errors.Keys);
        var candidateTooSmall = Update(new() { ["selection.httpCandidateCount"] = "2", ["selection.cachedCandidateCount"] = "0" });
        Assert.True(candidateTooSmall.Ok);
        var shrinkBelowCache = Update(new() { ["selection.cachedCandidateCount"] = "2" });
        Assert.True(shrinkBelowCache.Ok);
        var shrinkCandidates = Update(new() { ["selection.httpCandidateCount"] = "1" });
        Assert.False(shrinkCandidates.Ok);
        Assert.Contains("selection.httpCandidateCount", shrinkCandidates.Errors.Keys);
    }

    [Fact]
    public void RanksCannotExceedCandidateCount()
    {
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);
        Assert.True(Update(new() { ["selection.httpCandidateCount"] = "4", ["selection.cachedCandidateCount"] = "1" }).Ok);

        // 改排名时错误挂在域名上
        var rankTooHigh = Update(domains: new[] { Domain("Cloudflare", "a.example.com", 5) });
        Assert.False(rankTooHigh.Ok);
        Assert.Contains("Top5", rankTooHigh.Errors["domains"]);

        Assert.True(Update(domains: new[] { Domain("Cloudflare", "a.example.com", 4) }).Ok);

        // 调小候选数时错误挂在该设置项上
        var candidatesTooFew = Update(new() { ["selection.httpCandidateCount"] = "3" });
        Assert.False(candidatesTooFew.Ok);
        Assert.Contains("Top4", candidatesTooFew.Errors["selection.httpCandidateCount"]);
        Assert.Equal(4, SettingsManager.Current.Selection.HttpCandidateCount);

        // 同时调大候选数和名次可以一起保存
        Assert.True(Update(new() { ["selection.httpCandidateCount"] = "8" }, new[] { Domain("Cloudflare", "a.example.com", 8) }).Ok);
    }

    [Fact]
    public void InconsistentCandidateCountsInFileAreClamped()
    {
        File.WriteAllText(SettingsFile, """{ "version": 2, "selection": { "httpCandidateCount": 4, "cachedCandidateCount": 9 } }""");

        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);

        Assert.Equal(4, SettingsManager.Current.Selection.HttpCandidateCount);
        Assert.Equal(4, SettingsManager.Current.Selection.CachedCandidateCount);
    }

    [Fact]
    public void IpListIsFoundRegardlessOfWorkingDirectory()
    {
        // 测试的工作目录是一个空的临时目录，旧版本在这里读取 ip.txt 会直接抛出异常
        Assert.False(File.Exists(AppPaths.IpListFileName));
        Assert.Equal(AppPaths.BundledFile(AppPaths.IpListFileName), AppPaths.IpListFile);
        Assert.NotEmpty(new IPProcessor().LoadIPRanges());

        // 数据目录中的副本（更新下载或自定义的列表）优先
        File.WriteAllText(AppPaths.IpListFileName, "198.51.100.0/24\n");
        Assert.Equal(AppPaths.IpListFileName, AppPaths.IpListFile);
        Assert.All(new IPProcessor().LoadIPRanges(), ip => Assert.StartsWith("198.51.100.", ip.ToString()));
    }

    [Fact]
    public void MissingIpListYieldsNoIpsInsteadOfCrashing()
    {
        Assert.Empty(new IPProcessor { IPFile = "missing-ip.txt" }.LoadIPRanges());
    }

    [Fact]
    public void DnsSetupRequiresRankedDomainsAndCredentials()
    {
        var settings = new AppSettings();
        Assert.False(DnsSetup.TryCreate(settings, out _, out var error));
        Assert.Contains("尚未添加域名", error);

        settings.Dns.Cloudflare.Domains.Add(new DomainEntry { Name = "a.example.com" });
        settings.Dns.TencentCloud.Domains.Add(new DomainEntry { Name = "b.example.cn" });
        Assert.False(DnsSetup.TryCreate(settings, out _, out error));
        Assert.Contains("还没有为任何域名设置更新排名", error);

        settings.Dns.Cloudflare.Domains[0].Rank = 2;
        Assert.False(DnsSetup.TryCreate(settings, out _, out error));
        Assert.Contains("API Token", error);

        // 未排名域名所属的服务商不需要凭证
        settings.Dns.Cloudflare.ApiToken = "token";
        Assert.True(DnsSetup.TryCreate(settings, out var setup, out _));
        Assert.Equal("Cloudflare", Assert.Single(setup.Providers).ProviderName);
        Assert.Equal(new DnsTarget("Cloudflare", "a.example.com", 2), Assert.Single(setup.Targets));
    }

    [Fact]
    public void TargetsAreOrderedByRankThenProvider()
    {
        var settings = new AppSettings();
        settings.Dns.AlibabaCloud.Domains.Add(new DomainEntry { Name = "ali.example.com", Rank = 1 });
        settings.Dns.Cloudflare.Domains.Add(new DomainEntry { Name = "cf-top3.example.com", Rank = 3 });
        settings.Dns.Cloudflare.Domains.Add(new DomainEntry { Name = "cf-top1.example.com", Rank = 1 });
        settings.Dns.Cloudflare.Domains.Add(new DomainEntry { Name = "cf-unranked.example.com" });

        Assert.Equal(new[]
        {
            new DnsTarget("Cloudflare", "cf-top1.example.com", 1),
            new DnsTarget("AlibabaCloud", "ali.example.com", 1),
            new DnsTarget("Cloudflare", "cf-top3.example.com", 3)
        }, DnsProviders.GetTargets(settings));
    }

    [Fact]
    public void SecretsAreNotReturnedBySettingsApi()
    {
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false,
            new Dictionary<string, string> { ["CLOUDFLARE_KEY"] = "super-secret-token", ["WEB_PASSWORD"] = "hunter2" }.GetValueOrDefault);

        var json = JsonSerializer.Serialize(SettingsManager.GetSettings(), SettingsJsonContext.Default.SettingsResponse);
        Assert.DoesNotContain("super-secret-token", json);
        Assert.DoesNotContain("hunter2", json);
        Assert.Contains("supe***", json);
    }

    [Fact]
    public void RevalidationDefaultsAndApiMetadataAreExposed()
    {
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);

        Assert.Equal(0, AppConfig.RevalidationMaxDelayMs);
        Assert.Equal(2d, AppConfig.RevalidationDelayMultiplier);
        Assert.Equal(300, AppConfig.RevalidationMinDelayThresholdMs);
        Assert.Equal(3, AppConfig.RevalidationProbeCount);
        Assert.Equal(5, AppConfig.RevalidationProbeMinIntervalSec);
        Assert.Equal(8, AppConfig.RevalidationProbeMaxIntervalSec);
        Assert.Equal(30, AppConfig.RevalidationIpMinIntervalSec);
        Assert.Equal(45, AppConfig.RevalidationIpMaxIntervalSec);

        var response = SettingsManager.GetSettings();
        var group = Assert.Single(response.Groups, item => item.Id == SettingDefinitions.GroupRevalidation);
        Assert.Equal("复检参数", group.Name);
        Assert.Equal(8, group.Items.Count);
        var multiplier = Assert.Single(group.Items, item => item.Key == "revalidation.delayMultiplier");
        Assert.Equal("number", multiplier.Type);
        Assert.Equal("2", multiplier.DefaultValue);
        Assert.Equal(0d, multiplier.Min);
        Assert.Equal(20d, multiplier.Max);
        var maxDelay = Assert.Single(group.Items, item => item.Key == "revalidation.maxDelayMs");
        Assert.Equal("integer", maxDelay.Type);
        Assert.Equal("0", maxDelay.DefaultValue);
    }

    [Fact]
    public void RevalidationSettingsAreSavedAndValidated()
    {
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);

        var updated = Update(new()
        {
            ["revalidation.maxDelayMs"] = "500",
            ["revalidation.delayMultiplier"] = "1.5",
            ["revalidation.minDelayThresholdMs"] = "200",
            ["revalidation.probeCount"] = "5",
            ["revalidation.probeMinIntervalSec"] = "2",
            ["revalidation.probeMaxIntervalSec"] = "4",
            ["revalidation.ipMinIntervalSec"] = "10",
            ["revalidation.ipMaxIntervalSec"] = "20"
        });
        Assert.True(updated.Ok);
        Assert.Equal(500, AppConfig.RevalidationMaxDelayMs);
        Assert.Equal(1.5d, AppConfig.RevalidationDelayMultiplier);
        Assert.Equal(200, AppConfig.RevalidationMinDelayThresholdMs);
        Assert.Equal(5, AppConfig.RevalidationProbeCount);
        Assert.Equal(2, AppConfig.RevalidationProbeMinIntervalSec);
        Assert.Equal(4, AppConfig.RevalidationProbeMaxIntervalSec);
        Assert.Equal(10, AppConfig.RevalidationIpMinIntervalSec);
        Assert.Equal(20, AppConfig.RevalidationIpMaxIntervalSec);

        // 倍率 0 表示关闭动态阈值
        Assert.True(Update(new() { ["revalidation.delayMultiplier"] = "0" }).Ok);
        Assert.Equal(0d, AppConfig.RevalidationDelayMultiplier);

        foreach (var invalidMultiplier in new[] { "0.5", "-1", "21", "abc", "NaN", "1e2" })
        {
            var invalid = Update(new() { ["revalidation.delayMultiplier"] = invalidMultiplier });
            Assert.False(invalid.Ok);
            Assert.Contains("revalidation.delayMultiplier", invalid.Errors.Keys);
        }

        // 最小间隔不能大于最大间隔，且错误挂在本次修改的字段上
        var badProbeMin = Update(new() { ["revalidation.probeMinIntervalSec"] = "6" });
        Assert.False(badProbeMin.Ok);
        Assert.Contains("revalidation.probeMinIntervalSec", badProbeMin.Errors.Keys);

        var badProbeMax = Update(new() { ["revalidation.probeMaxIntervalSec"] = "1" });
        Assert.False(badProbeMax.Ok);
        Assert.Contains("revalidation.probeMaxIntervalSec", badProbeMax.Errors.Keys);

        var badIpMin = Update(new() { ["revalidation.ipMinIntervalSec"] = "25" });
        Assert.False(badIpMin.Ok);
        Assert.Contains("revalidation.ipMinIntervalSec", badIpMin.Errors.Keys);

        var badIpMax = Update(new() { ["revalidation.ipMaxIntervalSec"] = "5" });
        Assert.False(badIpMax.Ok);
        Assert.Contains("revalidation.ipMaxIntervalSec", badIpMax.Errors.Keys);
    }

    [Fact]
    public void InconsistentRevalidationSettingsInFileAreSanitized()
    {
        File.WriteAllText(SettingsFile, """
            {
              "version": 2,
              "revalidation": {
                "maxDelayMs": -1,
                "delayMultiplier": 0.5,
                "probeMinIntervalSec": 12,
                "probeMaxIntervalSec": 6,
                "ipMinIntervalSec": 50,
                "ipMaxIntervalSec": 20
              }
            }
            """);

        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);

        var revalidation = SettingsManager.Current.Revalidation;
        Assert.Equal(0, revalidation.MaxDelayMs);
        Assert.Equal(2d, revalidation.DelayMultiplier);
        Assert.Equal(12, revalidation.ProbeMinIntervalSec);
        Assert.Equal(12, revalidation.ProbeMaxIntervalSec);
        Assert.Equal(50, revalidation.IpMinIntervalSec);
        Assert.Equal(50, revalidation.IpMaxIntervalSec);
    }

    [Fact]
    public void SelectionHttpAndScheduleNumericSettingsHaveDefaultsAndPersist()
    {
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);

        Assert.Equal(10, AppConfig.MaxCachedSubnets);
        Assert.Equal(2, AppConfig.SubnetProbePingCount);
        Assert.Equal(3, AppConfig.SubnetEvictThreshold);
        Assert.Equal(10, AppConfig.SubnetMaxIdleRuns);
        Assert.Equal(1000, AppConfig.PingTimeoutMs);
        Assert.Equal(443, AppConfig.TcpPingPort);
        Assert.Equal(4, AppConfig.FirstRoundPingCount);
        Assert.Equal(0, AppConfig.FirstRoundMaxPacketLoss);
        Assert.Equal(25, AppConfig.SecondRoundCandidatePercent);
        Assert.Equal(5, AppConfig.SecondRoundPingCount);
        Assert.Equal(0, AppConfig.SecondRoundMaxPacketLoss);
        Assert.Equal(3, AppConfig.HttpProbeCount);
        Assert.Equal(2, AppConfig.HttpMinSuccessCount);
        Assert.Equal(5, AppConfig.HttpProbeMinIntervalSec);
        Assert.Equal(8, AppConfig.HttpProbeMaxIntervalSec);
        Assert.Equal(30, AppConfig.HttpCandidateMinIntervalSec);
        Assert.Equal(45, AppConfig.HttpCandidateMaxIntervalSec);
        Assert.Equal(300, AppConfig.HttpBackoffPauseSec);
        Assert.Equal(4, AppConfig.HttpSpeedTestMaxMb);
        Assert.Equal(5, AppConfig.SupplementalHttpCheckIntervalMinutes);
        Assert.Equal(3, AppConfig.SupplementalHttpCheckCount);

        var updated = Update(new()
        {
            ["selection.httpCandidateCount"] = "20",
            ["selection.maxCachedSubnets"] = "25",
            ["selection.cachedCandidateCount"] = "12",
            ["selection.subnetProbePingCount"] = "4",
            ["selection.subnetEvictThreshold"] = "5",
            ["selection.subnetMaxIdleRuns"] = "15",
            ["selection.pingTimeoutMs"] = "2000",
            ["selection.tcpPingPort"] = "8443",
            ["selection.firstRoundPingCount"] = "6",
            ["selection.firstRoundMaxPacketLoss"] = "1",
            ["selection.secondRoundCandidatePercent"] = "40",
            ["selection.secondRoundPingCount"] = "8",
            ["selection.secondRoundMaxPacketLoss"] = "2",
            ["http.probeCount"] = "5",
            ["http.minSuccessCount"] = "4",
            ["http.probeMinIntervalSec"] = "2",
            ["http.probeMaxIntervalSec"] = "4",
            ["http.candidateMinIntervalSec"] = "10",
            ["http.candidateMaxIntervalSec"] = "15",
            ["http.backoffPauseSec"] = "0",
            ["http.speedTestMaxMb"] = "8",
            ["schedule.supplementalHttpCheckIntervalMinutes"] = "10",
            ["schedule.supplementalHttpCheckCount"] = "4"
        });
        Assert.True(updated.Ok);
        Assert.Equal(25, AppConfig.MaxCachedSubnets);
        Assert.Equal(12, AppConfig.CachedCandidateCount);
        Assert.Equal(4, AppConfig.SubnetProbePingCount);
        Assert.Equal(5, AppConfig.SubnetEvictThreshold);
        Assert.Equal(15, AppConfig.SubnetMaxIdleRuns);
        Assert.Equal(2000, AppConfig.PingTimeoutMs);
        Assert.Equal(8443, AppConfig.TcpPingPort);
        Assert.Equal(6, AppConfig.FirstRoundPingCount);
        Assert.Equal(1, AppConfig.FirstRoundMaxPacketLoss);
        Assert.Equal(40, AppConfig.SecondRoundCandidatePercent);
        Assert.Equal(8, AppConfig.SecondRoundPingCount);
        Assert.Equal(2, AppConfig.SecondRoundMaxPacketLoss);
        Assert.Equal(5, AppConfig.HttpProbeCount);
        Assert.Equal(4, AppConfig.HttpMinSuccessCount);
        Assert.Equal(2, AppConfig.HttpProbeMinIntervalSec);
        Assert.Equal(4, AppConfig.HttpProbeMaxIntervalSec);
        Assert.Equal(10, AppConfig.HttpCandidateMinIntervalSec);
        Assert.Equal(15, AppConfig.HttpCandidateMaxIntervalSec);
        Assert.Equal(0, AppConfig.HttpBackoffPauseSec);
        Assert.Equal(8, AppConfig.HttpSpeedTestMaxMb);
        Assert.Equal(10, AppConfig.SupplementalHttpCheckIntervalMinutes);
        Assert.Equal(4, AppConfig.SupplementalHttpCheckCount);
    }

    [Fact]
    public void SelectionAndHttpCrossFieldConstraintsAreValidated()
    {
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);

        // 子网缓存 IP 数不能大于子网缓存上限
        var shrinkSubnets = Update(new() { ["selection.maxCachedSubnets"] = "2" });
        Assert.False(shrinkSubnets.Ok);
        Assert.Contains("selection.maxCachedSubnets", shrinkSubnets.Errors.Keys);

        Assert.True(Update(new() { ["selection.httpCandidateCount"] = "15" }).Ok);
        var tooManyCached = Update(new() { ["selection.cachedCandidateCount"] = "11" });
        Assert.False(tooManyCached.Ok);
        Assert.Contains("selection.cachedCandidateCount", tooManyCached.Errors.Keys);

        // 允许最大丢包须小于 Ping 次数
        var badFirstLoss = Update(new() { ["selection.firstRoundMaxPacketLoss"] = "4" });
        Assert.False(badFirstLoss.Ok);
        Assert.Contains("selection.firstRoundMaxPacketLoss", badFirstLoss.Errors.Keys);

        var badSecondLoss = Update(new() { ["selection.secondRoundMaxPacketLoss"] = "5" });
        Assert.False(badSecondLoss.Ok);
        Assert.Contains("selection.secondRoundMaxPacketLoss", badSecondLoss.Errors.Keys);

        // HTTP 最少成功次数不能大于检测次数
        var badMinSuccess = Update(new() { ["http.minSuccessCount"] = "4" });
        Assert.False(badMinSuccess.Ok);
        Assert.Contains("http.minSuccessCount", badMinSuccess.Errors.Keys);

        var shrinkProbeCount = Update(new() { ["http.probeCount"] = "1" });
        Assert.False(shrinkProbeCount.Ok);
        Assert.Contains("http.probeCount", shrinkProbeCount.Errors.Keys);

        // HTTP 最小间隔不能大于最大间隔
        var badProbeMin = Update(new() { ["http.probeMinIntervalSec"] = "10" });
        Assert.False(badProbeMin.Ok);
        Assert.Contains("http.probeMinIntervalSec", badProbeMin.Errors.Keys);

        var badCandidateMax = Update(new() { ["http.candidateMaxIntervalSec"] = "10" });
        Assert.False(badCandidateMax.Ok);
        Assert.Contains("http.candidateMaxIntervalSec", badCandidateMax.Errors.Keys);
    }

    [Fact]
    public void InconsistentSelectionAndHttpSettingsInFileAreSanitized()
    {
        File.WriteAllText(SettingsFile, """
            {
              "version": 2,
              "selection": {
                "httpCandidateCount": 10,
                "maxCachedSubnets": 2,
                "cachedCandidateCount": 5,
                "firstRoundPingCount": 3,
                "firstRoundMaxPacketLoss": 3,
                "secondRoundPingCount": 2,
                "secondRoundMaxPacketLoss": 5
              },
              "http": {
                "probeCount": 2,
                "minSuccessCount": 4,
                "probeMinIntervalSec": 10,
                "probeMaxIntervalSec": 4,
                "candidateMinIntervalSec": 60,
                "candidateMaxIntervalSec": 20
              }
            }
            """);

        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);

        var selection = SettingsManager.Current.Selection;
        Assert.Equal(2, selection.CachedCandidateCount);
        Assert.Equal(2, selection.FirstRoundMaxPacketLoss);
        Assert.Equal(1, selection.SecondRoundMaxPacketLoss);

        var http = SettingsManager.Current.Http;
        Assert.Equal(2, http.MinSuccessCount);
        Assert.Equal(10, http.ProbeMaxIntervalSec);
        Assert.Equal(60, http.CandidateMaxIntervalSec);
    }

    private static SettingsUpdateResponse Update(Dictionary<string, string?>? values = null, DomainItem[]? domains = null) =>
        SettingsManager.Update(new SettingsUpdateRequest { Values = values ?? new(), Domains = domains?.ToList() });

    private static DomainItem Domain(string provider, string name, int? rank) => new() { Provider = provider, Name = name, Rank = rank };

    public void Dispose()
    {
        // 恢复默认设置，避免影响其他测试
        File.Delete(SettingsFile);
        SettingsManager.Initialize(Array.Empty<string>(), isDocker: false, _ => null);
        Directory.SetCurrentDirectory(_originalDirectory);
        Directory.Delete(_testDirectory, recursive: true);
    }
}
