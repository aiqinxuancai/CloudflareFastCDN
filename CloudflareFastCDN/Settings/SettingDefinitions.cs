using CloudflareFastCDN.Services;
using CloudflareFastCDN.Utils;
using System.Globalization;

namespace CloudflareFastCDN.Settings
{
    internal enum SettingType
    {
        Text,
        Secret,
        Integer,
        Number,
        Boolean,
        Url,
        Headers,
        Host
    }

    internal sealed record SettingGroupDefinition(string Id, string Name, string? Description = null);

    /// <summary>
    /// 一个可在 Web 页面编辑的标量设置。Key 与配置文件中的 JSON 路径一致，便于对照手工编辑。
    /// </summary>
    internal sealed class SettingDefinition
    {
        public required string Key { get; init; }
        public required string Group { get; init; }
        public required string Label { get; init; }
        public required SettingType Type { get; init; }
        public string DefaultValue { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public double? Min { get; init; }
        public double? Max { get; init; }
        public bool AllowZero { get; init; }
        public bool RestartRequired { get; init; }

        /// <summary>旧版环境变量 / 命令行参数 / settings.json 中使用的名称，仅用于一次性迁移。</summary>
        public IReadOnlyList<string> LegacyKeys { get; init; } = Array.Empty<string>();

        /// <summary>读取当前值（规范化后的字符串形式）。</summary>
        public required Func<AppSettings, string> Get { get; init; }

        /// <summary>写入已通过校验的规范化值。</summary>
        public required Action<AppSettings, string> Set { get; init; }
    }

    internal static class SettingDefinitions
    {
        /// <summary>
        /// 域名可使用的最大名次，与概览图表可区分的系列颜色数量一致。
        /// 实际可用名次还受每轮候选 IP 数（<see cref="SelectionSettings.HttpCandidateCount"/>）限制。
        /// </summary>
        public const int MaxRank = 8;

        public const int MaxHttpCandidateCount = 30;

        public const string GroupSelection = "selection";
        public const string GroupPing = "ping";
        public const string GroupSubnetCache = "subnetCache";
        public const string GroupHttp = "http";
        public const string GroupRevalidation = "revalidation";
        public const string GroupSchedule = "schedule";
        public const string GroupWeb = "web";

        // DNS 账号与域名在「DNS 解析」页面单独管理，不属于这里的设置分组
        public static IReadOnlyList<SettingGroupDefinition> Groups { get; } = new List<SettingGroupDefinition>
        {
            new(GroupSelection, "优选参数", "每轮全量优选的规模与排序方式。"),
            new(GroupPing, "Ping 筛选", "两轮 ICMP Ping 从抽样 IP 中筛出低延迟、无丢包的候选。"),
            new(GroupSubnetCache, "子网缓存", "每轮优选会缓存 Top1 所在的 /24 子网。添加或删除子网立即生效，下方抽样与淘汰参数需保存后生效。"),
            new(GroupHttp, "HTTP 检测", "候选 IP 最终 HTTP 验证与下载测速的参数。"),
            new(GroupRevalidation, "复检参数",
                "定时到期或手动点击「立即复检」时，对所有已分配 IP 进行 HTTP 复检的参数；任一 IP 复检失败或延迟超限时，仅为其对应的名次重新优选。"),
            new(GroupSchedule, "运行策略"),
            new(GroupWeb, "Web 管理"),
        };

