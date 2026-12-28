<div align="center">

<img src="docs/images/logo.svg" width="88" height="88" alt="CloudflareFastCDN">

# CloudflareFastCDN

**自动优选 Cloudflare CDN IP，并把最快的节点写入你的 DNS 解析**

支持 Cloudflare · 腾讯云 DNSPod · 阿里云解析 · 自带 Web 管理面板

[![Release](https://img.shields.io/github/v/release/aiqinxuancai/CloudflareFastCDN?style=flat-square&color=2a78d6)](https://github.com/aiqinxuancai/CloudflareFastCDN/releases)
[![Build](https://img.shields.io/github/actions/workflow/status/aiqinxuancai/CloudflareFastCDN/docker-image.yml?style=flat-square&label=build)](https://github.com/aiqinxuancai/CloudflareFastCDN/actions/workflows/docker-image.yml)
[![GHCR](https://img.shields.io/badge/ghcr.io-cloudflarefastcdn-2a78d6?style=flat-square&logo=docker&logoColor=white)](https://github.com/aiqinxuancai/CloudflareFastCDN/pkgs/container/cloudflarefastcdn)
[![.NET](https://img.shields.io/badge/.NET-9.0-512BD4?style=flat-square&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)

[快速开始](#快速开始) · [界面预览](#界面预览) · [DNS 账号与域名](#dns-账号与域名) · [工作原理](#工作原理) · [配置](#配置) · [常见问题](#常见问题)

</div>

<br>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/dashboard-dark.webp">
  <img alt="CloudflareFastCDN 管理面板的运行状态、延迟趋势、优选记录与已分配 IP" src="docs/images/dashboard-light.webp">
</picture>

<p align="center"><sub>管理面板概览（截图使用演示数据，面板会跟随系统切换浅色 / 深色主题）</sub></p>

> 推荐阅读：[试试Cloudflare IP优选！让Cloudflare在国内再也不是减速器！](https://2x.nz/posts/cf-fastip/)

## 功能

- **多轮筛选**：按 `/24` 子网抽样 Cloudflare IPv4 网段，经两轮 ICMP Ping、子网缓存 TCP Ping 和 HTTP 验证选出最快的节点，可选按下载带宽排序
- **任意域名、任意名次**：每个域名直接选择使用 Top1 ~ Top8 中第几名的优选 IP，也可以暂停更新
- **只换坏掉的那个**：定期复检全部已分配 IP，只为延迟异常或失联的名次重新优选，正常的 IP 和基线保持不动
- **多个 DNS 账号**：支持 Cloudflare、腾讯云 DNSPod、阿里云解析，同一服务商可以添加多个账号，各自维护凭证和域名，自动创建或更新 A 记录
- **Web 管理面板**：实时状态、延迟趋势图、每轮优选的完整过程、子网缓存管理、快捷 HTTP 测速与手动指定 Top1 ~ TopN IP、运行日志；DNS 账号与运行参数分页管理；支持浅色 / 深色主题和登录密码
- **一个配置文件**：全部设置保存在 `settings.json`，页面修改即时写回；旧版的环境变量配置会在首次启动时自动迁移
- **开箱即用**：提供 Docker 镜像与 Windows / Linux 原生 AOT 可执行文件

## 界面预览

| 常用操作 | 入口 |
| --- | --- |
| 查看延迟变化 | 在「概览 → HTTP 延迟」切换「已分配 IP」和「优选 Top1」，可按时间筛选或切换为表格 |
| 查看优选进度、排查失败原因 | 点击「概览 → 优选记录」中的任意一轮，在弹窗内切换轮次。「查看全部」可浏览正在进行的任务和最近 200 轮历史 |
| 测速或更换 IP | 在「概览 → 已分配 IP」点击「快捷测速」，或点击某个名次的「更换」直接选中该名次 |
| 管理缓存子网 | 在「设置 → 子网缓存」添加、删除或抽测子网。增删立即生效，调整抽样与淘汰参数后需点击「保存设置」 |
| 查看实时日志 | 打开顶部「运行日志」，可按关键字筛选 |

<table>
  <tr>
    <td colspan="2">
      <picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/selection-detail-dark.webp"><img src="docs/images/selection-detail.webp" alt="优选记录弹窗中的筛选流程、候选 IP 验证结果与 DNS 更新"></picture>
      <p align="center"><b>优选记录</b><br><sub>查看每轮筛选、IP 分配和 DNS 更新结果。正在查看的任务完成后，弹窗会保留在这一轮。</sub></p>
    </td>
  </tr>
  <tr>
    <td width="62%" valign="top">
      <picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/dns-accounts-dark.webp"><img src="docs/images/dns-accounts.webp" alt="DNS 解析：多个 DNS 账号，每个域名直接选择使用的名次"></picture>
      <p align="center"><b>DNS 解析</b><br><sub>按账号管理域名，每个域名直接选择 TopN 或暂停更新</sub></p>
    </td>
    <td width="38%" valign="top">
      <picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/dns-account-dialog-dark.webp"><img src="docs/images/dns-account-dialog.webp" alt="添加 DNS 账号：选择服务商并填写凭证"></picture>
      <p align="center"><b>添加 DNS 账号</b><br><sub>同一服务商可添加多个账号，密钥只写不读</sub></p>
    </td>
  </tr>
  <tr>
    <td colspan="2">
      <picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/logs-dark.webp"><img src="docs/images/logs.webp" alt="运行日志"></picture>
      <p align="center"><b>运行日志</b><br><sub>实时滚动，支持关键字筛选，按成功、警告、失败分色标记</sub></p>
    </td>
  </tr>
</table>

## 快速开始

### Docker Compose（推荐）

```bash
cp .env.example .env
docker compose up -d
```

打开 `http://<主机IP>:19401/`，首次启动会自动进入「DNS 解析」页面：

1. 点击 **添加 DNS 账号**，选择 Cloudflare / 腾讯云 DNSPod / 阿里云解析并填写 API 凭证
2. 在账号中添加域名，并为每个域名选择使用的名次（Top1 使用最快的 IP）
3. 点击 **保存**，程序随即开始优选

> [!IMPORTANT]
> 请同时在「设置 → Web 管理」中设置登录密码。未设置密码时，任何能访问该端口的人都可以查看和修改设置。

默认拉取 `ghcr.io/aiqinxuancai/cloudflarefastcdn:latest`，可在 `.env` 中修改 `IMAGE_TAG` 固定版本；如果 GHCR 软件包为私有，请先执行 `docker login ghcr.io`。

<details>
<summary><b>使用 docker run</b></summary>

```bash
docker run -d \
  --name cloudflare-fast-cdn \
  --restart unless-stopped \
  --cap-add NET_RAW \
  -e TZ=Asia/Shanghai \
  -p 19401:19401 \
  -v cloudflare-fast-cdn-data:/data \
  ghcr.io/aiqinxuancai/cloudflarefastcdn:latest
```

`NET_RAW` 用于 ICMP Ping；配置、历史和缓存都保存在 `/data` 数据卷中。

</details>

<details>
<summary><b>直接运行可执行文件</b></summary>

从 [Releases](https://github.com/aiqinxuancai/CloudflareFastCDN/releases) 下载 `CloudflareFastCDN-win-x64.zip` 或 `CloudflareFastCDN-linux-x64.zip`，解压后运行：

```bash
./CloudflareFastCDN
```

首次运行会在当前目录生成 `settings.json`。管理页面默认只监听 `127.0.0.1`，需要从其他设备访问时，把配置文件中的 `web.host` 改为 `0.0.0.0` 后重启。

</details>

> [!TIP]
> 需要更换访问端口时，只修改端口映射冒号左侧的宿主机端口即可（例如 `-p 8080:19401`），无需改动容器内的监听端口。

## DNS 账号与域名

DNS 配置在管理页面的「DNS 解析」中维护，与其他运行参数分开：

- **DNS 账号**：一个账号对应一个服务商的一套 API 凭证。同一服务商可以添加多个账号（例如个人和公司各一个 Cloudflare 账号），每个账号可以起一个名称，用于在页面和日志中区分
- **域名**：添加在所属的账号中，添加时即可选择名次。每轮优选后，**选择了 TopN 的域名会被更新为第 N 名的 IP**；同一名次可以有多个域名，也可以来自不同账号。选择「暂停更新」的域名保留在列表中，但不会被修改

- 只有包含需要更新域名的账号才必须填写完整凭证
- 可选的最高名次不超过「设置 → 优选参数」中的每轮候选 IP 数，否则高名次永远分配不到 IP
- 修改需要更新的域名、名次或对应账号的凭证会自动安排一次全量优选；只添加暂停更新的域名或修改账号名称不会触发优选

## 工作原理

**一轮优选**从数百个抽样 IP 中逐级筛选，最后按名次写入 DNS：

```mermaid
flowchart LR
    A["Cloudflare IPv4 网段<br/>按 /24 抽样"] --> B["第 1 轮 ICMP<br/>4 次 Ping"]
    B --> C["第 2 轮 ICMP<br/>前 25% · 5 次 Ping"]
    C --> E["HTTP 验证<br/>每个候选 3 次"]
    D["子网缓存<br/>TCP Ping"] --> E
    E --> F{"带宽优先？"}
    F -- 是 --> G["下载测速排序"]
    F -- 否 --> H["按 HTTP 延迟排序"]
    G --> I["第 N 名 IP<br/>→ TopN 的域名"]
    H --> I
```

**运行周期**中只更换出问题的名次，尽量少改动 DNS：

```mermaid
flowchart LR
    S(["启动"]) --> P{"域名当前 IP<br/>预检通过？"}
    P -- 是 --> W["等待检测周期"]
    P -- 否 --> F["全量优选"]
    F --> W
    W --> R["复检全部已分配 IP"]
    R -- 全部正常 --> W
    R -- 有异常或缺失 --> L["局部优选<br/>只换异常名次"]
    L --> W
```

<details>
<summary><b>筛选与复检的细节</b></summary>

- **首次启动预检**：解析所有需要更新的域名的 A 记录，对去重后的每个 IPv4 地址做一次 HTTP 检查，并以检查延迟作为后续复检的初始基线。任一域名解析失败、没有 IPv4 地址、连接失败或延迟大于 `revalidation.maxDelayMs` 时立即全量优选；全部正常时不改写 DNS，直接进入等待周期。启用 `schedule.forceInitialFullSelection` 可让首次启动必定全量优选。
- **两轮 ICMP**：第 1 轮默认 4 次 Ping、0 丢包（`selection.firstRoundPingCount` / `selection.firstRoundMaxPacketLoss`）；第 2 轮默认选取本轮实际抽样数量的前 25%（向上取整，如抽样 400 个时取 100 个，可通过 `selection.secondRoundCandidatePercent` 调整），默认 5 次 Ping、0 丢包（`selection.secondRoundPingCount` / `selection.secondRoundMaxPacketLoss`）。
- **最终候选**：共 `selection.httpCandidateCount` 个，其中 `selection.cachedCandidateCount` 个名额留给子网缓存（从延迟最低的缓存子网中各随机取一个 IP，通过 TCP Ping 即入选），其余取第二轮 ICMP 的靠前结果；缓存通过的 IP 不足时由 ICMP 结果补足。
- **子网缓存**会保存每轮 Top1 所在的 `/24` 子网，默认最多 `10` 个（`selection.maxCachedSubnets`）。在「设置 → 子网缓存」可以手动添加、删除或逐行抽测子网。
  - 缓存按最新实测延迟排序。每次 HTTP 验证和复检都会刷新延迟。抽样名额 ≥ 2 且缓存数大于名额时，保留 1 个名额轮转抽样最久未验证的候补子网。
  - 连续探测失败（TCP Ping / HTTP 验证 / 复检）达到 `selection.subnetEvictThreshold`（默认 `3` 次）会移除该子网。自动子网连续 `selection.subnetMaxIdleRuns` 轮未被选中也会移除，默认 `10` 轮。满额时优先淘汰长期未选中的自动子网。
  - 手动添加的子网固定排在最前，不会因缓存已满或长期未选中被挤出。
- **快捷测速与手动指定 IP** 支持测试单个 IPv4、任意 IPv4 CIDR 网段或从子网缓存随机抽样，结果按 HTTP 延迟升序排列。将测得或手动输入的 IP 应用到指定名次后，程序立即更新该名次的 DNS 记录，并同步基线延迟与复检状态。
- **HTTP 验证**：浏览器导航风格的 `GET` 请求，优先 HTTP/2，只读取响应头；默认每个候选探测 3 次、至少成功 2 次（`http.probeCount` / `http.minSuccessCount`）；收到 `HTTP 403 Forbidden (GET)` 或超时会立即跳过当前节点，收到 `HTTP 429` 或测速超时等会触发退避暂停（默认 300 秒，`http.backoffPauseSec`）。
- **复检**：等待结束后按「复检参数」中的检测次数与间隔复检全部已分配 IP，不会在第一个异常处停止。默认动态延迟阈值为 `max(300ms, 当前基线 × 2)`（可通过 `revalidation.delayMultiplier` / `revalidation.minDelayThresholdMs` 调整，倍率设为 `0` 可关闭动态阈值），也可以通过 `revalidation.maxDelayMs` 设置最大允许 HTTP 延迟上限（大于该值即触发优选）；HTTP 失败、错误码或超时同样视为异常；复检通过且延迟低于基线时会下调基线。
- **局部优选**：只为异常 IP 对应的域名重新优选并更新 DNS，排除当前已分配的 IP；新 IP 不足或 DNS 更新失败时保留原分配，下个周期继续。通过验证的 IP 少于最高名次时，缺少的名次同样在下个周期补齐。
- **补充检查**：启用 `schedule.supplementalHttpCheck` 后，等待期间定期检查一次 Top1（默认每 5 分钟，连续 3 次失败提前优选，可通过 `schedule.supplementalHttpCheckIntervalMinutes` / `schedule.supplementalHttpCheckCount` 调整）。
- **IP 网段列表**：优先读取数据目录中的 `ip.txt`（「启动时更新 IP 段」下载的列表，也可以放入自定义列表），不存在时使用随程序发布的列表。

手动「立即优选」、DNS 配置变更以及强制首次全量优选始终执行全量优选。

</details>

## 配置

全部设置保存在一个本地配置文件中，可以在 Web 页面修改，也可以直接编辑后重启程序（支持 `//` 注释和尾逗号）：

| 运行方式 | 配置文件 | 其他数据文件 |
| --- | --- | --- |
| Docker | `/data/settings.json` | 同在 `/data` 数据卷 |
| 直接运行 | 当前目录下的 `settings.json` | 同在当前目录 |

读取时会逐项校验，格式错误或超出范围的值会在日志中提示并使用默认值；整个文件不是有效 JSON 时会备份为 `settings.json.invalid` 并重新生成。文件包含 DNS 凭证和登录密码，在 Linux 上以 `600` 权限保存。

> [!NOTE]
> **从旧版本升级**：旧版通过环境变量（`.env`）、命令行参数（`--KEY=VALUE`）或只有 `values` 字典的旧版 `settings.json` 配置。升级后首次启动时会把它们**一次性迁移**到新配置文件，优先级与旧版一致：环境变量 > 命令行参数 > 旧版 settings.json。每个服务商的旧版凭证会变成一个 DNS 账号，`*_DOMAINS` / `*_DOMAINS2` / `*_DOMAINS3` 变成该账号中使用 Top1 / Top2 / Top3 的域名，旧版文件备份为 `settings.json.v1.bak`。迁移后环境变量不再生效，启动日志会列出残留的旧变量名，确认无误后即可删除。
>
> 按服务商固定分节（`dns.cloudflare` / `dns.tencentCloud` / `dns.alibabaCloud`）的第 2 版配置文件会在启动时自动转换为 `dns.accounts`，原文件备份为 `settings.json.v2.bak`。

<details>
<summary><b>配置文件示例</b></summary>

```jsonc
{
  "version": 3,
  "dns": {
    "accounts": [
      {
        "id": "cloudflare-1",            // 账号标识，手工添加时可省略，启动时自动编号
        "provider": "cloudflare",        // cloudflare / tencentCloud / alibabaCloud
        "name": "个人账号",
        "apiToken": "your-api-token",
        "domains": [
          { "name": "cdn.example.com", "rank": 1 },
          { "name": "cdn2.example.com", "rank": 2 },
          { "name": "backup.example.com" }   // 省略 rank 表示暂停更新
        ]
      },
      {
        "id": "tencentCloud-1",
        "provider": "tencentCloud",
        "name": "公司 DNSPod",
        "secretId": "your-secret-id",
        "secretKey": "your-secret-key",
        "domains": [ { "name": "www.example.cn", "rank": 1 } ]
      }
      // 阿里云解析账号使用 accessKeyId / accessKeySecret
    ]
  },
  "selection": {
    "maxIps": 400,
    "httpCandidateCount": 10,
    "cachedCandidateCount": 3,
    "maxCachedSubnets": 10,
    "subnetProbePingCount": 2,
    "subnetEvictThreshold": 3,
    "subnetMaxIdleRuns": 10,
    "pingThreads": 8,
    "pingIntervalMs": 150,
    "pingTimeoutMs": 1000,
    "tcpPingPort": 443,
    "firstRoundPingCount": 4,
    "firstRoundMaxPacketLoss": 0,
    "secondRoundCandidatePercent": 25,
    "secondRoundPingCount": 5,
    "secondRoundMaxPacketLoss": 0,
    "bandwidthPriority": false,
    "updateIpList": false
  },
  "http": {
    "probeUrl": "https://www.visa.cn/",
    "probeHeaders": { "X-CDN-Probe-Token": "your_random_token" },
    "probeTimeoutMs": 4000,
    "probeCount": 3,
    "minSuccessCount": 2,
    "probeMinIntervalSec": 5,
    "probeMaxIntervalSec": 8,
    "candidateMinIntervalSec": 30,
    "candidateMaxIntervalSec": 45,
    "backoffPauseSec": 300,
    "speedTestMaxMb": 4,
    "speedTestTimeoutMs": 10000,
    "speedTestIdleTimeoutMs": 3000
  },
  "revalidation": {
    "maxDelayMs": 0,
    "delayMultiplier": 2,
    "minDelayThresholdMs": 300,
    "probeCount": 3,
    "probeMinIntervalSec": 5,
    "probeMaxIntervalSec": 8,
    "ipMinIntervalSec": 30,
    "ipMaxIntervalSec": 45
  },
  "schedule": {
    "runMinutes": 60,
    "supplementalHttpCheck": false,
    "supplementalHttpCheckIntervalMinutes": 5,
    "supplementalHttpCheckCount": 3,
    "forceInitialFullSelection": false
  },
  "web": { "port": 19401, "host": "", "username": "admin", "password": "" }
}
```

</details>

<details>
<summary><b>全部配置项</b></summary>

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `dns.accounts` | 空 | DNS 账号列表，同一服务商可以有多个账号 |
| `dns.accounts[].provider` | — | 服务商：`cloudflare` / `tencentCloud` / `alibabaCloud` |
| `dns.accounts[].id` / `name` | 自动 | 账号标识（字母、数字、`_`、`-`，省略时自动编号）与显示名称（最多 32 个字符，省略时使用服务商名称） |
| `dns.accounts[].apiToken` | 空 | Cloudflare 账号的 API Token（需 DNS 编辑权限） |
| `dns.accounts[].secretId` / `secretKey` | 空 | 腾讯云 DNSPod 账号的 API 凭证 |
| `dns.accounts[].accessKeyId` / `accessKeySecret` | 空 | 阿里云解析账号的 API 凭证 |
| `dns.accounts[].domains` | 空 | 该账号的域名列表；`rank` 为 1 ~ 8 表示使用第几名的 IP 更新，省略表示暂停更新 |
| `selection.maxIps` | `400` | 每轮最多抽样 IP 数 |
| `selection.httpCandidateCount` | `10` | 每轮进入最终 HTTP 验证的 IP 数（1 ~ 30，含子网缓存），不能小于已使用的最高名次；每个候选约需 1 分钟验证 |
| `selection.cachedCandidateCount` | `3` | 每轮从子网缓存中取出验证的 IP 数（0 ~ 30），不能大于 `httpCandidateCount` 和 `maxCachedSubnets`，`0` 表示不从缓存取 IP |
| `selection.maxCachedSubnets` | `10` | 子网缓存最多保存的历史优选 `/24` 子网数（1 ~ 100）；手动添加的子网不会因缓存已满被挤出 |
| `selection.subnetProbePingCount` | `2` | 子网缓存阶段对每个抽样 IP 的 TCP Ping 次数（1 ~ 10） |
| `selection.subnetEvictThreshold` | `3` | 缓存中的子网连续探测失败（TCP Ping / HTTP 验证 / 复检异常）达到此次数后自动移除（1 ~ 20） |
| `selection.subnetMaxIdleRuns` | `10` | 自动缓存的子网连续多少轮优选未被选中后自动移除（0 ~ 100），`0` 表示不限制（手动子网不受影响） |
| `selection.pingThreads` | `8` | Ping 并发线程数 |
| `selection.pingIntervalMs` | `150` | 同一 IP 两次 ICMP Ping 间隔（毫秒） |
| `selection.pingTimeoutMs` | `1000` | 单次 ICMP / TCP Ping 超时（毫秒，100 ~ 10000） |
| `selection.tcpPingPort` | `443` | 子网缓存阶段 TCP Ping 探测的目标端口（1 ~ 65535） |
| `selection.firstRoundPingCount` | `4` | 第 1 轮全量 ICMP Ping 次数（1 ~ 20） |
| `selection.firstRoundMaxPacketLoss` | `0` | 第 1 轮 ICMP Ping 允许的最大丢包次数（须小于 `firstRoundPingCount`） |
| `selection.secondRoundCandidatePercent` | `25` | 第 2 轮 ICMP Ping 选取抽样总数的前百分之多少（1 ~ 100，向上取整） |
| `selection.secondRoundPingCount` | `5` | 第 2 轮 ICMP Ping 次数（1 ~ 20） |
| `selection.secondRoundMaxPacketLoss` | `0` | 第 2 轮 ICMP Ping 允许的最大丢包次数（须小于 `secondRoundPingCount`） |
| `selection.bandwidthPriority` | `false` | 启用带宽优选（下载 `/speedtest` 测速），失败自动回退延迟优选 |
| `selection.updateIpList` | `false` | 启动时更新 Cloudflare 官方 IPv4 网段列表并保存到数据目录（重启后生效） |
| `http.probeUrl` | `https://www.visa.cn/` | HTTP 验证地址，建议使用已开启 Cloudflare 代理（黄云）的自有站点 |
| `http.probeHeaders` | 空 | HTTP 验证和测速请求附加的请求头，页面中每行一个 `Header-Name: Value` |
| `http.probeTimeoutMs` | `4000` | HTTP 验证超时（毫秒） |
| `http.probeCount` | `3` | 优选最终 HTTP 验证阶段，对每个候选 IP 的探测次数（1 ~ 10） |
| `http.minSuccessCount` | `2` | 候选 IP 通过最终 HTTP 验证的最少成功次数（1 ~ 10，不能大于 `probeCount`） |
| `http.probeMinIntervalSec` | `5` | 优选阶段同一候选 IP 两次 HTTP 探测之间的最小随机间隔（秒，0 ~ 300） |
| `http.probeMaxIntervalSec` | `8` | 优选阶段同一候选 IP 两次 HTTP 探测之间的最大随机间隔（秒，0 ~ 300），不能小于最小间隔 |
| `http.candidateMinIntervalSec` | `30` | 优选阶段不同候选 IP（含下载测速）之间的最小随机间隔（秒，0 ~ 600） |
| `http.candidateMaxIntervalSec` | `45` | 优选阶段不同候选 IP（含下载测速）之间的最大随机间隔（秒，0 ~ 600），不能小于最小间隔 |
| `http.backoffPauseSec` | `300` | 触发 HTTP 退避（429、测速超时等）后的暂停时间（秒，0 ~ 3600），`0` 表示不暂停 |
| `http.speedTestMaxMb` | `4` | 带宽优先模式下单次下载测速最大读取数据量（MB，1 ~ 100） |
| `http.speedTestTimeoutMs` | `10000` | 测速总超时（毫秒） |
| `http.speedTestIdleTimeoutMs` | `3000` | 测速读取空闲超时（毫秒） |
| `revalidation.maxDelayMs` | `0` | 复检（含首次预检与补充检查）HTTP 延迟大于该值（毫秒）时触发优选（0 ~ 120000），`0` 表示不限制 |
| `revalidation.delayMultiplier` | `2` | 动态延迟阈值相对基线的倍率（`0` 表示关闭动态阈值，启用时为 `1 ~ 20`） |
| `revalidation.minDelayThresholdMs` | `300` | 动态延迟阈值的最低下限（毫秒，0 ~ 120000） |
| `revalidation.probeCount` | `3` | 复检时每个已分配 IP 的 HTTP 检测次数（1 ~ 10），需全部成功才算通过 |
| `revalidation.probeMinIntervalSec` | `5` | 同一 IP 两次复检 HTTP 检测之间的最小随机间隔（秒，0 ~ 300） |
| `revalidation.probeMaxIntervalSec` | `8` | 同一 IP 两次复检 HTTP 检测之间的最大随机间隔（秒，0 ~ 300），不能小于最小间隔 |
| `revalidation.ipMinIntervalSec` | `30` | 复检不同已分配 IP 之间的最小随机间隔（秒，0 ~ 600） |
| `revalidation.ipMaxIntervalSec` | `45` | 复检不同已分配 IP 之间的最大随机间隔（秒，0 ~ 600），不能小于最小间隔 |
| `schedule.runMinutes` | `60` | 每轮完成后等待的分钟数 |
| `schedule.supplementalHttpCheck` | `false` | 开启后等待期间定期补充验证 Top1，连续失败达到设定次数则提前优选 |
| `schedule.supplementalHttpCheckIntervalMinutes` | `5` | 补充 HTTP 检查间隔（分钟，1 ~ 1440） |
| `schedule.supplementalHttpCheckCount` | `3` | 每次补充 HTTP 检查最多尝试次数（1 ~ 10），全部失败则提前重新优选 |
| `schedule.forceInitialFullSelection` | `false` | 跳过首次域名 IP 预检，直接全量优选（重启后生效） |
| `web.port` | `19401` | 管理页面端口，`0` 表示关闭（之后只能编辑配置文件，缺少有效 DNS 配置时程序直接退出）；重启后生效 |
| `web.host` | 空（自动） | 监听地址，留空时 Docker 下为 `0.0.0.0`、直接运行时为 `127.0.0.1`；重启后生效 |
| `web.username` | `admin` | 登录用户名 |
| `web.password` | 空 | 登录密码，留空则无需登录 |

容器时区仍通过 Docker 环境变量 `TZ` 设置（例如 `Asia/Shanghai`），决定日志时间。日志时间戳格式为 `yyyy-MM-dd HH:mm:ss.fff zzz`。

</details>

<details>
<summary><b>为探测请求放行 Cloudflare 规则</b></summary>

`http.probeHeaders` 可配合 Cloudflare 自定义规则，只放行带有指定请求头的探测请求：

```txt
(http.request.uri.path eq "/cf-health.txt"
 and any(http.request.headers["x-cdn-probe-token"][*] eq "your_random_token"))
```

</details>

<details>
<summary><b>带宽测速</b></summary>

启用 `selection.bandwidthPriority` 后，程序会访问 `http.probeUrl` 同域下的 `/speedtest` 文件测速，单次最多下载 `http.speedTestMaxMb`（默认 4 MB），建议准备一个不小于该大小的静态文件；测速失败时自动回退为延迟优选。

</details>

## 常见问题

<details>
<summary><b>忘记了登录密码怎么办？</b></summary>

编辑配置文件，把 `web.password` 改为 `""` 后重启，即可免密登录并在页面中重新设置。

</details>

<details>
<summary><b>为什么某个名次显示「未分配」？</b></summary>

上一轮通过验证的 IP 数量少于该名次，或该名次的 DNS 更新失败。程序会在下一个周期单独为它补齐，不影响其他名次；也可以在「设置 → 优选参数」中调大每轮候选 IP 数。

</details>

<details>
<summary><b>只想维护部分域名，其余暂时不更新？</b></summary>

在「DNS 解析」中把这些域名的名次改为「暂停更新」即可，域名仍保留在账号中，随时可以重新选择名次。

</details>

<details>
<summary><b>关闭了 Web 管理页面后如何修改设置？</b></summary>

直接编辑配置文件后重启程序。`web.port` 改回非 `0` 的端口即可重新启用管理页面。

</details>

## 免责声明

请仅在你拥有合法管理权限的账号和域名下使用，由此产生的任何后果由使用者自行承担。
