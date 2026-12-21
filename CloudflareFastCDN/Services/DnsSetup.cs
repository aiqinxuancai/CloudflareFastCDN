using CloudflareFastCDN.Settings;

namespace CloudflareFastCDN.Services
{
    /// <summary>一个 DNS 账号的记录更新器。</summary>
    internal sealed class DnsUpdateProvider
    {
        public DnsUpdateProvider(string accountId, string displayName, IDnsRecordManager manager)
        {
            AccountId = accountId;
            DisplayName = displayName;
            Manager = manager;
        }

        public string AccountId { get; }

        /// <summary>账号名称，用于日志和 DNS 更新记录。</summary>
        public string DisplayName { get; }

        public IDnsRecordManager Manager { get; }
    }

    /// <summary>
    /// 一份可执行的 DNS 配置：需要维护的域名（含名次）以及它们所属账号的更新器。
    /// </summary>
    internal sealed record DnsSetup(IReadOnlyList<DnsUpdateProvider> Providers, IReadOnlyList<DnsTarget> Targets)
    {
        public DnsUpdateProvider GetProvider(DnsTarget target)
        {
            return Providers.First(provider => provider.AccountId == target.AccountId);
        }

        /// <summary>日志中使用的「[账号名称]域名」形式。</summary>
        public string Describe(DnsTarget target)
        {
            return $"[{GetProvider(target).DisplayName}]{target.Domain}";
        }

        public static bool TryCreate(AppSettings settings, out DnsSetup setup, out string error)
        {
            setup = new DnsSetup(Array.Empty<DnsUpdateProvider>(), Array.Empty<DnsTarget>());
            error = string.Empty;

            var accounts = settings.Dns.Accounts;
            var targets = DnsProviders.GetTargets(settings);
            if (targets.Count == 0)
            {
                error = accounts.Count == 0
                    ? "尚未添加 DNS 账号，请在「DNS 解析」页面添加账号和需要更新的域名"
                    : accounts.All(account => account.Domains.Count == 0)
                        ? "DNS 账号中还没有域名，请在「DNS 解析」页面添加需要更新的域名"
                        : "所有域名都已暂停更新，请在「DNS 解析」页面至少为一个域名选择使用的名次";
                return false;
            }

            var providers = new List<DnsUpdateProvider>();
            foreach (var account in accounts.Where(account => targets.Any(target => target.AccountId == account.Id)))
            {
                var provider = DnsProviders.Find(account.Provider);
                if (provider == null)
                {
                    error = $"DNS 账号「{account.Name}」的服务商 {account.Provider} 无效";
                    return false;
                }

                var missing = provider.MissingCredentials(account).Select(field => field.Label).ToList();
                if (missing.Count > 0)
                {
                    error = $"DNS 账号「{account.Name}」（{provider.DisplayName}）缺少 {string.Join("、", missing)}";
                    return false;
                }

                providers.Add(new DnsUpdateProvider(account.Id, account.Name, provider.CreateManager(account)));
            }

            setup = new DnsSetup(providers, targets);
            return true;
        }
    }
}