        public static IReadOnlyList<SettingDefinition> All { get; } = new List<SettingDefinition>
        {
            Integer("selection.maxIps", GroupSelection, "每轮抽样 IP 数", 400, 1, 10000, "每轮全量优选从 Cloudflare 网段中最多抽样的 IP 数量",
                s => s.Selection.MaxIps, (s, v) => s.Selection.MaxIps = v, "MAX_IPS"),
            Integer("selection.httpCandidateCount", GroupSelection, "每轮候选 IP 数", 10, 1, MaxHttpCandidateCount,
                "每轮选出进入最终 HTTP 验证的 IP 数量（ICMP 筛选结果与子网缓存合计），通过验证的 IP 依次排出 Top 名次，也决定了域名最多能选到第几名；不能小于域名已使用的最高名次。每个候选约需 1 分钟验证，数量越多单轮耗时越长",
                s => s.Selection.HttpCandidateCount, (s, v) => s.Selection.HttpCandidateCount = v),
            Boolean("selection.bandwidthPriority", GroupSelection, "带宽优先", "开启后下载 /speedtest 测速并按带宽排序，测速失败自动回退为延迟优先",
                s => s.Selection.BandwidthPriority, (s, v) => s.Selection.BandwidthPriority = v, "BANDWIDTH_PRIORITY"),
            Boolean("selection.updateIpList", GroupSelection, "启动时更新 IP 段", "启动时从 Cloudflare 官方更新 IPv4 网段列表",
                s => s.Selection.UpdateIpList, (s, v) => s.Selection.UpdateIpList = v, "UPDATE_IP_LIST", restartRequired: true),

            Integer("selection.pingThreads", GroupPing, "Ping 并发数", 8, 1, 256, "ICMP / TCP Ping 的并发线程数",
                s => s.Selection.PingThreads, (s, v) => s.Selection.PingThreads = v, "PING_THREADS"),
            Integer("selection.pingIntervalMs", GroupPing, "Ping 间隔（毫秒）", 150, 1, 10000, "同一 IP 两次 ICMP Ping 之间的间隔",
                s => s.Selection.PingIntervalMs, (s, v) => s.Selection.PingIntervalMs = v, "PING_INTERVAL_MS"),
            Integer("selection.pingTimeoutMs", GroupPing, "Ping 超时（毫秒）", 1000, 100, 10000, "单次 ICMP / TCP Ping 的超时时间",
                s => s.Selection.PingTimeoutMs, (s, v) => s.Selection.PingTimeoutMs = v),
            Integer("selection.firstRoundPingCount", GroupPing, "第 1 轮 Ping 次数", 4, 1, 20,
                "第 1 轮全量 ICMP Ping 对每个抽样 IP 发送的探测次数",
                s => s.Selection.FirstRoundPingCount, (s, v) => s.Selection.FirstRoundPingCount = v),
            Integer("selection.firstRoundMaxPacketLoss", GroupPing, "第 1 轮最大允许丢包", 0, 0, 19,
                "第 1 轮 ICMP Ping 允许的最大丢包次数，须小于第 1 轮 Ping 次数",
                s => s.Selection.FirstRoundMaxPacketLoss, (s, v) => s.Selection.FirstRoundMaxPacketLoss = v),
            Integer("selection.secondRoundCandidatePercent", GroupPing, "第 2 轮候选比例（%）", 25, 1, 100,
                "第 2 轮 ICMP Ping 选取本轮抽样总数的前百分之多少（向上取整）",
                s => s.Selection.SecondRoundCandidatePercent, (s, v) => s.Selection.SecondRoundCandidatePercent = v),
            Integer("selection.secondRoundPingCount", GroupPing, "第 2 轮 Ping 次数", 5, 1, 20,
                "第 2 轮 ICMP Ping 对每个入围 IP 发送的探测次数",
                s => s.Selection.SecondRoundPingCount, (s, v) => s.Selection.SecondRoundPingCount = v),
            Integer("selection.secondRoundMaxPacketLoss", GroupPing, "第 2 轮最大允许丢包", 0, 0, 19,
                "第 2 轮 ICMP Ping 允许的最大丢包次数，须小于第 2 轮 Ping 次数",
                s => s.Selection.SecondRoundMaxPacketLoss, (s, v) => s.Selection.SecondRoundMaxPacketLoss = v),

            Integer("selection.cachedCandidateCount", GroupSubnetCache, "每轮抽取 IP 数", 3, 0, MaxHttpCandidateCount,
                "每轮从子网缓存中取出验证的 IP 数量，通过 TCP Ping 的直接进入最终验证并占用候选名额；不能大于每轮候选 IP 数和子网缓存上限，0 表示不从缓存取 IP",
                s => s.Selection.CachedCandidateCount, (s, v) => s.Selection.CachedCandidateCount = v),
            Integer("selection.maxCachedSubnets", GroupSubnetCache, "子网缓存上限", SubnetCache.MaxSubnets, 1, 100,
                "最多保存的历史优选 /24 子网数量；手动添加的子网不会因缓存已满被挤出",
                s => s.Selection.MaxCachedSubnets, (s, v) => s.Selection.MaxCachedSubnets = v),
            Integer("selection.subnetProbePingCount", GroupSubnetCache, "TCP Ping 次数", 2, 1, 10,
                "子网缓存阶段对每个抽样 IP 发起的 TCP Ping 次数",
                s => s.Selection.SubnetProbePingCount, (s, v) => s.Selection.SubnetProbePingCount = v),
            Integer("selection.tcpPingPort", GroupSubnetCache, "TCP Ping 端口", 443, 1, 65535, "子网缓存阶段进行 TCP Ping 探测的目标端口",
                s => s.Selection.TcpPingPort, (s, v) => s.Selection.TcpPingPort = v),
            Integer("selection.subnetEvictThreshold", GroupSubnetCache, "失败淘汰次数", SubnetCache.EvictThreshold, 1, 20,
                "缓存中的子网连续多少次探测失败（TCP Ping、HTTP 验证或复检异常）后自动移除",
                s => s.Selection.SubnetEvictThreshold, (s, v) => s.Selection.SubnetEvictThreshold = v),
            Integer("selection.subnetMaxIdleRuns", GroupSubnetCache, "未选中淘汰轮数", SubnetCache.DefaultMaxIdleRuns, 0, 100,
                "自动缓存的子网连续多少轮优选未被选中后自动移除，避免长期占坑；0 表示不限制（手动子网不受影响）",
                s => s.Selection.SubnetMaxIdleRuns, (s, v) => s.Selection.SubnetMaxIdleRuns = v),

            new()
            {
                Key = "http.probeUrl", Group = GroupHttp, Label = "HTTP 验证地址", Type = SettingType.Url,
                DefaultValue = "https://www.visa.cn/", Description = "建议使用已开启 Cloudflare 代理（黄云）的自有站点",
                LegacyKeys = new[] { "HTTP_PROBE_URL" },
                Get = s => s.Http.ProbeUrl, Set = (s, v) => s.Http.ProbeUrl = v
            },
            new()
            {
                Key = "http.probeHeaders", Group = GroupHttp, Label = "附加请求头", Type = SettingType.Headers,
                Description = "HTTP 验证和测速请求附加的请求头，每行一个，格式为 Header-Name: Value",
                LegacyKeys = new[] { "HTTP_PROBE_HEADERS" },
                Get = s => FormatHeaders(s.Http.ProbeHeaders), Set = (s, v) => s.Http.ProbeHeaders = ParseHeaders(v)
            },
            Integer("http.probeTimeoutMs", GroupHttp, "验证超时（毫秒）", 4000, 100, 120000, "单次 HTTP 验证的超时时间",
                s => s.Http.ProbeTimeoutMs, (s, v) => s.Http.ProbeTimeoutMs = v, "HTTP_PROBE_TIMEOUT_MS"),
            Integer("http.probeCount", GroupHttp, "单候选检测次数", 3, 1, 10,
                "优选最终 HTTP 验证阶段，对每个候选 IP 发起的探测次数",
                s => s.Http.ProbeCount, (s, v) => s.Http.ProbeCount = v),
            Integer("http.minSuccessCount", GroupHttp, "最少成功次数", 2, 1, 10,
                "候选 IP 通过最终 HTTP 验证所需的最少成功次数，不能大于单候选检测次数",
                s => s.Http.MinSuccessCount, (s, v) => s.Http.MinSuccessCount = v),
            Integer("http.probeMinIntervalSec", GroupHttp, "单次探测最小间隔（秒）", 5, 0, 300,
                "同一候选 IP 两次 HTTP 探测之间的最小随机间隔",
                s => s.Http.ProbeMinIntervalSec, (s, v) => s.Http.ProbeMinIntervalSec = v),
            Integer("http.probeMaxIntervalSec", GroupHttp, "单次探测最大间隔（秒）", 8, 0, 300,
                "同一候选 IP 两次 HTTP 探测之间的最大随机间隔，不能小于最小间隔",
                s => s.Http.ProbeMaxIntervalSec, (s, v) => s.Http.ProbeMaxIntervalSec = v),
            Integer("http.candidateMinIntervalSec", GroupHttp, "候选 IP 间最小间隔（秒）", 30, 0, 600,
                "优选阶段测试完一个候选 IP 后，等待测试下一个 IP（含下载测速）的最小随机间隔",
                s => s.Http.CandidateMinIntervalSec, (s, v) => s.Http.CandidateMinIntervalSec = v),
            Integer("http.candidateMaxIntervalSec", GroupHttp, "候选 IP 间最大间隔（秒）", 45, 0, 600,
                "优选阶段测试完一个候选 IP 后，等待测试下一个 IP（含下载测速）的最大随机间隔，不能小于最小间隔",
                s => s.Http.CandidateMaxIntervalSec, (s, v) => s.Http.CandidateMaxIntervalSec = v),
            Integer("http.backoffPauseSec", GroupHttp, "触发退避暂停（秒）", 300, 0, 3600,
                "收到 HTTP 429 或测速超时等触发退避后的暂停时间；0 表示不暂停",
                s => s.Http.BackoffPauseSec, (s, v) => s.Http.BackoffPauseSec = v),
            Integer("http.speedTestMaxMb", GroupHttp, "测速最大下载量（MB）", 4, 1, 100,
                "带宽优先模式下，单次下载 /speedtest 测速最多读取的数据量",
                s => s.Http.SpeedTestMaxMb, (s, v) => s.Http.SpeedTestMaxMb = v),
            Integer("http.speedTestTimeoutMs", GroupHttp, "测速总超时（毫秒）", 10000, 100, 600000, "单次下载测速的总超时时间",
                s => s.Http.SpeedTestTimeoutMs, (s, v) => s.Http.SpeedTestTimeoutMs = v, "HTTP_SPEEDTEST_TIMEOUT_MS"),
            Integer("http.speedTestIdleTimeoutMs", GroupHttp, "测速空闲超时（毫秒）", 3000, 100, 600000, "下载测速时读取数据的空闲超时时间",
                s => s.Http.SpeedTestIdleTimeoutMs, (s, v) => s.Http.SpeedTestIdleTimeoutMs = v, "HTTP_SPEEDTEST_IDLE_TIMEOUT_MS"),

            Integer("revalidation.maxDelayMs", GroupRevalidation, "最大允许 HTTP 延迟（毫秒）", 0, 0, 120000,
                "复检（含首次启动预检和补充检查）HTTP 延迟大于该值时触发优选；0 表示不限制",
                s => s.Revalidation.MaxDelayMs, (s, v) => s.Revalidation.MaxDelayMs = v),
            Number("revalidation.delayMultiplier", GroupRevalidation, "动态阈值基线倍率", 2d, 1d, 20d,
                "动态延迟阈值 = max(动态阈值下限, 基线延迟 × 倍率)，达到该阈值时触发优选；0 表示关闭动态阈值（启用时需 ≥ 1）",
                s => s.Revalidation.DelayMultiplier, (s, v) => s.Revalidation.DelayMultiplier = v, allowZero: true),
            Integer("revalidation.minDelayThresholdMs", GroupRevalidation, "动态阈值下限（毫秒）", 300, 0, 120000,
                "动态延迟阈值的最低下限，避免低延迟基线因轻微抖动触发优选",
                s => s.Revalidation.MinDelayThresholdMs, (s, v) => s.Revalidation.MinDelayThresholdMs = v),
            Integer("revalidation.probeCount", GroupRevalidation, "单 IP 检测次数", 3, 1, 10,
                "复检时每个已分配 IP 发起的 HTTP 检测次数，需全部成功才算通过",
                s => s.Revalidation.ProbeCount, (s, v) => s.Revalidation.ProbeCount = v),
            Integer("revalidation.probeMinIntervalSec", GroupRevalidation, "单次检测最小间隔（秒）", 5, 0, 300,
                "同一 IP 两次复检 HTTP 检测之间的最小随机间隔",
                s => s.Revalidation.ProbeMinIntervalSec, (s, v) => s.Revalidation.ProbeMinIntervalSec = v),
            Integer("revalidation.probeMaxIntervalSec", GroupRevalidation, "单次检测最大间隔（秒）", 8, 0, 300,
                "同一 IP 两次复检 HTTP 检测之间的最大随机间隔，不能小于最小间隔",
                s => s.Revalidation.ProbeMaxIntervalSec, (s, v) => s.Revalidation.ProbeMaxIntervalSec = v),
            Integer("revalidation.ipMinIntervalSec", GroupRevalidation, "IP 间最小间隔（秒）", 30, 0, 600,
                "复检完一个已分配 IP 后，等待复检下一个 IP 的最小随机间隔",
                s => s.Revalidation.IpMinIntervalSec, (s, v) => s.Revalidation.IpMinIntervalSec = v),
            Integer("revalidation.ipMaxIntervalSec", GroupRevalidation, "IP 间最大间隔（秒）", 45, 0, 600,
                "复检完一个已分配 IP 后，等待复检下一个 IP 的最大随机间隔，不能小于最小间隔",
                s => s.Revalidation.IpMaxIntervalSec, (s, v) => s.Revalidation.IpMaxIntervalSec = v),

            Integer("schedule.runMinutes", GroupSchedule, "检测周期（分钟）", 60, 1, 10080, "每轮完成后等待的分钟数，到期后先复检已分配 IP",
                s => s.Schedule.RunMinutes, (s, v) => s.Schedule.RunMinutes = v, "RUN_MINUTES"),
            Boolean("schedule.supplementalHttpCheck", GroupSchedule, "补充 HTTP 检查", "开启后在等待期间定期检查当前最优 IP，连续失败达到设定次数则提前重新优选",
                s => s.Schedule.SupplementalHttpCheck, (s, v) => s.Schedule.SupplementalHttpCheck = v, "ENABLE_SUPPLEMENTAL_HTTP_CHECK"),
            Integer("schedule.supplementalHttpCheckIntervalMinutes", GroupSchedule, "补充检查间隔（分钟）", 5, 1, 1440,
                "开启补充 HTTP 检查后，等待期间每隔多少分钟检查一次 Top1",
                s => s.Schedule.SupplementalHttpCheckIntervalMinutes, (s, v) => s.Schedule.SupplementalHttpCheckIntervalMinutes = v),
            Integer("schedule.supplementalHttpCheckCount", GroupSchedule, "补充检查尝试次数", 3, 1, 10,
                "每次补充 HTTP 检查最多尝试的次数，任意一次成功即通过，全部失败则提前重新优选",
                s => s.Schedule.SupplementalHttpCheckCount, (s, v) => s.Schedule.SupplementalHttpCheckCount = v),
            Boolean("schedule.forceInitialFullSelection", GroupSchedule, "启动时强制全量优选", "跳过首次启动的域名 IP 预检，直接执行全量优选",
                s => s.Schedule.ForceInitialFullSelection, (s, v) => s.Schedule.ForceInitialFullSelection = v, "FORCE_INITIAL_FULL_SELECTION", restartRequired: true),

            Integer("web.port", GroupWeb, "监听端口", 19401, 0, 65535, "0 表示关闭 Web 管理页面（之后只能直接编辑配置文件）；Docker 部署时需与端口映射一致",
                s => s.Web.Port, (s, v) => s.Web.Port = v, "WEB_PORT", restartRequired: true),
            new()
            {
                Key = "web.host", Group = GroupWeb, Label = "监听地址", Type = SettingType.Host, RestartRequired = true,
                Description = "留空自动选择：Docker 下为 0.0.0.0，直接运行时为 127.0.0.1；从其他设备访问时填写 0.0.0.0",
                LegacyKeys = new[] { "WEB_HOST" },
                Get = s => s.Web.Host, Set = (s, v) => s.Web.Host = v
            },
            new()
            {
                Key = "web.username", Group = GroupWeb, Label = "登录用户名", Type = SettingType.Text,
                DefaultValue = "admin", Description = "Web 管理页面的登录用户名",
                LegacyKeys = new[] { "WEB_USERNAME" },
                Get = s => s.Web.Username, Set = (s, v) => s.Web.Username = v
            },
            Secret("web.password", GroupWeb, "登录密码", "留空则无需登录即可访问；暴露到局域网或公网时务必设置",
                s => s.Web.Password, (s, v) => s.Web.Password = v, "WEB_PASSWORD"),
        };

