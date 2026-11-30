using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace CloudflareFastCDN.Utils
{
    public class Httping
    {
        private const string DefaultProbeUrl = "https://www.visa.cn/";
        private static readonly string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";

        public async Task<(int success, TimeSpan totalDelay, string error)> Ping(IPAddress ip, int pingCount = 3, TimeSpan? minInterval = null, TimeSpan? maxInterval = null)
        {
            var result = await PingWithOutcome(ip, pingCount, minInterval, maxInterval);
            return (result.success, result.totalDelay, result.error);
        }

        internal async Task<(int success, TimeSpan totalDelay, string error, bool skipNode)> PingWithOutcome(IPAddress ip, int pingCount = 3, TimeSpan? minInterval = null, TimeSpan? maxInterval = null)
        {
            var probeTimeout = TimeSpan.FromMilliseconds(AppConfig.HttpProbeTimeoutMs);
            using var client = CreateClient(ip, probeTimeout);

            int success = 0;
            TimeSpan totalDelay = TimeSpan.Zero;
            string lastError = string.Empty;

            for (int i = 0; i < pingCount; i++)
            {
                var pingResult = await SendProbeAsync(client, probeTimeout);
                if (pingResult.success)
                {
                    success++;
                    totalDelay += pingResult.delay;
                }
                else
                {
                    lastError = pingResult.error;
                }

                if (pingResult.skipNode)
                {
                    return (success, totalDelay, lastError, true);
                }

                if (pingResult.shouldBackoff)
                {
                    await PauseAfterBackoffAsync(pingResult.error);
                }
                else if (i < pingCount - 1)
                {
                    var delay = GetRandomDelay(minInterval, maxInterval);
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay);
                    }
                }
            }

            return (success, totalDelay, lastError, false);
        }

        public async Task<(bool success, TimeSpan delay, string error)> SinglePing(IPAddress ip, bool pauseAfterBackoff = true, CancellationToken cancellationToken = default)
        {
            var probeTimeout = TimeSpan.FromMilliseconds(AppConfig.HttpProbeTimeoutMs);
            using var client = CreateClient(ip, probeTimeout);
            var pingResult = await SendProbeAsync(client, probeTimeout, cancellationToken);
            if (pauseAfterBackoff && pingResult.shouldBackoff)
            {
                await PauseAfterBackoffAsync(pingResult.error);
            }

            return (pingResult.success, pingResult.delay, pingResult.error);
        }

        public async Task<(bool success, bool missing, double mbps, long bytesRead, TimeSpan duration, string error)> SpeedTest(IPAddress ip, int? maxBytes = null)
        {
            var targetBytes = maxBytes ?? AppConfig.HttpSpeedTestMaxMb * 1024 * 1024;
            var speedTestTimeout = TimeSpan.FromMilliseconds(AppConfig.HttpSpeedTestTimeoutMs);
            var speedTestIdleTimeout = TimeSpan.FromMilliseconds(AppConfig.HttpSpeedTestIdleTimeoutMs);
            using var client = CreateClient(ip, speedTestTimeout);
            var speedResult = await DownloadSpeedTestAsync(client, targetBytes, speedTestTimeout, speedTestIdleTimeout);
            if (speedResult.shouldBackoff)
            {
                await PauseAfterBackoffAsync(speedResult.error);
            }

            return (speedResult.success, speedResult.missing, speedResult.mbps, speedResult.bytesRead, speedResult.duration, speedResult.error);
        }

        private static HttpClient CreateClient(IPAddress ip, TimeSpan timeout)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = timeout,
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            };

            var client = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7");
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip");
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("deflate");
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("br");
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("zstd");
            client.DefaultRequestHeaders.ConnectionClose = false;
            client.DefaultRequestHeaders.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Site", "none");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-User", "?1");
            client.DefaultRequestHeaders.TryAddWithoutValidation("sec-ch-ua", "\"Google Chrome\";v=\"141\", \"Chromium\";v=\"141\", \"Not_A Brand\";v=\"24\"");
            client.DefaultRequestHeaders.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
            client.DefaultRequestHeaders.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Priority", "u=0, i");

            foreach (var header in AppConfig.HttpProbeHeaders)
            {
                client.DefaultRequestHeaders.Remove(header.Key);
                client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
            }

            return client;
        }

        private static async Task<(bool success, TimeSpan delay, string error, bool shouldBackoff, bool skipNode)> SendProbeAsync(HttpClient client, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var getResult = await SendAsync(client, HttpMethod.Get, timeout, cancellationToken);
            return (getResult.success, getResult.delay, getResult.error, getResult.shouldBackoff, getResult.skipNode);
        }

        private static async Task<(bool success, TimeSpan delay, HttpStatusCode statusCode, string error, bool shouldBackoff, bool skipNode)> SendAsync(HttpClient client, HttpMethod method, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            using var request = new HttpRequestMessage(method, GetProbeUri());
            var stopwatch = Stopwatch.StartNew();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                stopwatch.Stop();

                if (IsValidStatusCode(response.StatusCode))
                {
                    return (true, stopwatch.Elapsed, response.StatusCode, string.Empty, false, false);
                }

                var error = $"HTTP {(int)response.StatusCode} {response.StatusCode} ({method.Method})";
                Debug.WriteLine($"HTTP probe failed, {error}");
                var skipNode = response.StatusCode == HttpStatusCode.Forbidden;
                return (false, TimeSpan.Zero, response.StatusCode, error, !skipNode && ShouldBackoff(response.StatusCode), skipNode);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested)
            {
                Debug.WriteLine($"HTTP probe timed out after {timeout.TotalMilliseconds:0}ms: {ex.Message}");
                return (false, TimeSpan.Zero, 0, $"Timeout after {timeout.TotalMilliseconds:0}ms ({method.Method})", false, true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                return (false, TimeSpan.Zero, 0, $"{ex.GetType().Name}: {ex.Message}", false, false);
            }
        }

        private static async Task PauseAfterBackoffAsync(string error)
        {
            var pause = TimeSpan.FromSeconds(AppConfig.HttpBackoffPauseSec);
            if (pause <= TimeSpan.Zero)
            {
                Console.WriteLine($"HTTP Ping触发退避：{error}，退避暂停已关闭，继续执行");
                return;
            }

            Console.WriteLine($"HTTP Ping触发退避：{error}，暂停{pause.TotalSeconds:0}秒后继续");
            await Task.Delay(pause);
        }

        private static async Task<(bool success, bool missing, double mbps, long bytesRead, TimeSpan duration, string error, bool shouldBackoff)> DownloadSpeedTestAsync(HttpClient client, int maxBytes, TimeSpan totalTimeout, TimeSpan idleTimeout)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, GetSpeedTestUri());
            using var totalTimeoutCts = new CancellationTokenSource(totalTimeout);

            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, totalTimeoutCts.Token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return (false, true, 0, 0, TimeSpan.Zero, $"HTTP {(int)response.StatusCode} {response.StatusCode}", false);
                }

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    var error = $"HTTP {(int)response.StatusCode} {response.StatusCode}";
                    Debug.WriteLine($"Speed test failed, {error}");
                    return (false, false, 0, 0, TimeSpan.Zero, error, ShouldBackoff(response.StatusCode));
                }

                using var stream = await response.Content.ReadAsStreamAsync(totalTimeoutCts.Token);
                byte[] buffer = new byte[64 * 1024];
                long totalBytesRead = 0;
                var stopwatch = Stopwatch.StartNew();

                while (totalBytesRead < maxBytes)
                {
                    var bytesToRead = (int)Math.Min(buffer.Length, maxBytes - totalBytesRead);
                    using var idleTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(totalTimeoutCts.Token);
                    idleTimeoutCts.CancelAfter(idleTimeout);

                    // ResponseHeadersRead only covers headers; this prevents the body read from hanging forever.
                    var read = await stream.ReadAsync(buffer.AsMemory(0, bytesToRead), idleTimeoutCts.Token);
                    if (read == 0)
                    {
                        break;
                    }

                    totalBytesRead += read;
                }

                stopwatch.Stop();

                if (totalBytesRead <= 0 || stopwatch.Elapsed <= TimeSpan.Zero)
                {
                    return (false, false, 0, totalBytesRead, stopwatch.Elapsed, $"No data read, bytes={totalBytesRead}", false);
                }

                var mbps = totalBytesRead * 8d / stopwatch.Elapsed.TotalSeconds / 1_000_000d;
                return (true, false, mbps, totalBytesRead, stopwatch.Elapsed, string.Empty, false);
            }
            catch (OperationCanceledException ex) when (totalTimeoutCts.IsCancellationRequested)
            {
                Debug.WriteLine($"Speed test timed out after {totalTimeout.TotalMilliseconds:0}ms: {ex.Message}");
                return (false, false, 0, 0, TimeSpan.Zero, $"Timeout after {totalTimeout.TotalMilliseconds:0}ms", true);
            }
            catch (OperationCanceledException ex)
            {
                Debug.WriteLine($"Speed test stalled for more than {idleTimeout.TotalMilliseconds:0}ms: {ex.Message}");
                return (false, false, 0, 0, TimeSpan.Zero, $"Idle timeout after {idleTimeout.TotalMilliseconds:0}ms", true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                return (false, false, 0, 0, TimeSpan.Zero, $"{ex.GetType().Name}: {ex.Message}", false);
            }
        }

        private static bool IsValidStatusCode(HttpStatusCode statusCode)
        {
            var numericCode = (int)statusCode;
            return numericCode >= 200 && numericCode < 400;
        }

        private static bool ShouldBackoff(HttpStatusCode statusCode)
        {
            return statusCode == HttpStatusCode.Forbidden || statusCode == HttpStatusCode.TooManyRequests;
        }

        private static TimeSpan GetRandomDelay(TimeSpan? minDelay, TimeSpan? maxDelay)
        {
            var min = minDelay ?? TimeSpan.Zero;
            var max = maxDelay ?? min;
            if (min <= TimeSpan.Zero && max <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            if (max <= min)
            {
                return min;
            }

            var milliseconds = Random.Shared.NextInt64((long)min.TotalMilliseconds, (long)max.TotalMilliseconds + 1);
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        private static Uri GetProbeUri()
        {
            return Uri.TryCreate(AppConfig.HttpProbeUrl, UriKind.Absolute, out var probeUri)
                ? probeUri
                : new Uri(DefaultProbeUrl);
        }

        private static Uri GetSpeedTestUri()
        {
            return new Uri(GetProbeUri(), "/speedtest");
        }
    }
}
