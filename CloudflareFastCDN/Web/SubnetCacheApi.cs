using CloudflareFastCDN.Utils;

namespace CloudflareFastCDN.Web
{
    /// <summary>
    /// Web 管理页面查看与手动增删子网缓存。
    /// </summary>
    internal static class SubnetCacheApi
    {
        public static SubnetCacheResponse GetCache()
        {
            var cache = SubnetCache.Shared;
            // 先取版本再取内容：两者之间发生变化时页面下次轮询会再刷新一次
            var version = cache.Version;
            var sampleCount = Math.Min(AppConfig.CachedCandidateCount, Math.Min(AppConfig.HttpCandidateCount, AppConfig.MaxCachedSubnets));
            var sampleModes = cache.GetNextSampleModes(sampleCount);
            return new SubnetCacheResponse
            {
                Version = version,
                MaxSubnets = AppConfig.MaxCachedSubnets,
                EvictThreshold = AppConfig.SubnetEvictThreshold,
                MaxIdleRuns = AppConfig.SubnetMaxIdleRuns,
                SampleCount = sampleCount,
                Subnets = cache.Snapshot().Select(record => new SubnetCacheEntry
                {
                    Subnet = record.Subnet,
                    DelayMs = record.DelayMs > 0 ? Math.Round(record.DelayMs, 2) : null,
                    ConsecutiveFailures = record.ConsecutiveFailures,
                    UnselectedRuns = record.UnselectedRuns,
                    Manual = record.Manual,
                    AddedAt = record.AddedAt,
                    LastVerifiedAt = record.LastVerifiedAt,
                    LastSelectedAt = record.LastSelectedAt,
                    NextSampleMode = sampleModes.GetValueOrDefault(record.Subnet, "standby")
                }).ToList()
            };
        }

        public static SubnetActionResponse Add(SubnetUpdateRequest request)
        {
            return ToResponse(SubnetCache.Shared.AddManual(request.Subnet));
        }

        public static SubnetActionResponse Remove(SubnetUpdateRequest request)
        {
            return ToResponse(SubnetCache.Shared.Remove(request.Subnet));
        }

        private static SubnetActionResponse ToResponse(SubnetEditResult result)
        {
            return new SubnetActionResponse
            {
                Ok = result.Ok,
                Message = result.Message,
                Cache = GetCache()
            };
        }
    }

    internal sealed class SubnetCacheResponse
    {
        public int Version { get; set; }
        public int MaxSubnets { get; set; }
        public int EvictThreshold { get; set; }
        public int MaxIdleRuns { get; set; }

        /// <summary>下一轮优选从缓存中抽取验证的子网数量。</summary>
        public int SampleCount { get; set; }

        public List<SubnetCacheEntry> Subnets { get; set; } = new();
    }

    internal sealed class SubnetCacheEntry
    {
        public string Subnet { get; set; } = string.Empty;

        /// <summary>最新实测 HTTP 延迟；手动添加且尚未测得时为空。</summary>
        public double? DelayMs { get; set; }

        public int ConsecutiveFailures { get; set; }
        public int UnselectedRuns { get; set; }
        public bool Manual { get; set; }
        public DateTimeOffset? AddedAt { get; set; }
        public DateTimeOffset? LastVerifiedAt { get; set; }
        public DateTimeOffset? LastSelectedAt { get; set; }

        /// <summary>primary（优先抽样）/ rotation（轮转抽样）/ standby（候补）。</summary>
        public string NextSampleMode { get; set; } = "standby";
    }

    internal sealed class SubnetUpdateRequest
    {
        public string? Subnet { get; set; }
    }

    internal sealed class SubnetActionResponse
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = string.Empty;
        public SubnetCacheResponse? Cache { get; set; }
    }
}