        public static SettingDefinition? Find(string key)
        {
            return All.FirstOrDefault(definition => definition.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        }

        public static string FormatHeaders(IReadOnlyDictionary<string, string>? headers)
        {
            return headers == null
                ? string.Empty
                : string.Join(";", headers.Select(header => $"{header.Key}:{header.Value}"));
        }

        /// <summary>解析已规范化的 "Name:Value;Name2:Value2" 字符串。</summary>
        public static Dictionary<string, string> ParseHeaders(string value)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separatorIndex = item.IndexOf(':');
                if (separatorIndex > 0)
                {
                    headers[item[..separatorIndex].Trim()] = item[(separatorIndex + 1)..].Trim();
                }
            }

            return headers;
        }

        private static SettingDefinition Secret(string key, string group, string label, string description,
            Func<AppSettings, string> get, Action<AppSettings, string> set, string legacyKey)
        {
            return new SettingDefinition
            {
                Key = key, Group = group, Label = label, Type = SettingType.Secret, Description = description,
                LegacyKeys = new[] { legacyKey }, Get = get, Set = set
            };
        }

        private static SettingDefinition Integer(string key, string group, string label, int defaultValue, int min, int max, string description,
            Func<AppSettings, int> get, Action<AppSettings, int> set, string? legacyKey = null, bool restartRequired = false)
        {
            return new SettingDefinition
            {
                Key = key, Group = group, Label = label, Type = SettingType.Integer, DefaultValue = defaultValue.ToString(CultureInfo.InvariantCulture),
                Description = description, Min = min, Max = max, RestartRequired = restartRequired,
                LegacyKeys = legacyKey == null ? Array.Empty<string>() : new[] { legacyKey },
                Get = s => get(s).ToString(CultureInfo.InvariantCulture), Set = (s, v) => set(s, int.Parse(v, CultureInfo.InvariantCulture))
            };
        }

