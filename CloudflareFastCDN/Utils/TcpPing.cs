using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace CloudflareFastCDN.Utils
{
    public class TcpPing
    {
        private readonly int _pingCount;
        private readonly int _connectTimeoutMs;
        private readonly int _tcpPort;

        private List<IPAddress> ips;
        private List<PingData> csv;
        private SemaphoreSlim semaphore;

        public TcpPing(List<IPAddress> ipList, int pingCount = 4, int? connectTimeoutMs = null, int? tcpPort = null, int? pingThreads = null)
        {
            _pingCount = pingCount;
            _connectTimeoutMs = connectTimeoutMs ?? AppConfig.PingTimeoutMs;
            _tcpPort = tcpPort ?? AppConfig.TcpPingPort;
            ips = ipList;
            csv = new List<PingData>();
            semaphore = new SemaphoreSlim(Math.Max(1, pingThreads ?? AppConfig.PingThreads));
        }


        public async Task<List<PingData>> RunAsync()
        {
            if (!ips.Any())
            {
                return csv;
            }

            Console.WriteLine($"开始Tcping，端口{_tcpPort}");

            var tasks = ips.Select(ip => Start(ip)).ToArray();
            await Task.WhenAll(tasks);

            csv.Sort((a, b) =>  a.Delay.TotalMicroseconds.CompareTo(b.Delay.TotalMicroseconds));
            return csv;
        }

        private async Task Start(IPAddress ip)
        {
            await semaphore.WaitAsync();
            try
            {
                await TcpingHandler(ip);
            }
            finally
            {
                semaphore.Release();
            }
        }

        private async Task<(bool, TimeSpan)> Tcping(IPAddress ip)
        {
            var startTime = DateTime.Now;
            var fullAddress = new IPEndPoint(ip, _tcpPort);

            using (var client = new TcpClient())
            using (var cts = new CancellationTokenSource(_connectTimeoutMs))
            {
                try
                {
                    await client.ConnectAsync(fullAddress.Address, fullAddress.Port, cts.Token);
                }
                catch
                {
                    return (false, TimeSpan.Zero);
                }
            }

            var duration = DateTime.Now - startTime;
            return (true, duration);
        }

        private async Task<(int, TimeSpan)> CheckConnection(IPAddress ip)
        {
            int recv = 0;
            TimeSpan totalDelay = TimeSpan.Zero;

            for (int i = 0; i < _pingCount; i++)
            {
                var (ok, delay) = await Tcping(ip);
                if (ok)
                {
                    recv++;
                    totalDelay += delay;
                }
            }

            return (recv, totalDelay);
        }

        private void AppendIPData(PingData data)
        {
            lock (csv)
            {
                Console.WriteLine($"完成测试 {data.IP} 延时{data.Delay.TotalMilliseconds:00}ms 丢包:{data.Sended - data.Received}");
                csv.Add(data);
            }
        }

        private async Task TcpingHandler(IPAddress ip)
        {
            var (recv, totalDelay) = await CheckConnection(ip);

            if (recv == 0) return;

            var data = new PingData
            {
                IP = ip,
                Sended = _pingCount,
                Received = recv,
                Delay = TimeSpan.FromMilliseconds(totalDelay.TotalMilliseconds / recv)
            };

            AppendIPData(data);
        }
    }

    public class PingData : IComparable<PingData>
    {
        public IPAddress IP { get; set; }
        public int Sended { get; set; }
        public int Received { get; set; }
        public TimeSpan Delay { get; set; }

        public int CompareTo(PingData other)
        {
            return Delay.CompareTo(other.Delay);
        }
    }
}