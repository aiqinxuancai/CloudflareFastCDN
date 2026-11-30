using System.Net;
using CloudflareFastCDN.Utils;
using Xunit;

namespace CloudflareFastCDN.Tests;

public sealed class SubnetCacheTests : IDisposable
{
    private readonly string _testDirectory = Path.Combine(Path.GetTempPath(), $"CloudflareFastCDN.SubnetTests-{Guid.NewGuid():N}");
    private readonly string _ipFile;
    private readonly string _cacheFile;

    public SubnetCacheTests()
    {
        Directory.CreateDirectory(_testDirectory);
        _ipFile = Path.Combine(_testDirectory, "ip.txt");
        _cacheFile = Path.Combine(_testDirectory, "subnet_cache.json");
        File.WriteAllLines(_ipFile, new[] { "104.16.0.0/13", "172.64.0.0/13", "198.41.128.0/25" });
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    private SubnetCache CreateCache()
    {
        var cache = new SubnetCache(_ipFile, _cacheFile);
        cache.Load();
        return cache;
    }

    [Theory]
    [InlineData("104.16.1.0/24", "104.16.1.0/24")]
    [InlineData("104.16.1.77", "104.16.1.0/24")]
    [InlineData(" 104.16.1.77 / 24 ", "104.16.1.0/24")]
    public void NormalizesIpOrSubnetTo24(string input, string expected)
    {
        Assert.True(SubnetCache.TryNormalizeSubnet24(input, out var subnet, out _));
        Assert.Equal(expected, subnet);
    }

    [Theory]
    [InlineData("")]
    [InlineData("104.16.0.0/16")]
    [InlineData("104.16.1.0/32")]
    [InlineData("104.16.1")]
    [InlineData("256.1.1.1")]
    [InlineData("::1")]
    [InlineData("0x68.16.1.1")]
    [InlineData("cdn.example.com")]
    public void RejectsInvalidSubnets(string input)
    {
        Assert.False(SubnetCache.TryNormalizeSubnet24(input, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void ManualSubnetMustBeCoveredByIpListWithFull24()
    {
        var cache = CreateCache();

        Assert.False(cache.AddManual("8.8.8.0/24").Ok);
        Assert.False(cache.AddManual("198.41.128.0/24").Ok); // ip.txt only covers a /25
        Assert.True(cache.AddManual("104.17.3.9").Ok);
        Assert.Equal("104.17.3.0/24", Assert.Single(cache.Snapshot()).Subnet);
    }

    [Fact]
    public void ManualSubnetsComeFirstAndPersist()
    {
        var cache = CreateCache();
        cache.AddOrUpdate("104.16.1.0/24", 80);
        cache.AddOrUpdate("104.16.2.0/24", 60);
        var versionBefore = cache.Version;

        Assert.True(cache.AddManual("172.64.5.0/24").Ok);
        Assert.False(cache.AddManual("172.64.5.200").Ok); // duplicate after normalization
        Assert.True(cache.Version > versionBefore);

        var reloaded = CreateCache().Snapshot();
        Assert.Equal(new[] { "172.64.5.0/24", "104.16.2.0/24", "104.16.1.0/24" }, reloaded.Select(item => item.Subnet));
        Assert.True(reloaded[0].Manual);
        Assert.Equal(0, reloaded[0].DelayMs);
        Assert.NotNull(reloaded[0].AddedAt);
        Assert.False(reloaded[1].Manual);

        var sampled = cache.RandomSampleIPs(1);
        Assert.Equal("172.64.5.0/24", Assert.Single(sampled).Subnet);
    }

    [Fact]
    public void ManualSubnetKeepsPriorityAfterMeasurement()
    {
        var cache = CreateCache();
        cache.AddOrUpdate("104.16.1.0/24", 50);
        cache.AddManual("104.16.9.0/24");

        cache.AddOrUpdate("104.16.9.0/24", 120);

        var snapshot = cache.Snapshot();
        Assert.Equal("104.16.9.0/24", snapshot[0].Subnet);
        Assert.Equal(120, snapshot[0].DelayMs);
        Assert.True(snapshot[0].Manual);
    }

    [Fact]
    public void AddingManualSubnetToFullCacheEvictsSlowestAutomaticSubnet()
    {
        var cache = CreateCache();
        for (var i = 0; i < SubnetCache.MaxSubnets; i++)
        {
            cache.AddOrUpdate($"104.16.{i}.0/24", 10 + i);
        }

        var result = cache.AddManual("104.20.1.0/24");

        Assert.True(result.Ok);
        Assert.Contains("104.16.9.0/24", result.Message);
        var snapshot = cache.Snapshot();
        Assert.Equal(SubnetCache.MaxSubnets, snapshot.Count);
        Assert.Equal("104.20.1.0/24", snapshot[0].Subnet);
        Assert.DoesNotContain(snapshot, item => item.Subnet == "104.16.9.0/24");
    }

    [Fact]
    public void ManualSubnetsAreNeverPushedOutByAutomaticOnes()
    {
        var cache = CreateCache();
        for (var i = 0; i < SubnetCache.MaxSubnets; i++)
        {
            Assert.True(cache.AddManual($"104.16.{i}.0/24").Ok);
        }

        Assert.False(cache.AddManual("104.20.1.0/24").Ok);

        cache.AddOrUpdate("104.20.2.0/24", 1);
        var snapshot = cache.Snapshot();
        Assert.Equal(SubnetCache.MaxSubnets, snapshot.Count);
        Assert.All(snapshot, item => Assert.True(item.Manual));
    }

    [Fact]
    public void RemoveDeletesAnySubnetAndPersists()
    {
        var cache = CreateCache();
        cache.AddOrUpdate("104.16.1.0/24", 80);
        cache.AddManual("104.16.2.0/24");

        Assert.True(cache.Remove("104.16.1.0/24").Ok);
        Assert.True(cache.Remove("104.16.2.5").Ok);
        Assert.False(cache.Remove("104.16.3.0/24").Ok);

        Assert.Empty(CreateCache().Snapshot());
    }

    [Fact]
    public void TcpPingOutcomesIgnoreSubnetsRemovedDuringTheRun()
    {
        var cache = CreateCache();
        cache.AddOrUpdate("104.16.1.0/24", 80);
        cache.AddOrUpdate("104.16.2.0/24", 90);
        var sampled = cache.RandomSampleIPs(2);

        cache.Remove("104.16.1.0/24");
        var evicted = cache.RecordTcpPingOutcomes(sampled, Array.Empty<IPAddress>(), evictThreshold: 1);

        Assert.True(evicted);
        Assert.Empty(cache.Snapshot());
    }

    [Fact]
    public void LoadsLegacyCacheFile()
    {
        File.WriteAllText(_cacheFile, """
            [
              { "Subnet": "104.16.2.0/24", "DelayMs": 90.5, "ConsecutiveFailures": 1 },
              { "Subnet": "104.16.1.0/24", "DelayMs": 70.25, "ConsecutiveFailures": 0 }
            ]
            """);

        var snapshot = CreateCache().Snapshot();

        Assert.Equal(new[] { "104.16.1.0/24", "104.16.2.0/24" }, snapshot.Select(item => item.Subnet));
        Assert.Equal(1, snapshot[1].ConsecutiveFailures);
        Assert.All(snapshot, item =>
        {
            Assert.False(item.Manual);
            Assert.Null(item.AddedAt);
        });
    }

    [Fact]
    public void CustomMaxSubnetsLimitTrimsAutomaticAndPreservesManual()
    {
        var cache = new SubnetCache(_ipFile, _cacheFile, maxSubnets: 3);
        cache.Load();
        Assert.True(cache.AddManual("172.64.1.0/24").Ok);
        cache.AddOrUpdate("104.16.1.0/24", 40);
        cache.AddOrUpdate("104.16.2.0/24", 50);
        cache.AddOrUpdate("104.16.3.0/24", 30);

        var snapshot = cache.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.Equal(new[] { "172.64.1.0/24", "104.16.3.0/24", "104.16.1.0/24" }, snapshot.Select(item => item.Subnet));
    }

    [Fact]
    public void HttpOutcomesRefreshDegradedDelayAndEvictFailingSubnets()
    {
        var cache = CreateCache();
        cache.AddOrUpdate("104.16.1.0/24", 50);
        cache.AddOrUpdate("104.16.2.0/24", 100);
        cache.AddOrUpdate("104.16.3.0/24", 80);

        // 原先 50ms 的子网实际劣化为 260ms 时应立即刷新延迟并排到后面
        Assert.True(cache.RecordHttpOutcomes(new[]
        {
            ("104.16.1.0/24", true, 260d),
            ("104.16.3.0/24", false, 0d)
        }, evictThreshold: 2));

        var afterFirst = cache.Snapshot();
        Assert.Equal(new[] { "104.16.3.0/24", "104.16.2.0/24", "104.16.1.0/24" }, afterFirst.Select(item => item.Subnet));
        Assert.Equal(260d, afterFirst.Single(item => item.Subnet == "104.16.1.0/24").DelayMs);
        Assert.Equal(1, afterFirst.Single(item => item.Subnet == "104.16.3.0/24").ConsecutiveFailures);
        Assert.NotNull(afterFirst.Single(item => item.Subnet == "104.16.1.0/24").LastVerifiedAt);

        // 同一子网在同一轮有通过和失败时，以通过为准；连续失败达到阈值时移除
        Assert.True(cache.RecordHttpOutcomes(new[]
        {
            ("104.16.1.0/24", false, 0d),
            ("104.16.1.0/24", true, 140d),
            ("104.16.3.0/24", false, 0d)
        }, evictThreshold: 2));

        var afterSecond = cache.Snapshot();
        Assert.DoesNotContain(afterSecond, item => item.Subnet == "104.16.3.0/24");
        Assert.Equal(140d, afterSecond.Single(item => item.Subnet == "104.16.1.0/24").DelayMs);
        Assert.Equal(0, afterSecond.Single(item => item.Subnet == "104.16.1.0/24").ConsecutiveFailures);
    }

    [Fact]
    public void RotationSamplingExploresStalestStandbySubnets()
    {
        var cache = CreateCache();
        for (int i = 1; i <= 5; i++)
        {
            cache.AddOrUpdate($"104.16.{i}.0/24", 50 + i * 10);
        }

        // 清空 LastVerifiedAt 模拟旧版/未验证候补子网，验证轮转抽样会依次覆盖 #3 -> #4 -> #5
        File.WriteAllText(_cacheFile, """
            [
              { "Subnet": "104.16.1.0/24", "DelayMs": 60, "ConsecutiveFailures": 0 },
              { "Subnet": "104.16.2.0/24", "DelayMs": 70, "ConsecutiveFailures": 0 },
              { "Subnet": "104.16.3.0/24", "DelayMs": 80, "ConsecutiveFailures": 0 },
              { "Subnet": "104.16.4.0/24", "DelayMs": 90, "ConsecutiveFailures": 0 },
              { "Subnet": "104.16.5.0/24", "DelayMs": 100, "ConsecutiveFailures": 0 }
            ]
            """);
        cache.Load();

        var round1 = cache.GetNextSampleModes(3);
        Assert.Equal("primary", round1["104.16.1.0/24"]);
        Assert.Equal("primary", round1["104.16.2.0/24"]);
        Assert.Equal("rotation", round1["104.16.3.0/24"]);
        cache.RecordHttpOutcomes(new[] { ("104.16.1.0/24", true, 60d), ("104.16.2.0/24", true, 70d), ("104.16.3.0/24", true, 80d) });

        var round2 = cache.GetNextSampleModes(3);
        Assert.Equal("rotation", round2["104.16.4.0/24"]);
        cache.RecordHttpOutcomes(new[] { ("104.16.4.0/24", true, 90d) });

        var round3 = cache.GetNextSampleModes(3);
        Assert.Equal("rotation", round3["104.16.5.0/24"]);
    }

    [Fact]
    public void IdleAutomaticSubnetsAreEvictedAndReplacedBeforeFreshTop1()
    {
        var cache = new SubnetCache(_ipFile, _cacheFile, maxSubnets: 3);
        cache.Load();
        Assert.True(cache.AddManual("172.64.1.0/24").Ok);
        cache.AddOrUpdate("104.16.1.0/24", 60);
        cache.AddOrUpdate("104.16.2.0/24", 70);

        // 连续 2 轮未选中 104.16.1.0/24，仅选中 104.16.2.0/24
        cache.RecordSelectionRound(new[] { "104.16.2.0/24" }, maxIdleRuns: 3);
        cache.RecordSelectionRound(new[] { "104.16.2.0/24" }, maxIdleRuns: 3);

        // 缓存已满时新增延迟稍高（150ms）但本轮刚选中的新 Top1：应淘汰长期未选中的 104.16.1.0/24，保留新 Top1
        cache.AddOrUpdate("104.16.9.0/24", 150);
        var snapshot = cache.Snapshot();
        Assert.Contains(snapshot, item => item.Subnet == "172.64.1.0/24");
        Assert.Contains(snapshot, item => item.Subnet == "104.16.2.0/24");
        Assert.Contains(snapshot, item => item.Subnet == "104.16.9.0/24");
        Assert.DoesNotContain(snapshot, item => item.Subnet == "104.16.1.0/24");

        // 再经历 3 轮均未选中缓存中的任何自动子网，自动子网达到 maxIdleRuns 后全部淘汰，手动子网不受影响
        cache.RecordSelectionRound(Array.Empty<string>(), maxIdleRuns: 3);
        cache.RecordSelectionRound(Array.Empty<string>(), maxIdleRuns: 3);
        cache.RecordSelectionRound(Array.Empty<string>(), maxIdleRuns: 3);
        var remaining = cache.Snapshot();
        Assert.Equal("172.64.1.0/24", Assert.Single(remaining).Subnet);
    }

    [Fact]
    public void RevalidationOutcomeDemotesDegradedSubnetAndEvictsOnRepeatedFailures()
    {
        var cache = CreateCache();
        cache.AddOrUpdate("104.16.1.0/24", 60);
        cache.AddOrUpdate("104.16.2.0/24", 120);

        // 未在缓存中的子网不会被复检加入缓存
        Assert.False(cache.RecordRevalidationOutcome(IPAddress.Parse("104.16.9.5"), passed: true, delayMs: 50, evictThreshold: 2));
        Assert.Equal(2, cache.SubnetCount);

        // 复检发现延迟劣化至 500ms：立即刷新延迟降权并计 1 次失败
        Assert.True(cache.RecordRevalidationOutcome(IPAddress.Parse("104.16.1.5"), passed: false, delayMs: 500, evictThreshold: 2));
        var afterDegrade = cache.Snapshot();
        Assert.Equal(new[] { "104.16.2.0/24", "104.16.1.0/24" }, afterDegrade.Select(item => item.Subnet));
        Assert.Equal(500d, afterDegrade[1].DelayMs);
        Assert.Equal(1, afterDegrade[1].ConsecutiveFailures);

        // 再次复检失败达到阈值后移除
        Assert.True(cache.RecordRevalidationOutcome(IPAddress.Parse("104.16.1.5"), passed: false, delayMs: 0, evictThreshold: 2));
        Assert.Equal("104.16.2.0/24", Assert.Single(cache.Snapshot()).Subnet);
    }
}