        private static SettingDefinition Number(string key, string group, string label, double defaultValue, double min, double max, string description,
            Func<AppSettings, double> get, Action<AppSettings, double> set, bool allowZero = false, string? legacyKey = null, bool restartRequired = false)
        {
            return new SettingDefinition
            {
                Key = key, Group = group, Label = label, Type = SettingType.Number, DefaultValue = SettingValidation.FormatNumber(defaultValue),
                Description = description, Min = min, Max = max, AllowZero = allowZero, RestartRequired = restartRequired,
                LegacyKeys = legacyKey == null ? Array.Empty<string>() : new[] { legacyKey },
                Get = s => SettingValidation.FormatNumber(get(s)), Set = (s, v) => set(s, double.Parse(v, CultureInfo.InvariantCulture))
            };
        }

        private static SettingDefinition Boolean(string key, string group, string label, string description,
            Func<AppSettings, bool> get, Action<AppSettings, bool> set, string legacyKey, bool restartRequired = false)
        {
            return new SettingDefinition
            {
                Key = key, Group = group, Label = label, Type = SettingType.Boolean, DefaultValue = "false",
                Description = description, RestartRequired = restartRequired, LegacyKeys = new[] { legacyKey },
                Get = s => get(s) ? "true" : "false", Set = (s, v) => set(s, v == "true")
            };
        }
    }

