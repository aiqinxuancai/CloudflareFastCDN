using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CloudflareFastCDN.Utils
{
    public class SubnetRecord
    {
        public string Subnet { get; set; } = string.Empty;   // e.g. "104.16.1.0/24"
        public double DelayMs { get; set; }  // Latest measured HTTP delay; 0 = not measured yet (manual entries)
        public int ConsecutiveFailures { get; set; } = 0; // Consecutive TCP Ping / HTTP / revalidation failure streak

        /// <summary>通过 Web 管理页面手动添加；手动子网固定排在最前，不会因缓存已满或长期未选中被挤出。</summary>
        public bool Manual { get; set; }

        /// <summary>加入缓存的时间；旧版缓存文件中没有该字段。</summary>
        public DateTimeOffset? AddedAt { get; set; }

        /// <summary>最近一次验证（TCP Ping 失败、HTTP 验证或复检）的时间。</summary>
        public DateTimeOffset? LastVerifiedAt { get; set; }

        /// <summary>最近一次在优选结果中被选为 TopN 的时间。</summary>
        public DateTimeOffset? LastSelectedAt { get; set; }

        /// <summary>连续未被选为 TopN 的优选轮数（仅自动子网累计，达到上限后自动淘汰）。</summary>
        public int UnselectedRuns { get; set; }

        public SubnetRecord Clone() => (SubnetRecord)MemberwiseClone();
    }

    public readonly record struct SubnetEditResult(bool Ok, string Message);

    /// <summary>
    /// 历史优选结果的 /24 子网缓存。主循环和 Web 管理页面共用 <see cref="Shared"/> 实例，所有成员线程安全。
    /// </summary>
    public partial class SubnetCache
    {
        public const int MaxSubnets = 10;
        public const int EvictThreshold = 3;
        public const int DefaultMaxIdleRuns = 10;
        public const string CacheFileName = "subnet_cache.json";

        private static readonly Lazy<SubnetCache> SharedInstance = new(() =>
        {
            var cache = new SubnetCache();
            cache.Load();
            return cache;
        });

        /// <summary>程序共用的缓存实例，首次访问时从数据目录加载。</summary>
        public static SubnetCache Shared => SharedInstance.Value;

        private readonly object _sync = new();
        private readonly string? _ipFile;
        private readonly string _cacheFile;
        private readonly int? _maxSubnetsOverride;
        private List<SubnetRecord> _subnets = new();
        private List<(IPAddress Network, int Prefix)> _cfRanges = new();
        private int _version;

        private int EffectiveMaxSubnets => Math.Max(1, _maxSubnetsOverride ?? AppConfig.MaxCachedSubnets);

        public int SubnetCount
        {
            get
            {
                lock (_sync)
                {
                    return _subnets.Count;
                }
            }
        }

        /// <summary>每次缓存内容变化时递增，供管理页面判断是否需要刷新。</summary>
        public int Version => Volatile.Read(ref _version);

        /// <param name="ipFile">网段列表文件；为空时每次读取 <see cref="AppPaths.IpListFile"/>。</param>
        /// <param name="cacheFile">缓存文件；为空时使用数据目录中的 subnet_cache.json。</param>
        /// <param name="maxSubnets">缓存上限覆盖值；为空时始终读取 <see cref="AppConfig.MaxCachedSubnets"/>。</param>
        public SubnetCache(string? ipFile = null, string? cacheFile = null, int? maxSubnets = null)
        {
            _ipFile = ipFile;
            _cacheFile = cacheFile ?? AppPaths.DataFile(CacheFileName);
            _maxSubnetsOverride = maxSubnets;
        }

        internal static void TrimSharedIfInitialized()
        {
            if (SharedInstance.IsValueCreated)
            {
                SharedInstance.Value.TrimToLimit();
            }
        }

        public void TrimToLimit()
        {
            bool trimmed;
            lock (_sync)
            {
                var before = _subnets.Count;
                TrimLocked(EffectiveMaxSubnets);
                trimmed = _subnets.Count != before;
                if (trimmed)
                {
                    _version++;
                }
            }

            if (trimmed)
            {
                Save();
            }
        }

        public void Load()
        {
            ReloadRanges();

            List<SubnetRecord> subnets;
            try
            {
                subnets = File.Exists(_cacheFile)
                    ? JsonSerializer.Deserialize(File.ReadAllText(_cacheFile), SubnetCacheJsonContext.Default.ListSubnetRecord) ?? new()
                    : new();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"读取子网缓存失败: {ex.Message}");
                subnets = new();
            }

            lock (_sync)
            {
                _subnets = subnets.Where(record => !string.IsNullOrEmpty(record.Subnet)).ToList();
                SortLocked();
                _version++;
            }
        }

        /// <summary>重新读取 Cloudflare 网段列表（每轮优选开始时调用，网段列表可能在运行期间被更新）。</summary>
        public void ReloadRanges()
        {
            var ipFile = _ipFile ?? AppPaths.IpListFile;
            var ranges = new List<(IPAddress Network, int Prefix)>();
            if (File.Exists(ipFile))
            {
                foreach (var line in File.ReadLines(ipFile))
                {
                    var l = line.Trim();
                    if (string.IsNullOrEmpty(l))
                        continue;

                    if (l.Contains('/'))
                    {
                        var parts = l.Split('/');
                        if (IPAddress.TryParse(parts[0], out var net) && int.TryParse(parts[1], out var prefix))
                            ranges.Add((net, prefix));
                    }
                    else if (IPAddress.TryParse(l, out var single))
                    {
                        ranges.Add((single, 32));
                    }
                }
            }

            lock (_sync)
            {
                _cfRanges = ranges;
            }
        }

        /// <summary>按抽样顺序返回缓存内容的副本。</summary>
        public List<SubnetRecord> Snapshot()
        {
            lock (_sync)
            {
                return _subnets.Select(record => record.Clone()).ToList();
            }
        }

        /// <summary>
        /// Given an IPv4 address, returns its /24 subnet string (e.g. "1.2.3.0/24") if a CF CIDR
        /// with prefix length ≤ 24 covers it (meaning a full /24 is available to sample from).
        /// Returns null if no matching CF range is found or the range is smaller than /24.
        /// </summary>
        public string? GetSubnet24(IPAddress ip)
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork)
                return null;

            List<(IPAddress Network, int Prefix)> ranges;
            lock (_sync)
            {
                ranges = _cfRanges;
            }

            var bytes = ip.GetAddressBytes();

            foreach (var (network, prefix) in ranges)
            {
                if (network.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                if (!IsInRange(ip, network, prefix))
                    continue;

                // Only cache when CF covers a full /24 or larger block
                if (prefix <= 24)
                    return $"{bytes[0]}.{bytes[1]}.{bytes[2]}.0/24";

                return null;
            }

            return null;
        }

        private static bool IsInRange(IPAddress ip, IPAddress network, int prefix)
        {
            var ipBytes = ip.GetAddressBytes();
            var netBytes = network.GetAddressBytes();
            if (ipBytes.Length != netBytes.Length)
                return false;

            uint mask = prefix == 0 ? 0u : (0xFFFFFFFFu << (32 - prefix));
            uint ipInt = (uint)(ipBytes[0] << 24 | ipBytes[1] << 16 | ipBytes[2] << 8 | ipBytes[3]);
            uint netInt = (uint)(netBytes[0] << 24 | netBytes[1] << 16 | netBytes[2] << 8 | netBytes[3]);
            return (ipInt & mask) == (netInt & mask);
        }

        /// <summary>
        /// 添加或更新一个被选中的 /24 子网，刷新为最新实测 HTTP 延迟并清零失败与未选中计数。
        /// 缓存超出上限时优先移除长期未选中或延迟最高的自动子网，手动子网不会被挤出。
        /// </summary>
        public void AddOrUpdate(string subnet24, double delayMs)
        {
            var now = DateTimeOffset.Now;
            lock (_sync)
            {
                var existing = _subnets.FirstOrDefault(s => s.Subnet == subnet24);
                if (existing != null)
                {
                    if (delayMs > 0)
                        existing.DelayMs = delayMs;
                    existing.ConsecutiveFailures = 0;
                    existing.UnselectedRuns = 0;
                    existing.LastVerifiedAt = now;
                    existing.LastSelectedAt = now;
                }
                else
                {
                    _subnets.Add(new SubnetRecord
                    {
                        Subnet = subnet24,
                        DelayMs = delayMs,
                        AddedAt = now,
                        LastVerifiedAt = now,
                        LastSelectedAt = now
                    });
                }

                SortLocked();
                TrimLocked(EffectiveMaxSubnets);
                _version++;
            }
        }

        /// <summary>
        /// 手动添加一个 /24 子网。可以输入 "a.b.c.0/24" 或该子网内的任意 IP；
        /// 子网必须被网段列表中 /24 或更大的网段覆盖。缓存已满时移除延迟最高的自动子网，全部是手动子网时拒绝添加。
        /// 成功后立即保存。
        /// </summary>
        public SubnetEditResult AddManual(string? input)
        {
            if (!TryNormalizeSubnet24(input, out var subnet, out var error))
                return new SubnetEditResult(false, error);

            var baseIp = IPAddress.Parse(subnet[..subnet.IndexOf('/')]);
            if (GetSubnet24(baseIp) == null)
                return new SubnetEditResult(false, $"{subnet} 不在 Cloudflare IP 段列表（ip.txt）中，或所在网段小于 /24");

            string? evicted = null;
            lock (_sync)
            {
                if (_subnets.Any(s => s.Subnet == subnet))
                    return new SubnetEditResult(false, $"{subnet} 已在子网缓存中");

                var maxSubnets = EffectiveMaxSubnets;
                if (_subnets.Count >= maxSubnets)
                {
                    var victimIndex = FindAutoEvictionCandidateLocked();
                    if (victimIndex < 0)
                        return new SubnetEditResult(false, $"子网缓存已满（最多 {maxSubnets} 个），请先删除不需要的子网");

                    evicted = _subnets[victimIndex].Subnet;
                    _subnets.RemoveAt(victimIndex);
                }

                _subnets.Add(new SubnetRecord { Subnet = subnet, Manual = true, AddedAt = DateTimeOffset.Now });
                SortLocked();
                _version++;
            }

            Save();
            Console.WriteLine(evicted == null
                ? $"已手动添加子网缓存 {subnet}"
                : $"已手动添加子网缓存 {subnet}，缓存已满，移除了延迟最高的 {evicted}");
            return new SubnetEditResult(true, evicted == null
                ? $"已添加 {subnet}"
                : $"已添加 {subnet}；缓存已满，已移除延迟最高的 {evicted}");
        }

        /// <summary>删除一个子网（自动或手动添加的均可），成功后立即保存。</summary>
        public SubnetEditResult Remove(string? input)
        {
            if (!TryNormalizeSubnet24(input, out var subnet, out var error))
                return new SubnetEditResult(false, error);

            lock (_sync)
            {
                if (_subnets.RemoveAll(s => s.Subnet == subnet) == 0)
                    return new SubnetEditResult(false, $"{subnet} 不在子网缓存中");
                _version++;
            }

            Save();
            Console.WriteLine($"已手动删除子网缓存 {subnet}");
            return new SubnetEditResult(true, $"已删除 {subnet}");
        }

        /// <summary>
        /// 把 "a.b.c.d" 或 "a.b.c.d/24" 规范化为 "a.b.c.0/24"。只接受点分十进制的 IPv4 地址和 /24 前缀。
        /// </summary>
        public static bool TryNormalizeSubnet24(string? input, out string subnet, out string error)
        {
            subnet = string.Empty;
            var text = input?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                error = "请输入子网，例如 104.16.1.0/24";
                return false;
            }

            var slashIdx = text.IndexOf('/');
            var address = slashIdx >= 0 ? text[..slashIdx].Trim() : text;
            if (slashIdx >= 0 && text[(slashIdx + 1)..].Trim() != "24")
            {
                error = $"{text} 无效：仅支持 /24 子网，也可以直接输入子网内的任意 IP";
                return false;
            }

            if (!Ipv4Pattern().IsMatch(address)
                || !IPAddress.TryParse(address, out var ip)
                || ip.AddressFamily != AddressFamily.InterNetwork)
            {
                error = $"{text} 不是有效的 IPv4 地址或 /24 子网";
                return false;
            }

            var bytes = ip.GetAddressBytes();
            subnet = $"{bytes[0]}.{bytes[1]}.{bytes[2]}.0/24";
            error = string.Empty;
            return true;
        }

        [GeneratedRegex(@"^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$")]
        private static partial Regex Ipv4Pattern();

        /// <summary>
        /// 按下一轮优选的抽样策略从缓存子网中各随机抽取 1 个 IP。
        /// 当名额 ≥ 2 且缓存总数大于名额时，前 count-1 个名额给排在最前的子网，
        /// 保留 1 个名额轮转抽样最久未验证的候补子网，避免候补子网长期得不到验证和延迟刷新。
        /// </summary>
        public List<(IPAddress IP, string Subnet)> RandomSampleIPs(int count)
        {
            var result = new List<(IPAddress, string)>();
            var rng = new Random();

            lock (_sync)
            {
                foreach (var (record, _) in SelectSubnetsForSamplingLocked(count))
                {
                    var ip = GetRandomIPFromSubnet24(record.Subnet, rng);
                    if (ip != null)
                        result.Add((ip, record.Subnet));
                }
            }

            return result;
        }

        /// <summary>
        /// 返回下一轮优选每个缓存子网的抽样模式（"primary" / "rotation"），未入围的子网不在此字典中。
        /// </summary>
        public Dictionary<string, string> GetNextSampleModes(int count)
        {
            lock (_sync)
            {
                return SelectSubnetsForSamplingLocked(count)
                    .ToDictionary(item => item.Record.Subnet, item => item.IsRotation ? "rotation" : "primary");
            }
        }

        private List<(SubnetRecord Record, bool IsRotation)> SelectSubnetsForSamplingLocked(int count)
        {
            if (count <= 0 || _subnets.Count == 0)
                return new List<(SubnetRecord, bool)>();

            if (count >= _subnets.Count)
                return _subnets.Select(record => (record, false)).ToList();

            if (count == 1)
                return new List<(SubnetRecord, bool)> { (_subnets[0], false) };

            var primaryCount = count - 1;
            var selected = _subnets.Take(primaryCount).Select(record => (record, false)).ToList();
            var remaining = _subnets.Skip(primaryCount).ToList();
            var manualRemaining = remaining.Where(record => record.Manual).ToList();
            var pool = manualRemaining.Count > 0 ? manualRemaining : remaining;
            var stalest = pool
                .OrderBy(record => record.LastVerifiedAt ?? DateTimeOffset.MinValue)
                .First();
            selected.Add((stalest, true));
            return selected;
        }

        /// <summary>
        /// 从全部已缓存的 /24 子网中随机抽取指定数量的不重复 IP（供快捷 HTTP 测速使用）。
        /// 请求数量大于缓存子网数时会轮转不同子网补足。
        /// </summary>
        public List<(IPAddress IP, string Subnet)> SampleRandomIPs(int count)
        {
            var result = new List<(IPAddress, string)>();
            if (count <= 0)
            {
                return result;
            }

            List<string> subnets;
            lock (_sync)
            {
                subnets = _subnets.Select(record => record.Subnet).ToList();
            }

            if (subnets.Count == 0)
            {
                return result;
            }

            var rng = Random.Shared;
            for (int i = subnets.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (subnets[i], subnets[j]) = (subnets[j], subnets[i]);
            }

            var seen = new HashSet<IPAddress>();
            var maxAttempts = count * 12;
            for (int attempt = 0; attempt < maxAttempts && result.Count < count; attempt++)
            {
                var subnet = subnets[attempt % subnets.Count];
                var ip = GetRandomIPFromSubnet24(subnet, rng);
                if (ip != null && seen.Add(ip))
                {
                    result.Add((ip, subnet));
                }
            }

            return result;
        }

        /// <summary>
        /// Updates consecutive-failure counters based on TcpPing results from the subnet cache phase.
        /// Subnets whose sampled IP passed have their counter reset to 0.
        /// Subnets whose sampled IP failed have their counter incremented; once it reaches
        /// <paramref name="evictThreshold"/> they are evicted from the cache.
        /// Subnets removed from the cache in the meantime (e.g. via the web page) are ignored.
        /// Returns true if any subnets were evicted.
        /// </summary>
        public bool RecordTcpPingOutcomes(
            IEnumerable<(IPAddress IP, string Subnet)> sampled,
            IEnumerable<IPAddress> passedIPs,
            int? evictThreshold = null)
        {
            var threshold = Math.Max(1, evictThreshold ?? AppConfig.SubnetEvictThreshold);
            var passedSet = new HashSet<IPAddress>(passedIPs);
            var toRemove = new List<string>();
            var now = DateTimeOffset.Now;

            lock (_sync)
            {
                foreach (var (ip, subnet) in sampled)
                {
                    var record = _subnets.FirstOrDefault(s => s.Subnet == subnet);
                    if (record == null)
                        continue;

                    if (passedSet.Contains(ip))
                    {
                        record.ConsecutiveFailures = 0;
                    }
                    else
                    {
                        record.LastVerifiedAt = now;
                        record.ConsecutiveFailures++;
                        if (record.ConsecutiveFailures >= threshold)
                        {
                            toRemove.Add(subnet);
                            Console.WriteLine($"子网缓存淘汰：{subnet} 连续{record.ConsecutiveFailures}次TCP Ping失败，已移除");
                        }
                    }
                }

                foreach (var subnet in toRemove)
                    _subnets.RemoveAll(s => s.Subnet == subnet);

                _version++;
            }

            return toRemove.Count > 0;
        }

        /// <summary>
        /// 将最终 HTTP 验证结果反馈回子网缓存：
        /// 通过的子网刷新为最新实测 HTTP 延迟并清零失败计数；未通过的子网累计失败次数并在达到阈值后移除。
        /// 仅更新缓存中已存在的子网，不会新增子网。
        /// </summary>
        public bool RecordHttpOutcomes(
            IEnumerable<(string Subnet, bool Passed, double DelayMs)> outcomes,
            int? evictThreshold = null)
        {
            var threshold = Math.Max(1, evictThreshold ?? AppConfig.SubnetEvictThreshold);
            var now = DateTimeOffset.Now;
            var changed = false;
            var toRemove = new List<string>();

            var grouped = outcomes
                .GroupBy(item => item.Subnet, StringComparer.Ordinal)
                .Select(group =>
                {
                    var passedItems = group.Where(item => item.Passed).ToList();
                    var passed = passedItems.Count > 0;
                    var bestDelay = passed
                        ? passedItems.Where(item => item.DelayMs > 0).Select(item => item.DelayMs).DefaultIfEmpty(0).Min()
                        : 0d;
                    return (Subnet: group.Key, Passed: passed, DelayMs: bestDelay);
                })
                .ToList();

            lock (_sync)
            {
                foreach (var (subnet, passed, delayMs) in grouped)
                {
                    var record = _subnets.FirstOrDefault(s => s.Subnet == subnet);
                    if (record == null)
                        continue;

                    changed = true;
                    record.LastVerifiedAt = now;
                    if (passed)
                    {
                        if (delayMs > 0)
                            record.DelayMs = delayMs;
                        record.ConsecutiveFailures = 0;
                    }
                    else
                    {
                        record.ConsecutiveFailures++;
                        if (record.ConsecutiveFailures >= threshold)
                        {
                            toRemove.Add(subnet);
                            Console.WriteLine($"子网缓存淘汰：{subnet} 连续{record.ConsecutiveFailures}次检测失败（HTTP验证未通过），已移除");
                        }
                    }
                }

                if (changed)
                {
                    foreach (var subnet in toRemove)
                        _subnets.RemoveAll(s => s.Subnet == subnet);

                    SortLocked();
                    _version++;
                }
            }

            return changed;
        }

        /// <summary>
        /// 在一轮成功选出 IP 的优选结束后，更新缓存子网的未选中轮数：
        /// 本轮被选入 TopN 的子网清零计数并记录选中时间；其余自动子网累计未选中轮数，达到上限后自动淘汰。
        /// </summary>
        public bool RecordSelectionRound(IEnumerable<string> selectedSubnets, int? maxIdleRuns = null)
        {
            var idleLimit = maxIdleRuns ?? AppConfig.SubnetMaxIdleRuns;
            var selectedSet = new HashSet<string>(selectedSubnets, StringComparer.Ordinal);
            var now = DateTimeOffset.Now;
            var changed = false;
            var toRemove = new List<string>();

            lock (_sync)
            {
                foreach (var record in _subnets)
                {
                    if (selectedSet.Contains(record.Subnet))
                    {
                        record.UnselectedRuns = 0;
                        record.LastSelectedAt = now;
                        changed = true;
                    }
                    else if (!record.Manual)
                    {
                        record.UnselectedRuns++;
                        changed = true;
                        if (idleLimit > 0 && record.UnselectedRuns >= idleLimit)
                        {
                            toRemove.Add(record.Subnet);
                            Console.WriteLine($"子网缓存淘汰：{record.Subnet} 连续{record.UnselectedRuns}轮优选未被选中，已移除");
                        }
                    }
                }

                if (changed)
                {
                    foreach (var subnet in toRemove)
                        _subnets.RemoveAll(s => s.Subnet == subnet);

                    _version++;
                }
            }

            return changed;
        }

        /// <summary>
        /// 将已分配 IP 的复检结果反馈给其所在的缓存子网（若存在），使劣化子网在局部重选前立即降权或计入失败。
        /// </summary>
        public bool RecordRevalidationOutcome(IPAddress ip, bool passed, double delayMs, int? evictThreshold = null)
        {
            var subnet = GetSubnet24(ip);
            if (subnet == null)
                return false;

            var threshold = Math.Max(1, evictThreshold ?? AppConfig.SubnetEvictThreshold);
            var now = DateTimeOffset.Now;
            var changed = false;

            lock (_sync)
            {
                var record = _subnets.FirstOrDefault(s => s.Subnet == subnet);
                if (record == null)
                    return false;

                changed = true;
                record.LastVerifiedAt = now;
                if (passed)
                {
                    if (delayMs > 0)
                        record.DelayMs = delayMs;
                    record.ConsecutiveFailures = 0;
                }
                else
                {
                    if (delayMs > 0)
                        record.DelayMs = delayMs;
                    record.ConsecutiveFailures++;
                    if (record.ConsecutiveFailures >= threshold)
                    {
                        _subnets.Remove(record);
                        Console.WriteLine($"子网缓存淘汰：{subnet} 复检异常且连续{record.ConsecutiveFailures}次检测失败，已移除");
                    }
                }

                SortLocked();
                _version++;
            }

            if (changed)
                Save();

            return changed;
        }

        internal static void RecordRevalidationOutcomeIfInitialized(IPAddress ip, bool passed, double delayMs)
        {
            if (SharedInstance.IsValueCreated)
            {
                SharedInstance.Value.RecordRevalidationOutcome(ip, passed, delayMs);
            }
        }

        private static IPAddress? GetRandomIPFromSubnet24(string subnet24, Random rng)
        {
            var slashIdx = subnet24.IndexOf('/');
            var baseStr = slashIdx >= 0 ? subnet24[..slashIdx] : subnet24;
            if (!IPAddress.TryParse(baseStr, out var baseIP))
                return null;

            var bytes = baseIP.GetAddressBytes();
            bytes[3] = (byte)rng.Next(1, 255); // host part 1–254
            return new IPAddress(bytes);
        }

        /// <summary>抽样顺序：手动子网在前，其余按延迟升序；排序稳定，相同延迟保持原有顺序。</summary>
        private void SortLocked()
        {
            _subnets = _subnets
                .OrderByDescending(s => s.Manual)
                .ThenBy(s => s.DelayMs)
                .ToList();
        }

        /// <summary>超出上限时优先移除长期未被选中的自动子网，其次移除延迟最高的自动子网；手动子网不会被挤出。</summary>
        private void TrimLocked(int maxSubnets)
        {
            while (_subnets.Count > maxSubnets)
            {
                var index = FindAutoEvictionCandidateLocked();
                if (index < 0)
                    break;
                _subnets.RemoveAt(index);
            }
        }

        private int FindAutoEvictionCandidateLocked()
        {
            var victimIndex = -1;
            for (int i = 0; i < _subnets.Count; i++)
            {
                var candidate = _subnets[i];
                if (candidate.Manual)
                    continue;

                if (victimIndex < 0)
                {
                    victimIndex = i;
                    continue;
                }

                var current = _subnets[victimIndex];
                if (candidate.UnselectedRuns > current.UnselectedRuns
                    || (candidate.UnselectedRuns == current.UnselectedRuns && candidate.DelayMs >= current.DelayMs))
                {
                    victimIndex = i;
                }
            }

            return victimIndex;
        }

        public void Save()
        {
            try
            {
                var dir = Path.GetDirectoryName(_cacheFile);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                // 在锁内写入，避免主循环与管理页面同时保存时互相覆盖
                lock (_sync)
                {
                    var json = JsonSerializer.Serialize(_subnets, SubnetCacheJsonContext.Default.ListSubnetRecord);
                    File.WriteAllText(_cacheFile, json);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"保存子网缓存失败: {ex.Message}");
            }
        }
    }

    /// <summary>缓存文件沿用原有的属性名（PascalCase），兼容旧版文件；使用源生成以支持 AOT 发布。</summary>
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(List<SubnetRecord>))]
    internal partial class SubnetCacheJsonContext : JsonSerializerContext
    {
    }
}
