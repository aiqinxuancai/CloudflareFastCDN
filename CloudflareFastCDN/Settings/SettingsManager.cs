using CloudflareFastCDN.Services;
using CloudflareFastCDN.Utils;
using CloudflareFastCDN.Web;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CloudflareFastCDN.Settings
{
    /// <summary>
    /// 统一管理运行设置。全部设置保存在本地配置文件中，Web 页面的修改也写回该文件；
    /// 旧版的环境变量与命令行参数只在首次启动（或检测到旧版配置文件）时迁移一次，之后不再读取。
    /// </summary>
    internal static class SettingsManager
    {
        private const string MigrationLogPrefix = "迁移旧版配置：";

        /// <summary>DNS 账号与域名相关错误在更新结果中使用的键。</summary>
        public const string DnsErrorKey = "dns";

        private static readonly object SyncRoot = new();
        private static AppSettings _current = new();
        private static TaskCompletionSource _changed = NewChangeSignal();
        private static int _version;
        private static int _dnsVersion;

        public static string SettingsFile { get; } = AppPaths.DataFile("settings.json");

        /// <summary>
        /// 当前生效的设置快照。快照不会被原地修改，保存设置时整体替换。
        /// </summary>
        public static AppSettings Current => Volatile.Read(ref _current);

        public static int Version
        {
            get
            {
                lock (SyncRoot)
                {
                    return _version;
                }
            }
        }

        /// <summary>
        /// 需要更新的域名、名次或其服务商凭证发生变化时递增。
        /// </summary>
        public static int DnsVersion
        {
            get
            {
                lock (SyncRoot)
                {
                    return _dnsVersion;
                }
            }
        }

        /// <param name="environment">读取旧版环境变量的方法，仅用于迁移；测试时可替换。</param>
        public static void Initialize(string[] args, bool isDocker, Func<string, string?>? environment = null)
        {
            var arguments = isDocker
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : ParseCommandLineArgs(args);
            var legacySources = new List<LegacySource>
            {
                new("环境变量", environment ?? Environment.GetEnvironmentVariable),
                new("命令行参数", name => arguments.GetValueOrDefault(name))
            };

            AppSettings settings;
            lock (SyncRoot)
            {
                settings = LoadOrMigrate(legacySources);
                Volatile.Write(ref _current, settings);
            }

            AppConfig.WebPort = settings.Web.Port;
            AppConfig.WebHost = string.IsNullOrEmpty(settings.Web.Host)
                ? (isDocker ? "0.0.0.0" : "127.0.0.1")
                : settings.Web.Host;
            PublishDomainGroups(settings);
        }

        /// <summary>
        /// 返回一个在下一次设置保存后完成的任务。
        /// </summary>
        public static Task WaitForChangeAsync()
        {
            lock (SyncRoot)
            {
                return _changed.Task;
            }
        }

        public static List<DnsTarget> GetDnsTargets()
        {
            return DnsProviders.GetTargets(Current);
        }

        public static List<KeyValuePair<string, string>> BuildSummary()
        {
            var settings = Current;
            var summary = new List<KeyValuePair<string, string>>();
            foreach (var definition in SettingDefinitions.All)
            {
                var value = definition.Get(settings);
                var display = definition.Type switch
                {
                    SettingType.Secret => SettingValidation.MaskSecret(value),
                    SettingType.Headers => FormatHeaderNames(settings.Http.ProbeHeaders),
                    SettingType.Host when string.IsNullOrEmpty(value) => "(自动)",
                    _ => value
                };
                summary.Add(new KeyValuePair<string, string>(definition.Key, display));
            }

            for (var index = 0; index < settings.Dns.Accounts.Count; index++)
            {
                var account = settings.Dns.Accounts[index];
                var provider = DnsProviders.Find(account.Provider);
                var parts = new List<string> { $"{provider?.DisplayName ?? account.Provider}「{account.Name}」" };
                parts.AddRange(provider?.CredentialFields.Select(field => $"{field.Key}={SettingValidation.MaskSecret(field.Get(account))}")
                    ?? Enumerable.Empty<string>());
                parts.Add(account.Domains.Count == 0
                    ? "(无域名)"
                    : string.Join(", ", account.Domains.Select(domain => $"{domain.Name}({FormatRank(domain.Rank)})")));
                summary.Add(new KeyValuePair<string, string>($"dns.accounts[{index}]", string.Join(" ", parts)));
            }

            return summary;
        }

        public static SettingsResponse GetSettings()
        {
            var settings = Current;
            var response = new SettingsResponse
            {
                SettingsFile = Path.GetFullPath(SettingsFile),
                MaxRank = SettingDefinitions.MaxRank,
                RankLimit = RankLimit(settings),
                Startup = new List<StartupItem>
                {
                    new() { Key = "当前监听", Value = $"{AppConfig.WebHost}:{AppConfig.WebPort}" },
                    new() { Key = "日志时区", Value = TimestampedConsole.EffectiveTimeZoneId }
                },
                Providers = DnsProviders.All.Select(provider => new DnsProviderInfo
                {
                    Id = provider.Id,
                    Name = provider.DisplayName,
                    Description = provider.Description,
                    Fields = provider.CredentialFields
                        .Select(field => new DnsCredentialItem { Key = field.Key, Label = field.Label, Description = field.Description })
                        .ToList()
                }).ToList()
            };

            foreach (var account in settings.Dns.Accounts)
            {
                var provider = DnsProviders.Find(account.Provider);
                if (provider == null)
                {
                    continue;
                }

                response.Accounts.Add(new DnsAccountItem
                {
                    Id = account.Id,
                    Provider = provider.Id,
                    Name = account.Name,
                    Credentials = provider.CredentialFields.Select(field =>
                    {
                        var value = field.Get(account);
                        var isSet = !string.IsNullOrWhiteSpace(value);
                        return new DnsCredentialItem
                        {
                            Key = field.Key,
                            Label = field.Label,
                            Description = field.Description,
                            IsSet = isSet,
                            Hint = isSet ? SettingValidation.MaskSecret(value) : null
                        };
                    }).ToList(),
                    Domains = account.Domains.Select(domain => new DomainItem { Name = domain.Name, Rank = domain.Rank }).ToList()
                });
            }

            foreach (var group in SettingDefinitions.Groups)
            {
                var settingsGroup = new SettingsGroup
                {
                    Id = group.Id,
                    Name = group.Name,
                    Description = group.Description
                };

                foreach (var definition in SettingDefinitions.All.Where(definition => definition.Group == group.Id))
                {
                    var value = definition.Get(settings);
                    var sensitive = definition.Type is SettingType.Secret or SettingType.Headers;
                    settingsGroup.Items.Add(new SettingItem
                    {
                        Key = definition.Key,
                        Label = definition.Label,
                        Type = FormatType(definition.Type),
                        Description = definition.Description,
                        DefaultValue = sensitive || definition.DefaultValue.Length == 0 ? null : definition.DefaultValue,
                        Min = definition.AllowZero ? 0 : definition.Min,
                        Max = definition.Max,
                        RestartRequired = definition.RestartRequired,
                        Value = sensitive ? null : value,
                        IsSet = !string.IsNullOrWhiteSpace(value),
                        Hint = string.IsNullOrWhiteSpace(value) ? null : definition.Type switch
                        {
                            SettingType.Secret => SettingValidation.MaskSecret(value),
                            SettingType.Headers => FormatHeaderNames(settings.Http.ProbeHeaders),
                            _ => null
                        }
                    });
                }

                response.Groups.Add(settingsGroup);
            }

            return response;
        }

        public static SettingsUpdateResponse Update(SettingsUpdateRequest request)
        {
            var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            lock (SyncRoot)
            {
                var current = _current;
                var next = Clone(current);
                foreach (var (key, rawValue) in request.Values ?? new())
                {
                    var definition = SettingDefinitions.Find(key);
                    if (definition == null)
                    {
                        errors[key] = "未知的设置项";
                        continue;
                    }

                    var error = SettingValidation.TryNormalize(definition, rawValue ?? string.Empty, out var normalized);
                    if (error != null)
                    {
                        errors[definition.Key] = error;
                        continue;
                    }

                    SettingValidation.Apply(definition, next, normalized);
                }

                if (request.Accounts != null)
                {
                    var error = ApplyAccounts(current, next, request.Accounts);
                    if (error != null)
                    {
                        errors[DnsErrorKey] = error;
                    }
                }

                if (errors.Count == 0)
                {
                    ValidateCrossFieldConstraints(next, request.Values?.Keys ?? Enumerable.Empty<string>(), errors);
                }

                if (errors.Count > 0)
                {
                    return new SettingsUpdateResponse { Ok = false, Message = "部分设置无效，未保存任何修改", Errors = errors };
                }

                var changedKeys = SettingDefinitions.All
                    .Where(definition => !string.Equals(definition.Get(current), definition.Get(next), StringComparison.Ordinal))
                    .Select(definition => definition.Key)
                    .ToList();
                if (AccountsFingerprint(current) != AccountsFingerprint(next))
                {
                    changedKeys.Add("DNS 账号与域名");
                }

                if (changedKeys.Count == 0)
                {
                    return new SettingsUpdateResponse { Ok = true, Message = "设置没有变化", Errors = errors };
                }

                try
                {
                    WriteSettingsFile(next);
                }
                catch (Exception ex)
                {
                    return new SettingsUpdateResponse { Ok = false, Message = $"保存配置文件失败：{ex.Message}", Errors = errors };
                }

                var dnsChanged = DnsFingerprint(current, includeNames: false) != DnsFingerprint(next, includeNames: false);
                // 只修改账号名称不需要重新优选，但要让主循环重建 DNS 更新器，日志和更新记录才会使用新名称
                var dnsSetupChanged = dnsChanged || DnsFingerprint(current, includeNames: true) != DnsFingerprint(next, includeNames: true);
                var maxSubnetsShrunk = next.Selection.MaxCachedSubnets < current.Selection.MaxCachedSubnets;
                Volatile.Write(ref _current, next);
                Console.WriteLine($"Web管理页面更新了设置：{string.Join(", ", changedKeys)}");

                _version++;
                if (dnsSetupChanged)
                {
                    _dnsVersion++;
                }

                PublishDomainGroups(next);
                var changed = _changed;
                _changed = NewChangeSignal();
                changed.TrySetResult();

                if (maxSubnetsShrunk)
                {
                    SubnetCache.TrimSharedIfInitialized();
                }

                return new SettingsUpdateResponse
                {
                    Ok = true,
                    Message = "设置已保存",
                    DnsChanged = dnsChanged,
                    Errors = errors
                };
            }
        }

        /// <summary>
        /// 用页面提交的完整账号列表替换 DNS 账号；返回错误信息，成功时返回 null。
        /// 凭证不会返回给页面，因此提交中未包含的凭证沿用同一账号（按 Id 匹配）的已保存值。
        /// </summary>
        private static string? ApplyAccounts(AppSettings current, AppSettings next, IEnumerable<DnsAccountUpdate?> items)
        {
            var accounts = new List<DnsAccount>();
            var submittedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                if (item == null)
                {
                    continue;
                }

                var provider = DnsProviders.Find(item.Provider);
                if (provider == null)
                {
                    return $"未知的 DNS 服务商：{item.Provider}";
                }

                DnsAccount? existing = null;
                if (!string.IsNullOrWhiteSpace(item.Id))
                {
                    if (!submittedIds.Add(item.Id))
                    {
                        return $"重复提交了同一个 DNS 账号：{item.Id}";
                    }

                    // 找不到时（例如已被删除）按新账号处理
                    existing = current.Dns.Accounts.FirstOrDefault(account => account.Id == item.Id);
                    if (existing != null && existing.Provider != provider.Id)
                    {
                        return $"不能修改 DNS 账号「{existing.Name}」的服务商";
                    }
                }

                var nameError = SettingValidation.TryNormalizeAccountName(item.Name, out var name);
                if (nameError != null)
                {
                    return $"DNS 账号名称无效：{nameError}";
                }

                var account = new DnsAccount
                {
                    Id = existing?.Id ?? string.Empty,
                    Provider = provider.Id,
                    Name = name.Length == 0 ? provider.DisplayName : name
                };

                var credentials = item.Credentials == null
                    ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string?>(item.Credentials, StringComparer.OrdinalIgnoreCase);
                foreach (var field in provider.CredentialFields)
                {
                    var value = existing == null ? string.Empty : field.Get(existing) ?? string.Empty;
                    if (credentials.TryGetValue(field.Key, out var submitted) && submitted != null)
                    {
                        value = submitted.Trim();
                        if (value.Contains('\n') || value.Contains('\r'))
                        {
                            return $"「{account.Name}」的 {field.Label} 不能包含换行";
                        }
                    }

                    field.Set(account, value);
                }

                foreach (var domainItem in item.Domains ?? new List<DomainItem>())
                {
                    if (domainItem == null)
                    {
                        continue;
                    }

                    if (!SettingValidation.TryNormalizeDomain(domainItem.Name, out var domain))
                    {
                        return $"「{account.Name}」中的域名格式无效：{domainItem.Name}";
                    }

                    if (domainItem.Rank is < 1 or > SettingDefinitions.MaxRank)
                    {
                        return $"{domain} 的名次超出范围，应为 Top1 ~ Top{SettingDefinitions.MaxRank}";
                    }

                    if (account.Domains.Any(entry => entry.Name == domain))
                    {
                        return $"「{account.Name}」中重复添加了域名 {domain}";
                    }

                    account.Domains.Add(new DomainEntry { Name = domain, Rank = domainItem.Rank });
                }

                accounts.Add(account);
            }

            // 新账号的标识避开当前和已保存的所有标识，删除后再添加的账号不会沿用旧账号的身份
            var usedIds = current.Dns.Accounts.Select(account => account.Id)
                .Concat(accounts.Select(account => account.Id))
                .Where(id => id.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var account in accounts.Where(account => account.Id.Length == 0))
            {
                account.Id = DnsProviders.NextAccountId(account.Provider, usedIds);
            }

            next.Dns.Accounts = accounts;
            return null;
        }

        private static AppSettings LoadOrMigrate(IReadOnlyList<LegacySource> legacySources)
        {
            var path = Path.GetFullPath(SettingsFile);
            Dictionary<string, string>? legacyFileValues = null;
            var persist = true;

            if (File.Exists(SettingsFile))
            {
                string text;
                try
                {
                    text = File.ReadAllText(SettingsFile);
                }
                catch (Exception ex)
                {
                    // 无法读取时不要用迁移结果覆盖用户的文件
                    Console.WriteLine($"读取配置文件 {path} 失败，本次运行使用默认设置：{ex.Message}");
                    var defaults = new AppSettings();
                    Sanitize(defaults);
                    return defaults;
                }

                try
                {
                    legacyFileValues = TryReadLegacyFile(text);
                    if (legacyFileValues == null)
                    {
                        var settings = JsonSerializer.Deserialize(text, SettingsJsonContext.Default.AppSettings) ?? new AppSettings();
                        var migratedDns = LegacySettingsMigration.MigrateDnsSections(settings);
                        foreach (var warning in Sanitize(settings))
                        {
                            Console.WriteLine(warning);
                        }

                        ReportIgnoredLegacySources(legacySources, path);
                        if (migratedDns != null)
                        {
                            PersistDnsSectionMigration(settings, path, migratedDns);
                        }

                        return settings;
                    }

                    Console.WriteLine($"检测到旧版配置文件 {path}，开始迁移为新格式");
                    if (BackupSettingsFile(".v1.bak") is { } backup)
                    {
                        Console.WriteLine($"旧版配置文件已备份为 {backup}");
                    }
                    else
                    {
                        persist = false;
                    }
                }
                catch (JsonException ex)
                {
                    legacyFileValues = null;
                    if (BackupSettingsFile(".invalid") is { } backup)
                    {
                        Console.WriteLine($"配置文件 {path} 不是有效的 JSON（{ex.Message}），已备份为 {backup} 并重新生成");
                    }
                    else
                    {
                        Console.WriteLine($"配置文件 {path} 不是有效的 JSON（{ex.Message}），且备份失败；本次运行使用默认设置，不会覆盖该文件");
                        persist = false;
                    }
                }
            }

            var migrated = new AppSettings();
            var sources = new List<LegacySource>(legacySources);
            if (legacyFileValues != null)
            {
                var values = legacyFileValues;
                sources.Add(new LegacySource("旧版配置文件", name => values.GetValueOrDefault(name)));
            }
#if DEBUG
            sources.Add(new LegacySource("调试文件", name => name switch
            {
                "CLOUDFLARE_KEY" => ReadDebugFile("CLOUDFLARE_KEY.txt"),
                "CLOUDFLARE_DOMAINS" => ReadDebugFile("DOMAINS.txt"),
                _ => null
            }));
#endif

            var result = LegacySettingsMigration.Apply(migrated, sources);
            foreach (var warning in result.Warnings)
            {
                Console.WriteLine(MigrationLogPrefix + warning);
            }

            Sanitize(migrated);
            if (!persist)
            {
                return migrated;
            }

            try
            {
                WriteSettingsFile(migrated);
                Console.WriteLine(result.Migrated.Count > 0
                    ? $"已将{result.Migrated.Count}项旧版配置迁移到配置文件 {path}：{string.Join(", ", result.Migrated)}；之后以配置文件为准，环境变量和命令行参数不再生效"
                    : $"已创建配置文件 {path}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"写入配置文件 {path} 失败，本次运行使用迁移后的设置，下次启动会重新迁移：{ex.Message}");
            }

            return migrated;
        }

        /// <summary>
        /// 第 2 版配置文件按服务商固定分节保存 DNS 配置；转换为 DNS 账号后备份原文件并写入新格式，
        /// 之后账号标识保持稳定。备份失败时只在本次运行中使用转换结果，不覆盖原文件。
        /// </summary>
        private static void PersistDnsSectionMigration(AppSettings settings, string path, List<string> migrated)
        {
            if (BackupSettingsFile(".v2.bak") is not { } backup)
            {
                Console.WriteLine("旧版 DNS 配置已在本次运行中转换为 DNS 账号，但备份原配置文件失败，未改写配置文件");
                return;
            }

            try
            {
                WriteSettingsFile(settings);
                Console.WriteLine(migrated.Count > 0
                    ? $"已将配置文件中按服务商分节的 DNS 配置迁移为 DNS 账号：{string.Join("、", migrated)}；原文件已备份为 {backup}"
                    : $"已将配置文件 {path} 升级为新格式，原文件已备份为 {backup}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"写入配置文件 {path} 失败，本次运行使用转换后的 DNS 账号，下次启动会重新迁移：{ex.Message}");
            }
        }

        /// <summary>
        /// 旧版配置文件的格式为 {"values": {"KEY": "VALUE"}}，没有 version 字段；不是旧版格式时返回 null。
        /// </summary>
        private static Dictionary<string, string>? TryReadLegacyFile(string text)
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("根节点必须是对象");
            }

            JsonElement? values = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("version", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (property.Name.Equals("values", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Object)
                {
                    values = property.Value;
                }
            }

            if (values == null)
            {
                return null;
            }

            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in values.Value.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    result[property.Name] = property.Value.GetString() ?? string.Empty;
                }
            }

            return result;
        }

        private static void ReportIgnoredLegacySources(IEnumerable<LegacySource> sources, string path)
        {
            foreach (var source in sources)
            {
                var names = LegacySettingsMigration.AllLegacyKeys
                    .Where(name => !string.IsNullOrWhiteSpace(source.Lookup(name)))
                    .ToList();
                if (names.Count > 0)
                {
                    Console.WriteLine($"{source.Name}中仍设置了旧版配置 {string.Join(", ", names)}，这些值已不再生效（设置以 {path} 为准），可以删除");
                }
            }
        }

        /// <summary>
        /// 补全缺失的分组并把无效值恢复为默认值，返回需要提示的警告。手工编辑的配置文件可能包含任意内容。
        /// </summary>
        internal static List<string> Sanitize(AppSettings settings)
        {
            var warnings = new List<string>();
            settings.Version = AppSettings.CurrentVersion;
            settings.Dns ??= new DnsSettings();
            settings.Dns.Accounts ??= new List<DnsAccount>();
            settings.Selection ??= new SelectionSettings();
            settings.Http ??= new HttpSettings();
            settings.Http.ProbeHeaders ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            settings.Revalidation ??= new RevalidationSettings();
            settings.Schedule ??= new ScheduleSettings();
            settings.Web ??= new WebSettings();

            foreach (var definition in SettingDefinitions.All)
            {
                var error = SettingValidation.TryNormalize(definition, definition.Get(settings) ?? string.Empty, out var normalized);
                if (error != null)
                {
                    warnings.Add($"配置文件中 {definition.Key} 的值无效（{error}），本次运行使用默认值");
                    normalized = string.Empty;
                }

                SettingValidation.Apply(definition, settings, normalized);
            }

            SanitizeAccounts(settings.Dns, warnings);

            var selection = settings.Selection;
            if (selection.CachedCandidateCount > selection.HttpCandidateCount)
            {
                warnings.Add($"配置文件中 selection.cachedCandidateCount（{selection.CachedCandidateCount}）大于 selection.httpCandidateCount（{selection.HttpCandidateCount}），本次运行按 {selection.HttpCandidateCount} 处理");
                selection.CachedCandidateCount = selection.HttpCandidateCount;
            }

            if (selection.CachedCandidateCount > selection.MaxCachedSubnets)
            {
                warnings.Add($"配置文件中 selection.cachedCandidateCount（{selection.CachedCandidateCount}）大于 selection.maxCachedSubnets（{selection.MaxCachedSubnets}），本次运行按 {selection.MaxCachedSubnets} 处理");
                selection.CachedCandidateCount = selection.MaxCachedSubnets;
            }

            if (selection.FirstRoundMaxPacketLoss >= selection.FirstRoundPingCount)
            {
                var clamped = selection.FirstRoundPingCount - 1;
                warnings.Add($"配置文件中 selection.firstRoundMaxPacketLoss（{selection.FirstRoundMaxPacketLoss}）必须小于 selection.firstRoundPingCount（{selection.FirstRoundPingCount}），本次运行按 {clamped} 处理");
                selection.FirstRoundMaxPacketLoss = clamped;
            }

            if (selection.SecondRoundMaxPacketLoss >= selection.SecondRoundPingCount)
            {
                var clamped = selection.SecondRoundPingCount - 1;
                warnings.Add($"配置文件中 selection.secondRoundMaxPacketLoss（{selection.SecondRoundMaxPacketLoss}）必须小于 selection.secondRoundPingCount（{selection.SecondRoundPingCount}），本次运行按 {clamped} 处理");
                selection.SecondRoundMaxPacketLoss = clamped;
            }

            var highestRank = HighestRank(settings);
            if (highestRank > selection.HttpCandidateCount)
            {
                warnings.Add($"有域名使用了 Top{highestRank}，但每轮候选 IP 数只有 {selection.HttpCandidateCount}，超出的名次可能分配不到 IP");
            }

            var http = settings.Http;
            if (http.MinSuccessCount > http.ProbeCount)
            {
                warnings.Add($"配置文件中 http.minSuccessCount（{http.MinSuccessCount}）大于 http.probeCount（{http.ProbeCount}），本次运行按 {http.ProbeCount} 处理");
                http.MinSuccessCount = http.ProbeCount;
            }

            if (http.ProbeMinIntervalSec > http.ProbeMaxIntervalSec)
            {
                warnings.Add($"配置文件中 http.probeMinIntervalSec（{http.ProbeMinIntervalSec}）大于 http.probeMaxIntervalSec（{http.ProbeMaxIntervalSec}），本次运行按最大间隔 {http.ProbeMinIntervalSec} 秒处理");
                http.ProbeMaxIntervalSec = http.ProbeMinIntervalSec;
            }

            if (http.CandidateMinIntervalSec > http.CandidateMaxIntervalSec)
            {
                warnings.Add($"配置文件中 http.candidateMinIntervalSec（{http.CandidateMinIntervalSec}）大于 http.candidateMaxIntervalSec（{http.CandidateMaxIntervalSec}），本次运行按最大间隔 {http.CandidateMinIntervalSec} 秒处理");
                http.CandidateMaxIntervalSec = http.CandidateMinIntervalSec;
            }

            var revalidation = settings.Revalidation;
            if (revalidation.ProbeMinIntervalSec > revalidation.ProbeMaxIntervalSec)
            {
                warnings.Add($"配置文件中 revalidation.probeMinIntervalSec（{revalidation.ProbeMinIntervalSec}）大于 revalidation.probeMaxIntervalSec（{revalidation.ProbeMaxIntervalSec}），本次运行按最大间隔 {revalidation.ProbeMinIntervalSec} 秒处理");
                revalidation.ProbeMaxIntervalSec = revalidation.ProbeMinIntervalSec;
            }

            if (revalidation.IpMinIntervalSec > revalidation.IpMaxIntervalSec)
            {
                warnings.Add($"配置文件中 revalidation.ipMinIntervalSec（{revalidation.IpMinIntervalSec}）大于 revalidation.ipMaxIntervalSec（{revalidation.IpMaxIntervalSec}），本次运行按最大间隔 {revalidation.IpMinIntervalSec} 秒处理");
                revalidation.IpMaxIntervalSec = revalidation.IpMinIntervalSec;
            }

            return warnings;
        }

        /// <summary>
        /// 规范化 DNS 账号：忽略未知服务商，补全名称和缺失或重复的标识，只保留该服务商的凭证字段，并校验域名。
        /// 缺失的标识按服务商顺序编号，同一份文件每次读取得到相同的结果。
        /// </summary>
        private static void SanitizeAccounts(DnsSettings dns, List<string> warnings)
        {
            // 迁移之外的途径（例如手工在新格式文件中保留了旧分节）也不应写回旧分节
            foreach (var provider in DnsProviders.All)
            {
                if (provider.GetLegacySection(dns) != null)
                {
                    warnings.Add($"配置文件中的 dns.{provider.Id} 是旧版格式，已忽略；请改用 dns.accounts");
                    provider.ClearLegacySection(dns);
                }
            }

            var accounts = new List<DnsAccount>();
            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            var needsId = new List<DnsAccount>();
            foreach (var raw in dns.Accounts)
            {
                if (raw == null)
                {
                    continue;
                }

                var provider = DnsProviders.Find(raw.Provider);
                if (provider == null)
                {
                    warnings.Add($"配置文件中 DNS 账号「{raw.Name}」的服务商 {raw.Provider} 无效（可选 {string.Join(" / ", DnsProviders.All.Select(item => item.Id))}），已忽略该账号");
                    continue;
                }

                if (SettingValidation.TryNormalizeAccountName(raw.Name, out var name) is { } nameError)
                {
                    warnings.Add($"配置文件中 DNS 账号「{raw.Name}」的名称无效（{nameError}），已使用服务商名称");
                    name = string.Empty;
                }

                var account = new DnsAccount { Provider = provider.Id, Name = name.Length == 0 ? provider.DisplayName : name };
                var id = (raw.Id ?? string.Empty).Trim();
                if (SettingValidation.IsValidAccountId(id) && usedIds.Add(id))
                {
                    account.Id = id;
                }
                else
                {
                    if (id.Length > 0)
                    {
                        warnings.Add($"配置文件中 DNS 账号「{account.Name}」的 id {id} 无效或重复，已重新分配");
                    }

                    needsId.Add(account);
                }

                foreach (var field in provider.CredentialFields)
                {
                    field.Set(account, (field.Get(raw) ?? string.Empty).Trim());
                }

                foreach (var entry in raw.Domains ?? new List<DomainEntry>())
                {
                    if (entry == null)
                    {
                        continue;
                    }

                    if (!SettingValidation.TryNormalizeDomain(entry.Name, out var domain))
                    {
                        warnings.Add($"配置文件中「{account.Name}」的域名格式无效，已忽略：{entry.Name}");
                        continue;
                    }

                    if (account.Domains.Any(existing => existing.Name == domain))
                    {
                        warnings.Add($"配置文件中「{account.Name}」重复配置了域名 {domain}，已忽略重复项");
                        continue;
                    }

                    var rank = entry.Rank;
                    if (rank is < 1 or > SettingDefinitions.MaxRank)
                    {
                        warnings.Add($"配置文件中 {domain} 的名次 {rank} 超出范围（1 ~ {SettingDefinitions.MaxRank}），已暂停更新该域名");
                        rank = null;
                    }

                    account.Domains.Add(new DomainEntry { Name = domain, Rank = rank });
                }

                accounts.Add(account);
            }

            foreach (var account in needsId)
            {
                account.Id = DnsProviders.NextAccountId(account.Provider, usedIds);
            }

            dns.Accounts = accounts;
        }

        /// <summary>
        /// 检查相互关联的设置（候选数/缓存数/名次、丢包上限、最少成功次数、最小/最大间隔）。
        /// 错误挂在本次修改的设置项上，便于页面定位。
        /// </summary>
        private static void ValidateCrossFieldConstraints(AppSettings settings, IEnumerable<string> changedKeys, Dictionary<string, string> errors)
        {
            var changed = changedKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);

            var selection = settings.Selection;
            if (selection.CachedCandidateCount > selection.HttpCandidateCount)
            {
                errors.TryAdd(PickErrorKey(changed, "selection.cachedCandidateCount", "selection.httpCandidateCount"),
                    $"子网缓存每轮抽取 IP 数（{selection.CachedCandidateCount}）不能大于每轮候选 IP 数（{selection.HttpCandidateCount}）");
            }

            if (selection.CachedCandidateCount > selection.MaxCachedSubnets)
            {
                errors.TryAdd(PickErrorKey(changed, "selection.cachedCandidateCount", "selection.maxCachedSubnets"),
                    $"子网缓存每轮抽取 IP 数（{selection.CachedCandidateCount}）不能大于子网缓存上限（{selection.MaxCachedSubnets}）");
            }

            var highestRank = HighestRank(settings);
            if (highestRank > selection.HttpCandidateCount)
            {
                if (changed.Contains("selection.httpCandidateCount"))
                {
                    errors.TryAdd("selection.httpCandidateCount", $"DNS 解析中已有域名使用 Top{highestRank}，每轮候选 IP 数不能小于 {highestRank}");
                }
                else
                {
                    errors.TryAdd(DnsErrorKey, $"Top{highestRank} 超过了每轮候选 IP 数（{selection.HttpCandidateCount}），请先在「设置 → 优选参数」中调大每轮候选 IP 数");
                }
            }

            if (selection.FirstRoundMaxPacketLoss >= selection.FirstRoundPingCount)
            {
                errors.TryAdd(PickErrorKey(changed, "selection.firstRoundMaxPacketLoss", "selection.firstRoundPingCount"),
                    $"第 1 轮最大允许丢包（{selection.FirstRoundMaxPacketLoss}）必须小于第 1 轮 Ping 次数（{selection.FirstRoundPingCount}）");
            }

            if (selection.SecondRoundMaxPacketLoss >= selection.SecondRoundPingCount)
            {
                errors.TryAdd(PickErrorKey(changed, "selection.secondRoundMaxPacketLoss", "selection.secondRoundPingCount"),
                    $"第 2 轮最大允许丢包（{selection.SecondRoundMaxPacketLoss}）必须小于第 2 轮 Ping 次数（{selection.SecondRoundPingCount}）");
            }

            var http = settings.Http;
            if (http.MinSuccessCount > http.ProbeCount)
            {
                errors.TryAdd(PickErrorKey(changed, "http.minSuccessCount", "http.probeCount"),
                    $"最少成功次数（{http.MinSuccessCount}）不能大于单候选检测次数（{http.ProbeCount}）");
            }

            if (http.ProbeMinIntervalSec > http.ProbeMaxIntervalSec)
            {
                errors.TryAdd(PickErrorKey(changed, "http.probeMaxIntervalSec", "http.probeMinIntervalSec"),
                    $"单次探测最小间隔（{http.ProbeMinIntervalSec} 秒）不能大于最大间隔（{http.ProbeMaxIntervalSec} 秒）");
            }

            if (http.CandidateMinIntervalSec > http.CandidateMaxIntervalSec)
            {
                errors.TryAdd(PickErrorKey(changed, "http.candidateMaxIntervalSec", "http.candidateMinIntervalSec"),
                    $"候选 IP 间最小间隔（{http.CandidateMinIntervalSec} 秒）不能大于最大间隔（{http.CandidateMaxIntervalSec} 秒）");
            }

            var revalidation = settings.Revalidation;
            if (revalidation.ProbeMinIntervalSec > revalidation.ProbeMaxIntervalSec)
            {
                errors.TryAdd(PickErrorKey(changed, "revalidation.probeMaxIntervalSec", "revalidation.probeMinIntervalSec"),
                    $"单次检测最小间隔（{revalidation.ProbeMinIntervalSec} 秒）不能大于最大间隔（{revalidation.ProbeMaxIntervalSec} 秒）");
            }

            if (revalidation.IpMinIntervalSec > revalidation.IpMaxIntervalSec)
            {
                errors.TryAdd(PickErrorKey(changed, "revalidation.ipMaxIntervalSec", "revalidation.ipMinIntervalSec"),
                    $"IP 间最小间隔（{revalidation.IpMinIntervalSec} 秒）不能大于最大间隔（{revalidation.IpMaxIntervalSec} 秒）");
            }
        }

        private static string PickErrorKey(HashSet<string> changed, string preferredKey, string fallbackKey)
        {
            return changed.Contains(preferredKey) || !changed.Contains(fallbackKey) ? preferredKey : fallbackKey;
        }

        private static int HighestRank(AppSettings settings)
        {
            return DnsProviders.GetTargets(settings).Select(target => target.Rank).DefaultIfEmpty(0).Max();
        }

        private static int RankLimit(AppSettings settings)
        {
            return Math.Min(SettingDefinitions.MaxRank, settings.Selection.HttpCandidateCount);
        }

        private static string FormatRank(int? rank)
        {
            return rank.HasValue ? $"Top{rank}" : "暂停更新";
        }

        /// <summary>
        /// 需要更新的域名、名次及其所属账号的凭证（可选包含账号名称）；
        /// 只添加暂停更新的域名或没有需要更新域名的账号不会触发重新优选。
        /// </summary>
        private static string DnsFingerprint(AppSettings settings, bool includeNames)
        {
            var targets = DnsProviders.GetTargets(settings);
            var parts = new List<string>();
            foreach (var account in settings.Dns.Accounts.Where(account => targets.Any(target => target.AccountId == account.Id)))
            {
                parts.Add($"{account.Id}/{account.Provider}");
                if (includeNames)
                {
                    parts.Add(account.Name);
                }

                parts.AddRange(DnsProviders.Find(account.Provider)?.CredentialFields.Select(field => field.Get(account) ?? string.Empty)
                    ?? Enumerable.Empty<string>());
            }

            parts.AddRange(targets.Select(target => $"{target.AccountId}/{target.Domain}/{target.Rank}").Order(StringComparer.Ordinal));
            return string.Join('\u0001', parts);
        }

        private static string AccountsFingerprint(AppSettings settings)
        {
            return JsonSerializer.Serialize(settings.Dns, SettingsJsonContext.Default.DnsSettings);
        }

        private static void PublishDomainGroups(AppSettings settings)
        {
            var accounts = settings.Dns.Accounts.ToDictionary(account => account.Id, StringComparer.Ordinal);
            DashboardState.SetDomainGroups(DnsProviders.GetTargets(settings)
                .GroupBy(target => (target.Rank, target.AccountId))
                .Select(group =>
                {
                    var account = accounts[group.Key.AccountId];
                    return new DomainGroupInfo
                    {
                        Rank = group.Key.Rank,
                        Provider = account.Name,
                        ProviderType = DnsProviders.Find(account.Provider)?.DisplayName ?? account.Provider,
                        Domains = group.Select(target => target.Domain).ToList()
                    };
                })
                .ToList());
        }

        private static AppSettings Clone(AppSettings settings)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(settings, SettingsJsonContext.Default.AppSettings);
            return JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)!;
        }

        private static void WriteSettingsFile(AppSettings settings)
        {
            var dir = Path.GetDirectoryName(SettingsFile);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempFile = SettingsFile + ".tmp";
            File.WriteAllBytes(tempFile, SerializeSettingsFile(settings));
            if (!OperatingSystem.IsWindows())
            {
                // 文件中包含 DNS 凭证和登录密码
                File.SetUnixFileMode(tempFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(tempFile, SettingsFile, overwrite: true);
        }

        /// <summary>
        /// 配置文件供用户手工编辑，中文账号名称等非 ASCII 字符按原样写入，而不是转义为 \uXXXX。
        /// </summary>
        private static byte[] SerializeSettingsFile(AppSettings settings)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Indented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }))
            {
                JsonSerializer.Serialize(writer, settings, SettingsJsonContext.Default.AppSettings);
            }

            return buffer.ToArray();
        }

        private static string? BackupSettingsFile(string suffix)
        {
            try
            {
                var backup = SettingsFile + suffix;
                File.Copy(SettingsFile, backup, overwrite: true);
                return Path.GetFullPath(backup);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"备份配置文件失败：{ex.Message}");
                return null;
            }
        }

#if DEBUG
        private static string? ReadDebugFile(string path)
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
#endif

        private static Dictionary<string, string> ParseCommandLineArgs(string[] args)
        {
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var arg in args)
            {
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                {
                    continue;
                }

                var splitArg = arg[2..].Split('=', 2);
                if (splitArg.Length == 2)
                {
                    parameters[splitArg[0]] = splitArg[1];
                }
            }

            return parameters;
        }

        private static string FormatHeaderNames(IReadOnlyDictionary<string, string> headers)
        {
            return headers.Count == 0
                ? "(empty)"
                : string.Join(",", headers.Keys);
        }

        private static string FormatType(SettingType type)
        {
            return type switch
            {
                SettingType.Secret => "secret",
                SettingType.Integer => "integer",
                SettingType.Number => "number",
                SettingType.Boolean => "boolean",
                SettingType.Url => "url",
                SettingType.Headers => "headers",
                _ => "text"
            };
        }

        private static TaskCompletionSource NewChangeSignal()
        {
            return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