    /// <summary>DNS 账号的一项凭证，对应 <see cref="DnsAccount"/> 中的同名属性。</summary>
    internal sealed class DnsCredentialField
    {
        /// <summary>配置文件与接口中使用的属性名，例如 apiToken。</summary>
        public required string Key { get; init; }
        public required string Label { get; init; }
        public required string Description { get; init; }

        /// <summary>旧版环境变量 / 命令行参数中使用的名称，仅用于一次性迁移。</summary>
        public required string LegacyKey { get; init; }

        public required Func<DnsAccount, string?> Get { get; init; }
        public required Action<DnsAccount, string?> Set { get; init; }
    }

    /// <summary>
    /// 支持的 DNS 服务商。每个服务商可以添加多个 <see cref="DnsAccount"/>，各自维护凭证和域名。
    /// </summary>
    internal sealed class DnsProviderDefinition
    {
        /// <summary>服务商标识，即配置文件中账号的 provider 值。</summary>
        public required string Id { get; init; }
        public required string DisplayName { get; init; }

        /// <summary>获取凭证的说明，显示在添加账号的对话框中。</summary>
        public required string Description { get; init; }

        public required IReadOnlyList<DnsCredentialField> CredentialFields { get; init; }

        /// <summary>旧版按名次拆分的域名变量，下标为名次 - 1，每个名次可有多个别名。</summary>
        public required IReadOnlyList<string[]> LegacyDomainKeys { get; init; }

