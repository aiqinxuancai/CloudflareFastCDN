using CloudflareFastCDN.Settings;
using CloudflareFastCDN.Utils;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace CloudflareFastCDN.Web
{
    /// <summary>
    /// Web 管理页面的快捷工具：对指定 IP、CIDR 网段或子网缓存随机 IP 进行 HTTP 延迟测试，
    /// 以及手动修改 Top1 ~ TopN 的已分配 IP 并立即同步 DNS。
    /// </summary>
    internal static partial class QuickToolsApi
    {
        public const int DefaultSampleCount = 3;
        public const int MaxSampleCount = 10;
        public const int MaxProbeCount = 3;
        private const int MaxProbeConcurrency = 3;

        public static bool TryParseStrictIpv4(string? input, out IPAddress ip)
        {
            ip = IPAddress.None;
            var text = input?.Trim() ?? string.Empty;
            if (!Ipv4Pattern().IsMatch(text)
                || !IPAddress.TryParse(text, out var parsed)
                || parsed.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            ip = parsed;
            return true;
        }

        /// <summary>
        /// 解析单个 IPv4 或 IPv4 CIDR，并随机抽取最多 <paramref name="count"/> 个不重复的可用 IPv4 地址。
        /// </summary>
        public static bool TryParseTarget(string? input, int count, out List<(IPAddress IP, string Source)> targets, out string error)
        {
            targets = new List<(IPAddress, string)>();
            error = string.Empty;
            var text = input?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                error = "请输入 IPv4 地址或 CIDR 网段，例如 104.16.1.23 或 104.16.1.0/24";
                return false;
            }

            var sampleCount = Math.Clamp(count <= 0 ? DefaultSampleCount : count, 1, MaxSampleCount);
            if (!text.Contains('/'))
            {
                if (!TryParseStrictIpv4(text, out var singleIp))
                {
                    error = $"{text} 不是有效的 IPv4 地址或 CIDR 网段";
                    return false;
                }

                targets.Add((singleIp, "指定 IP"));
                return true;
            }

            var parts = text.Split('/');
            if (parts.Length != 2
                || !TryParseStrictIpv4(parts[0], out var baseIp)
                || !int.TryParse(parts[1].Trim(), out var prefix)
                || prefix is < 0 or > 32)
            {
                error = $"{text} 不是有效的 IPv4 CIDR 网段，例如 104.16.1.0/24";
                return false;
            }

            var mask = prefix == 0 ? 0u : (0xFFFFFFFFu << (32 - prefix));
            var network = ToUInt32(baseIp) & mask;
            var normalizedCidr = $"{FromUInt32(network)}/{prefix}";

            foreach (var ip in SampleFromCidr(network, prefix, sampleCount))
            {
                targets.Add((ip, normalizedCidr));
            }

            return true;
        }

        public static async Task<QuickHttpProbeResponse> ProbeAsync(
            QuickHttpProbeRequest request,
            CancellationToken cancellationToken,
            Func<IPAddress, CancellationToken, Task<(bool success, TimeSpan delay, string error)>>? singlePingAsync = null,
            SubnetCache? cache = null)
        {
            var count = Math.Clamp(request.Count <= 0 ? DefaultSampleCount : request.Count, 1, MaxSampleCount);
            var probes = Math.Clamp(request.Probes <= 0 ? 1 : request.Probes, 1, MaxProbeCount);
            var mode = (request.Mode ?? "target").Trim().ToLowerInvariant();

            List<(IPAddress IP, string Source)> targets;
            if (mode == "cache")
            {
                var sampled = (cache ?? SubnetCache.Shared).SampleRandomIPs(count);
                if (sampled.Count == 0)
                {
                    return new QuickHttpProbeResponse
                    {
                        Ok = false,
                        Message = "子网缓存为空，请先完成优选或在「设置 → 子网缓存」中手动添加子网"
                    };
                }

                targets = sampled.Select(item => (item.IP, $"子网缓存 {item.Subnet}")).ToList();
            }
            else if (mode == "target")
            {
                if (!TryParseTarget(request.Target, count, out targets, out var error))
                {
                    return new QuickHttpProbeResponse { Ok = false, Message = error };
                }
            }
            else
            {
                return new QuickHttpProbeResponse { Ok = false, Message = "不支持的测速模式" };
            }

            var httpPing = new Httping();
            singlePingAsync ??= (ip, ct) => httpPing.SinglePing(ip, pauseAfterBackoff: false, ct);

            using var gate = new SemaphoreSlim(Math.Min(MaxProbeConcurrency, targets.Count));
            var tasks = targets.Select(async target =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    int successCount = 0;
                    TimeSpan totalDelay = TimeSpan.Zero;
                    string lastError = string.Empty;

                    for (int i = 0; i < probes; i++)
                    {
                        var result = await singlePingAsync(target.IP, cancellationToken);
                        if (result.success)
                        {
                            successCount++;
                            totalDelay += result.delay;
                        }
                        else
                        {
                            lastError = result.error;
                        }
                    }

                    var avgMs = successCount > 0
                        ? Math.Round(totalDelay.TotalMilliseconds / successCount, 2)
                        : (double?)null;
                    return new QuickHttpProbeResult
                    {
                        Ip = target.IP.ToString(),
                        Source = target.Source,
                        Success = successCount > 0,
                        SuccessCount = successCount,
                        TotalProbes = probes,
                        DelayMs = avgMs,
                        Error = successCount == probes
                            ? null
                            : (string.IsNullOrWhiteSpace(lastError) ? "HTTP 检测失败" : lastError)
                    };
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            var results = (await Task.WhenAll(tasks))
                .OrderByDescending(item => item.Success)
                .ThenBy(item => item.DelayMs ?? double.MaxValue)
                .ToList();

            var succeeded = results.Count(item => item.Success);
            return new QuickHttpProbeResponse
            {
                Ok = true,
                ProbeUrl = AppConfig.HttpProbeUrl,
                Results = results,
                Message = $"共测试 {results.Count} 个 IP，成功 {succeeded} 个"
            };
        }

        public static Task<(int StatusCode, ManualAssignResponse Response)> AssignAsync(
            ManualAssignRequest request,
            CancellationToken cancellationToken)
        {
            if (request.Rank is < 1 or > SettingDefinitions.MaxRank)
            {
                return Task.FromResult((StatusCodes.Status400BadRequest, new ManualAssignResponse
                {
                    Ok = false,
                    Message = $"目标名次超出范围，应为 Top1 ~ Top{SettingDefinitions.MaxRank}"
                }));
            }

            if (!TryParseStrictIpv4(request.Ip, out var ip))
            {
                return Task.FromResult((StatusCodes.Status400BadRequest, new ManualAssignResponse
                {
                    Ok = false,
                    Message = $"IP 地址格式无效：{request.Ip}"
                }));
            }

            double? delayMs = request.DelayMs is > 0 and < 600000 && double.IsFinite(request.DelayMs.Value)
                ? request.DelayMs.Value
                : null;
            return Program.ManualAssignRankAsync(request.Rank, ip, delayMs, cancellationToken);
        }

        private static List<IPAddress> SampleFromCidr(uint network, int prefix, int count)
        {
            if (prefix == 32)
            {
                return new List<IPAddress> { FromUInt32(network) };
            }

            var rng = Random.Shared;
            if (prefix == 31)
            {
                var pair = new[] { network, network + 1 };
                if (rng.Next(2) == 1)
                {
                    (pair[0], pair[1]) = (pair[1], pair[0]);
                }

                return pair.Take(count).Select(FromUInt32).ToList();
            }

            var seen = new HashSet<uint>();
            var results = new List<IPAddress>();

            if (prefix <= 24)
            {
                var blocks = 1UL << (24 - prefix);
                var maxUnique = (int)Math.Min((ulong)count, blocks * 254UL);
                var maxAttempts = maxUnique * 20;
                for (int attempt = 0; attempt < maxAttempts && results.Count < maxUnique; attempt++)
                {
                    var block = (uint)rng.NextInt64(0, (long)blocks);
                    var host = (uint)rng.Next(1, 255);
                    var value = network | (block << 8) | host;
                    if (seen.Add(value))
                    {
                        results.Add(FromUInt32(value));
                    }
                }

                return results;
            }

            var hostCount = 1UL << (32 - prefix);
            var usable = (int)(hostCount - 2);
            var targetCount = Math.Min(count, usable);
            var offsets = Enumerable.Range(1, usable).ToArray();
            for (int i = 0; i < targetCount; i++)
            {
                int j = rng.Next(i, usable);
                (offsets[i], offsets[j]) = (offsets[j], offsets[i]);
                results.Add(FromUInt32(network + (uint)offsets[i]));
            }

            return results;
        }

        private static uint ToUInt32(IPAddress ip)
        {
            var bytes = ip.GetAddressBytes();
            return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        }

        private static IPAddress FromUInt32(uint value)
        {
            return new IPAddress(new[]
            {
                (byte)(value >> 24),
                (byte)(value >> 16),
                (byte)(value >> 8),
                (byte)value
            });
        }

        [GeneratedRegex(@"^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$")]
        private static partial Regex Ipv4Pattern();
    }

    internal sealed class QuickHttpProbeRequest
    {
        /// <summary>"target"（指定 IP 或 CIDR）或 "cache"（从子网缓存随机抽样）。</summary>
        public string Mode { get; set; } = "target";
        public string? Target { get; set; }
        public int Count { get; set; } = QuickToolsApi.DefaultSampleCount;
        public int Probes { get; set; } = 1;
    }

    internal sealed class QuickHttpProbeResponse
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = string.Empty;
        public string? ProbeUrl { get; set; }
        public List<QuickHttpProbeResult> Results { get; set; } = new();
    }

    internal sealed class QuickHttpProbeResult
    {
        public string Ip { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public bool Success { get; set; }
        public int SuccessCount { get; set; }
        public int TotalProbes { get; set; }
        public double? DelayMs { get; set; }
        public string? Error { get; set; }
    }

    internal sealed class ManualAssignRequest
    {
        public int Rank { get; set; }
        public string Ip { get; set; } = string.Empty;
        public double? DelayMs { get; set; }
    }

    internal sealed class ManualAssignResponse
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = string.Empty;
        public int Rank { get; set; }
        public string? Ip { get; set; }
        public double? BaselineMs { get; set; }
        public List<DnsUpdateResult> DnsUpdates { get; set; } = new();
    }
}