        /// <summary>第 2 版配置文件中该服务商的固定分节，仅用于迁移。</summary>
        public required Func<DnsSettings, DnsAccount?> GetLegacySection { get; init; }
        public required Action<DnsSettings> ClearLegacySection { get; init; }

        /// <summary>使用凭证完整的账号创建 DNS 记录更新器。</summary>
        public required Func<DnsAccount, IDnsRecordManager> CreateManager { get; init; }

        public IEnumerable<DnsCredentialField> MissingCredentials(DnsAccount account) =>
            CredentialFields.Where(field => string.IsNullOrWhiteSpace(field.Get(account)));

        /// <summary>凭证不完整时返回 null。</summary>
        public IDnsRecordManager? TryCreateManager(DnsAccount account) =>
            MissingCredentials(account).Any() ? null : CreateManager(account);
    }

    internal static class DnsProviders
    {
        public static IReadOnlyList<DnsProviderDefinition> All { get; } = new List<DnsProviderDefinition>
        {
            new()
            {
                Id = "cloudflare",
                DisplayName = "Cloudflare",
                Description = "在 Cloudflare 控制台「我的个人资料 → API 令牌」中创建，需要「区域 · DNS · 编辑」权限。",
                CredentialFields = new[]
                {
                    Credential("apiToken", "API Token", "具有 DNS 编辑权限的 API 令牌", "CLOUDFLARE_KEY",
                        account => account.ApiToken, (account, value) => account.ApiToken = value)
                },
                LegacyDomainKeys = new[]
                {
                    new[] { "CLOUDFLARE_DOMAINS", "DOMAINS" },
                    new[] { "CLOUDFLARE_DOMAINS2", "DOMAINS2" },
                    new[] { "CLOUDFLARE_DOMAINS3", "DOMAINS3" }
                },
                GetLegacySection = dns => dns.Cloudflare,
                ClearLegacySection = dns => dns.Cloudflare = null,
                CreateManager = account => new CloudflareAPIManager(account.ApiToken!)
            },
            new()
            {
                Id = "tencentCloud",
                DisplayName = "腾讯云 DNSPod",
                Description = "在腾讯云控制台「访问管理 → API 密钥管理」中创建，建议使用只授权了 DNSPod 的子用户密钥。",
                CredentialFields = new[]
                {
                    Credential("secretId", "SecretId", "腾讯云 API 密钥的 SecretId", "TENCENTCLOUD_SECRET_ID",
                        account => account.SecretId, (account, value) => account.SecretId = value),
                    Credential("secretKey", "SecretKey", "腾讯云 API 密钥的 SecretKey", "TENCENTCLOUD_SECRET_KEY",
                        account => account.SecretKey, (account, value) => account.SecretKey = value)
                },
                LegacyDomainKeys = new[]
                {
                    new[] { "TENCENTCLOUD_DOMAINS" },
                    new[] { "TENCENTCLOUD_DOMAINS2" },
                    new[] { "TENCENTCLOUD_DOMAINS3" }
                },
                GetLegacySection = dns => dns.TencentCloud,
                ClearLegacySection = dns => dns.TencentCloud = null,
                CreateManager = account => new TencentCloudDnsManager(account.SecretId!, account.SecretKey!)
            },
            new()
            {
                Id = "alibabaCloud",
                DisplayName = "阿里云解析",
                Description = "在阿里云控制台「AccessKey 管理」中创建，建议使用只授权了云解析 DNS 的 RAM 用户。",
                CredentialFields = new[]
                {
                    Credential("accessKeyId", "AccessKey ID", "阿里云 AccessKey ID", "ALIBABACLOUD_ACCESS_KEY_ID",
                        account => account.AccessKeyId, (account, value) => account.AccessKeyId = value),
                    Credential("accessKeySecret", "AccessKey Secret", "阿里云 AccessKey Secret", "ALIBABACLOUD_ACCESS_KEY_SECRET",
                        account => account.AccessKeySecret, (account, value) => account.AccessKeySecret = value)
                },
                LegacyDomainKeys = new[]
                {
                    new[] { "ALIBABACLOUD_DOMAINS" },
                    new[] { "ALIBABACLOUD_DOMAINS2" },
                    new[] { "ALIBABACLOUD_DOMAINS3" }
                },
                GetLegacySection = dns => dns.AlibabaCloud,
                ClearLegacySection = dns => dns.AlibabaCloud = null,
                CreateManager = account => new AlibabaCloudDnsManager(account.AccessKeyId!, account.AccessKeySecret!)
            }
        };

        public static DnsProviderDefinition? Find(string? id)
        {
            return All.FirstOrDefault(provider => provider.Id.Equals(id?.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 需要维护的域名及其名次，按名次、账号、添加顺序排列。
        /// </summary>
        public static List<DnsTarget> GetTargets(AppSettings settings)
        {
            return settings.Dns.Accounts
                .SelectMany((account, accountIndex) => account.Domains
                    .Select((domain, domainIndex) => (account, accountIndex, domain, domainIndex)))
                .Where(item => item.domain.Rank.HasValue)
                .OrderBy(item => item.domain.Rank)
                .ThenBy(item => item.accountIndex)
                .ThenBy(item => item.domainIndex)
                .Select(item => new DnsTarget(item.account.Id, item.domain.Name, item.domain.Rank!.Value))
                .ToList();
        }

        /// <summary>返回同一服务商中第一个未被占用的账号标识，例如 cloudflare-2。</summary>
        public static string NextAccountId(string providerId, ISet<string> usedIds)
        {
            for (var index = 1; ; index++)
            {
                var id = $"{providerId}-{index}";
                if (usedIds.Add(id))
                {
                    return id;
                }
            }
        }

        private static DnsCredentialField Credential(string key, string label, string description, string legacyKey,
            Func<DnsAccount, string?> get, Action<DnsAccount, string?> set)
        {
            return new DnsCredentialField { Key = key, Label = label, Description = description, LegacyKey = legacyKey, Get = get, Set = set };
        }
    }
}
