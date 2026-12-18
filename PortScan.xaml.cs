using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace myipset
{
    public partial class PortScan : Window
    {
        private const double AspectRatio = 16.0 / 9.0;
        private const int MaxIpCount = 4096;
        private const string DefaultTcpPorts = "22,80,135,139,443,445,1433,1521,3306,3389,5432,6379,8080";
        private const string DefaultUdpPorts = "53,69,111,123,137,161,500,520,623,1434,1900,3478,5060,5353,5683,11211";

        private static readonly Brush BrushOpen = CreateFrozenBrush(Color.FromRgb(0, 140, 0));
        private static readonly Brush BrushFiltered = CreateFrozenBrush(Color.FromRgb(180, 110, 30));
        private static readonly byte[] UnknownUdpPayload = { 0x00 };

        private static readonly Dictionary<int, string> CommonServices = new Dictionary<int, string>
        {
            { 21, "FTP" }, { 22, "SSH" }, { 23, "Telnet" }, { 25, "SMTP" },
            { 53, "DNS" }, { 69, "TFTP" }, { 80, "HTTP" }, { 110, "POP3" },
            { 111, "RPCBind/NFS" }, { 123, "NTP" }, { 135, "RPC(EPMAP)" },
            { 137, "NetBIOS-NS(UDP)" }, { 138, "NetBIOS-DGM(UDP)" }, { 139, "NetBIOS-SSN" }, { 143, "IMAP" },
            { 161, "SNMP" }, { 443, "HTTPS" }, { 445, "SMB" },
            { 500, "IKE/IPsec" }, { 520, "RIP" }, { 623, "IPMI/BMC" },
            { 1433, "SQL Server" }, { 1434, "SQL Browser" }, { 1521, "Oracle" },
            { 1900, "SSDP/UPnP" }, { 3306, "MySQL" }, { 3389, "RDP远程桌面" },
            { 3478, "STUN/WebRTC" }, { 5060, "SIP" }, { 5353, "mDNS" },
            { 5432, "PostgreSQL" }, { 5683, "CoAP" }, { 5900, "VNC" },
            { 6379, "Redis" }, { 8080, "HTTP-Alt" }, { 8443, "HTTPS-Alt" },
            { 11211, "Memcached" }, { 27017, "MongoDB" }
        };

        // 已知 UDP 协议的最小标准探测载荷（仅发 1 个包，收到业务回包才确认开放）
        private static readonly Dictionary<int, byte[]> UdpProtocolPayloads = new Dictionary<int, byte[]>
        {
            // 53: DNS Query "." NS IN (17 bytes)
            { 53, new byte[] { 0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x01 } },
            // 69: TFTP RRQ "_p" octet
            { 69, new byte[] { 0x00, 0x01, (byte)'_', (byte)'p', 0x00, (byte)'o', (byte)'c', (byte)'t', (byte)'e', (byte)'t', 0x00 } },
            // 111: SunRPC PMAPPROC_NULL (v2, prog=100000, vers=2, proc=0)
            { 111, new byte[] {
                0x11, 0x22, 0x33, 0x44, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02,
                0x00, 0x01, 0x86, 0xA0, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
            } },
            // 123: NTPv3 Client (48 bytes)
            { 123, CreateNtpPayload() },
            // 137: NetBIOS-NS NBSTAT * (50 bytes)
            { 137, CreateNbstatPayload() },
            // 161: SNMPv1 GetRequest community="public" OID=1.3.6.1.2.1.1.1.0 (sysDescr)
            { 161, new byte[] {
                0x30, 0x26, 0x02, 0x01, 0x00, 0x04, 0x06, 0x70, 0x75, 0x62, 0x6C, 0x69, 0x63,
                0xA0, 0x19, 0x02, 0x01, 0x01, 0x02, 0x01, 0x00, 0x02, 0x01, 0x00,
                0x30, 0x0E, 0x30, 0x0C, 0x06, 0x08, 0x2B, 0x06, 0x01, 0x02, 0x01, 0x01, 0x01, 0x00, 0x05, 0x00
            } },
            // 500: IKEv2 IKE_SA_INIT header (28 bytes)
            { 500, new byte[] {
                0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x20, 0x22, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1C
            } },
            // 520: RIPv2 Request
            { 520, new byte[] {
                0x01, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10
            } },
            // 623: IPMI / RMCP ASF Presence Ping
            { 623, new byte[] { 0x06, 0x00, 0xFF, 0x07, 0x00, 0x00, 0x11, 0xBE, 0x80, 0x00, 0x00, 0x00 } },
            // 1434: SQL Server Browser CLNT_UCAST_EX
            { 1434, new byte[] { 0x02 } },
            // 1900: SSDP M-SEARCH
            { 1900, Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: ssdp:all\r\n\r\n") },
            // 3478: STUN Binding Request (RFC 5389)
            { 3478, new byte[] {
                0x00, 0x01, 0x00, 0x00, 0x21, 0x12, 0xA4, 0x42,
                0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C
            } },
            // 5060: SIP OPTIONS
            { 5060, Encoding.ASCII.GetBytes("OPTIONS sip:nm SIP/2.0\r\nVia: SIP/2.0/UDP nm;branch=z9hG4bK-1\r\nFrom: <sip:nm@nm>;tag=1\r\nTo: <sip:nm@nm>\r\nCall-ID: 1@nm\r\nCSeq: 1 OPTIONS\r\nMax-Forwards: 70\r\nContent-Length: 0\r\n\r\n") },
            // 5353: mDNS _services._dns-sd._udp.local PTR QU
            { 5353, new byte[] {
                0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                0x09, (byte)'_', (byte)'s', (byte)'e', (byte)'r', (byte)'v', (byte)'i', (byte)'c', (byte)'e', (byte)'s',
                0x07, (byte)'_', (byte)'d', (byte)'n', (byte)'s', (byte)'-', (byte)'s', (byte)'d',
                0x04, (byte)'_', (byte)'u', (byte)'d', (byte)'p',
                0x05, (byte)'l', (byte)'o', (byte)'c', (byte)'a', (byte)'l', 0x00,
                0x00, 0x0C, 0x80, 0x01
            } },
            // 5683: CoAP CON GET /.well-known/core
            { 5683, new byte[] {
                0x40, 0x01, 0x12, 0x34,
                0xBB, (byte)'.', (byte)'w', (byte)'e', (byte)'l', (byte)'l', (byte)'-', (byte)'k', (byte)'n', (byte)'o', (byte)'w', (byte)'n',
                0x04, (byte)'c', (byte)'o', (byte)'r', (byte)'e'
            } },
            // 11211: Memcached version
            { 11211, Encoding.ASCII.GetBytes("version\r\n") }
        };

        private static byte[] CreateNtpPayload()
        {
            byte[] buf = new byte[48];
            buf[0] = 0x1B;
            return buf;
        }

        private static byte[] CreateNbstatPayload()
        {
            byte[] buf = new byte[50];
            buf[0] = 0x82; buf[1] = 0x28;
            buf[5] = 0x01;
            buf[12] = 0x20; buf[13] = 0x43; buf[14] = 0x4B;
            for (int i = 15; i < 45; i++) buf[i] = 0x41;
            buf[47] = 0x21; buf[49] = 0x01;
            return buf;
        }

        private CancellationTokenSource _cts;
        private bool _isScanning;
        private readonly ObservableCollection<PortScanResult> _openResults = new ObservableCollection<PortScanResult>();

        private static Brush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", ExactSpelling = true)]
        private static extern uint timeEndPeriod(uint uPeriod);

        public PortScan()
        {
            InitializeComponent();
            DataGridResults.ItemsSource = _openResults;
            LocationChanged += (s, e) => CloseInputTooltips();
        }

        protected override void OnClosed(EventArgs e)
        {
            CloseInputTooltips();
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            base.OnClosed(e);
        }

        private void InputBox_GotFocus(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox tb && tb.ToolTip is ToolTip tip)
            {
                tip.PlacementTarget = tb;
                tip.Placement = PlacementMode.Bottom;
                tip.IsOpen = true;
            }
        }

        private void InputBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox tb && tb.ToolTip is ToolTip tip)
                tip.IsOpen = false;
        }

        private void CloseInputTooltips()
        {
            if (TextBoxTargetIp.ToolTip is ToolTip ipTip) ipTip.IsOpen = false;
            if (TextBoxTargetPorts.ToolTip is ToolTip portTip) portTip.IsOpen = false;
        }

        private void CheckBoxUdp_Changed(object sender, RoutedEventArgs e)
        {
            if (TextBlockPortLabel == null || TextBoxTargetPorts == null)
                return;

            bool isUdp = CheckBoxUdp.IsChecked == true;
            TextBlockPortLabel.Text = isUdp ? "UDP端口:" : "TCP端口:";
            CheckBoxShowUdpFiltered.Visibility = isUdp ? Visibility.Visible : Visibility.Collapsed;

            string cur = TextBoxTargetPorts.Text.Trim();
            if (isUdp && (string.IsNullOrEmpty(cur) || cur == DefaultTcpPorts))
                TextBoxTargetPorts.Text = DefaultUdpPorts;
            else if (!isUdp && (string.IsNullOrEmpty(cur) || cur == DefaultUdpPorts))
                TextBoxTargetPorts.Text = DefaultTcpPorts;
        }

        private static uint IpToUInt32(IPAddress addr)
        {
            byte[] b = addr.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private static IPAddress UInt32ToIp(uint val)
        {
            return new IPAddress(new[]
            {
                (byte)(val >> 24), (byte)((val >> 16) & 0xFF), (byte)((val >> 8) & 0xFF), (byte)(val & 0xFF)
            });
        }

        // 解析单IP、逗号/空格分隔IP、IP范围(a.b.c.1-50 或 start-end)及 CIDR(a.b.c.0/24)
        public static bool TryParseTargetIps(string input, out List<IPAddress> ips, out string error)
        {
            ips = new List<IPAddress>();
            error = null;
            if (string.IsNullOrWhiteSpace(input))
            {
                error = "请输入目的 IP！";
                return false;
            }

            var seen = new HashSet<uint>();
            string[] tokens = input.Split(new[] { ',', '，', ';', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in tokens)
            {
                string token = raw.Trim();
                int slashIdx = token.IndexOf('/');
                int dashIdx = token.IndexOf('-');

                if (slashIdx > 0)
                {
                    string ipPart = token.Substring(0, slashIdx).Trim();
                    string prefixPart = token.Substring(slashIdx + 1).Trim();
                    if (!NetValidation.IsValidIPv4(ipPart) || !int.TryParse(prefixPart, out int prefix) || prefix < 16 || prefix > 32)
                    {
                        error = $"无效的网段格式: {token}（掩码长度支持 16~32）";
                        return false;
                    }
                    uint mask = prefix == 0 ? 0u : 0xFFFFFFFFu << (32 - prefix);
                    uint hostMask = ~mask;
                    uint start = IpToUInt32(IPAddress.Parse(ipPart)) & mask;
                    uint end = start | hostMask;
                    if (hostMask > 1) { start++; end--; }
                    if (!AddIpRange(start, end, seen, ips, ref error))
                        return false;
                }
                else if (dashIdx > 0)
                {
                    string left = token.Substring(0, dashIdx).Trim();
                    string right = token.Substring(dashIdx + 1).Trim();
                    if (!NetValidation.IsValidIPv4(left))
                    {
                        error = $"无效的起始 IP: {left}";
                        return false;
                    }
                    uint start = IpToUInt32(IPAddress.Parse(left));
                    uint end;
                    if (byte.TryParse(right, out byte endOctet))
                    {
                        end = (start & 0xFFFFFF00u) | endOctet;
                    }
                    else if (NetValidation.IsValidIPv4(right))
                    {
                        end = IpToUInt32(IPAddress.Parse(right));
                    }
                    else
                    {
                        error = $"无效的 IP 范围结束值: {right}";
                        return false;
                    }

                    if (end < start)
                    {
                        error = $"IP 范围起始大于结束: {token}";
                        return false;
                    }
                    if (!AddIpRange(start, end, seen, ips, ref error))
                        return false;
                }
                else
                {
                    if (!NetValidation.IsValidIPv4(token))
                    {
                        error = $"无效的 IPv4 地址: {token}";
                        return false;
                    }
                    uint val = IpToUInt32(IPAddress.Parse(token));
                    if (ips.Count >= MaxIpCount && !seen.Contains(val))
                    {
                        error = $"目标 IP 数量超过上限 {MaxIpCount}";
                        return false;
                    }
                    if (seen.Add(val))
                        ips.Add(UInt32ToIp(val));
                }
            }

            if (ips.Count == 0)
            {
                error = "未解析到有效 IP！";
                return false;
            }
            return true;
        }

        private static bool AddIpRange(uint start, uint end, HashSet<uint> seen, List<IPAddress> ips, ref string error)
        {
            ulong count = (ulong)end - start + 1;
            if (count > MaxIpCount || (ulong)ips.Count + count > MaxIpCount)
            {
                error = $"单次扫描 IP 总数不能超过 {MaxIpCount} 个";
                return false;
            }
            for (uint cur = start; cur <= end; cur++)
            {
                if (seen.Add(cur))
                    ips.Add(UInt32ToIp(cur));
                if (cur == uint.MaxValue) break;
            }
            return true;
        }

        // 解析单端口、逗号/空格分隔端口及连续范围(1-1024)
        public static bool TryParseTargetPorts(string input, out List<int> ports, out string error)
        {
            ports = new List<int>();
            error = null;
            if (string.IsNullOrWhiteSpace(input))
            {
                error = "请输入目的端口！";
                return false;
            }

            var seen = new HashSet<int>();
            string[] tokens = input.Split(new[] { ',', '，', ';', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in tokens)
            {
                string token = raw.Trim();
                int dashIdx = token.IndexOf('-');
                if (dashIdx > 0)
                {
                    if (!int.TryParse(token.Substring(0, dashIdx).Trim(), out int p1) ||
                        !int.TryParse(token.Substring(dashIdx + 1).Trim(), out int p2) ||
                        p1 < 1 || p2 > 65535 || p1 > p2)
                    {
                        error = $"无效的端口范围: {token}（有效范围 1~65535）";
                        return false;
                    }
                    for (int p = p1; p <= p2; p++)
                    {
                        if (seen.Add(p))
                            ports.Add(p);
                    }
                }
                else
                {
                    if (!int.TryParse(token, out int p) || p < 1 || p > 65535)
                    {
                        error = $"无效的端口号: {token}（有效范围 1~65535）";
                        return false;
                    }
                    if (seen.Add(p))
                        ports.Add(p);
                }
            }

            if (ports.Count == 0)
            {
                error = "未解析到有效端口！";
                return false;
            }
            ports.Sort();
            return true;
        }

        private void LogToMain(string msg)
        {
            (this.Owner as ipset.MainWindow ?? Application.Current?.MainWindow as ipset.MainWindow)?.AddMessage(msg);
        }

        private async void ButtonStartScan_Click(object sender, RoutedEventArgs e)
        {
            CloseInputTooltips();
            if (_isScanning)
            {
                _cts?.Cancel();
                return;
            }

            if (!TryParseTargetIps(TextBoxTargetIp.Text, out List<IPAddress> ips, out string ipErr))
            {
                MessageBox.Show(ipErr);
                return;
            }
            if (!TryParseTargetPorts(TextBoxTargetPorts.Text, out List<int> ports, out string portErr))
            {
                MessageBox.Show(portErr);
                return;
            }

            int interDelay = int.TryParse(TextBoxDelay.Text, out int d) && d >= 0 ? d : 15;
            int timeoutMs = int.TryParse(TextBoxTimeout.Text, out int t) && t >= 100 ? Math.Min(t, 5000) : 600;
            bool shuffle = CheckBoxShuffle.IsChecked == true;
            bool isUdp = CheckBoxUdp.IsChecked == true;
            bool showUdpFiltered = CheckBoxShowUdpFiltered.IsChecked == true;

            long totalLong = (long)ips.Count * ports.Count;
            if (totalLong > 100000)
            {
                MessageBox.Show($"探测总数（{totalLong}）过大，请缩小 IP 或端口范围（上限 100000）。");
                return;
            }

            int total = (int)totalLong;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            _isScanning = true;
            SetInputsEnabled(false);
            ButtonStartScan.Content = "停止扫描";
            ButtonExportCsv.IsEnabled = false;
            _openResults.Clear();

            var probes = new List<Tuple<int, IPAddress, int>>(total);
            int seq = 0;
            for (int i = 0; i < ips.Count; i++)
            {
                IPAddress ip = ips[i];
                for (int j = 0; j < ports.Count; j++)
                    probes.Add(Tuple.Create(seq++, ip, ports[j]));
            }

            if (shuffle)
            {
                var rng = new Random();
                for (int i = probes.Count - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    var tmp = probes[i];
                    probes[i] = probes[j];
                    probes[j] = tmp;
                }
            }

            int maxConcurrency = Math.Max(32, Math.Min(256, (timeoutMs + 200) / Math.Max(1, interDelay)));
            var semaphore = new SemaphoreSlim(maxConcurrency);
            var tasks = new List<Task>(probes.Count);
            bool timerBoosted = interDelay > 0 && timeBeginPeriod(1) == 0;
            int doneCount = 0;
            int openCount = 0;
            string scanErrorName = null;

            try
            {
                var jitterRng = new Random();
                int jitterSpan = Math.Max(0, interDelay / 5);
                var uiWatch = Stopwatch.StartNew();
                TextBlockStatus.Text = $"扫描中: 0/{total} | 开放: 0";

                for (int k = 0; k < probes.Count; k++)
                {
                    if (token.IsCancellationRequested) break;
                    await semaphore.WaitAsync(token);
                    var p = probes[k];
                    Action<bool> onDone = isConfirmedOpen =>
                    {
                        int dNow = Interlocked.Increment(ref doneCount);
                        int oNow = isConfirmedOpen ? Interlocked.Increment(ref openCount) : Volatile.Read(ref openCount);
                        if (dNow == total || uiWatch.ElapsedMilliseconds >= 120)
                        {
                            uiWatch.Restart();
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                TextBlockStatus.Text = $"扫描中: {dNow}/{total} | 开放: {oNow}";
                            }));
                        }
                    };

                    tasks.Add(isUdp
                        ? ProbeUdpPortAsync(p.Item1, p.Item2, p.Item3, timeoutMs, showUdpFiltered, semaphore, token, onDone)
                        : ProbeTcpPortAsync(p.Item1, p.Item2, p.Item3, timeoutMs, semaphore, token, onDone));

                    if (interDelay > 0 && k < probes.Count - 1)
                    {
                        int delay = jitterSpan > 0
                            ? Math.Max(1, interDelay + jitterRng.Next(-jitterSpan, jitterSpan + 1))
                            : interDelay;
                        try { await Task.Delay(delay, token); }
                        catch (TaskCanceledException) { break; }
                    }
                }
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                scanErrorName = ex.GetType().Name;
                string detail = ex.InnerException != null
                    ? $"{ex.GetType().Name}: {ex.Message} ({ex.InnerException.GetType().Name}: {ex.InnerException.Message})"
                    : $"{ex.GetType().Name}: {ex.Message}";
                LogToMain($"[{(isUdp ? "UDP" : "TCP")}端口扫描异常] 目标={TextBoxTargetIp.Text.Trim()} 端口={TextBoxTargetPorts.Text.Trim()} -> {detail}");
            }
            finally
            {
                try { await Task.WhenAll(tasks); } catch { }
                if (timerBoosted)
                    timeEndPeriod(1);
                semaphore.Dispose();
                _isScanning = false;
                SetInputsEnabled(true);
                ButtonStartScan.Content = "开始扫描";
                ButtonExportCsv.IsEnabled = _openResults.Count > 0;
                TextBlockStatus.Text = scanErrorName != null
                    ? $"异常(见主日志): {scanErrorName} | {doneCount}/{total}"
                    : token.IsCancellationRequested
                        ? $"已停止: {doneCount}/{total} | 开放: {openCount}"
                        : $"完成: {doneCount}/{total} | 开放: {openCount}";
            }
        }

        private async Task ProbeTcpPortAsync(
            int orderKey,
            IPAddress ip,
            int port,
            int timeoutMs,
            SemaphoreSlim semaphore,
            CancellationToken token,
            Action<bool> onDone)
        {
            PortScanResult openItem = null;
            try
            {
                if (token.IsCancellationRequested) return;

                using (var client = new TcpClient(AddressFamily.InterNetwork))
                {
                    // 发送 RST 立即释放，省去四次挥手与 TIME_WAIT 端口占用
                    client.Client.LingerState = new LingerOption(true, 0);
                    var sw = Stopwatch.StartNew();
                    Task connectTask = client.ConnectAsync(ip, port);
                    Task finished = await Task.WhenAny(connectTask, Task.Delay(timeoutMs, token));
                    sw.Stop();

                    if (finished != connectTask)
                    {
                        try { client.Close(); } catch { }
                        _ = connectTask.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                        if (token.IsCancellationRequested) return;
                    }
                    else
                    {
                        try
                        {
                            await connectTask;
                            CommonServices.TryGetValue(port, out string svc);
                            openItem = new PortScanResult
                            {
                                OrderKey = orderKey,
                                IP = ip.ToString(),
                                Port = port,
                                StatusText = "开放",
                                StatusBrush = BrushOpen,
                                ElapsedText = $"{sw.ElapsedMilliseconds} ms",
                                ServiceName = svc ?? ""
                            };
                        }
                        catch (SocketException) { }
                        catch (ObjectDisposedException) { }
                    }
                }

                if (openItem != null && !token.IsCancellationRequested)
                {
                    try
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!token.IsCancellationRequested)
                                InsertSorted(_openResults, openItem);
                        });
                    }
                    catch (OperationCanceledException) { }
                }
                onDone(openItem != null);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogToMain($"[TCP探测异常] {ip}:{port} -> {ex.GetType().Name}: {ex.Message}");
                onDone(false);
            }
            finally
            {
                semaphore.Release();
            }
        }

        private async Task ProbeUdpPortAsync(
            int orderKey,
            IPAddress ip,
            int port,
            int timeoutMs,
            bool showUnknownFiltered,
            SemaphoreSlim semaphore,
            CancellationToken token,
            Action<bool> onDone)
        {
            PortScanResult foundItem = null;
            bool isConfirmedOpen = false;
            try
            {
                if (token.IsCancellationRequested) return;

                bool isKnownProto = UdpProtocolPayloads.TryGetValue(port, out byte[] payload);
                if (!isKnownProto)
                    payload = UnknownUdpPayload;

                using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    socket.Connect(ip, port);
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        socket.Send(payload);
                    }
                    catch (SocketException)
                    {
                        onDone(false);
                        return;
                    }

                    byte[] recvBuf = new byte[1024];
                    Task<int> recvTask = Task.Factory.FromAsync(
                        (cb, state) => socket.BeginReceive(recvBuf, 0, recvBuf.Length, SocketFlags.None, cb, state),
                        ar => socket.EndReceive(ar),
                        null);
                    Task finished = await Task.WhenAny(recvTask, Task.Delay(timeoutMs, token));
                    sw.Stop();

                    if (finished != recvTask)
                    {
                        try { socket.Close(); } catch { }
                        _ = recvTask.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                        if (token.IsCancellationRequested) return;

                        // 方法3：对未知 UDP 端口若未收到 ICMP Port Unreachable，仅在用户勾选时显示为“开放|过滤”
                        if (!isKnownProto && showUnknownFiltered)
                        {
                            CommonServices.TryGetValue(port, out string svc);
                            foundItem = new PortScanResult
                            {
                                OrderKey = orderKey,
                                IP = ip.ToString(),
                                Port = port,
                                StatusText = "开放|过滤",
                                StatusBrush = BrushFiltered,
                                ElapsedText = "-",
                                ServiceName = string.IsNullOrEmpty(svc) ? "未知UDP(无ICMP关闭响应)" : svc
                            };
                        }
                    }
                    else
                    {
                        try
                        {
                            int n = await recvTask;
                            if (n > 0)
                            {
                                isConfirmedOpen = true;
                                foundItem = new PortScanResult
                                {
                                    OrderKey = orderKey,
                                    IP = ip.ToString(),
                                    Port = port,
                                    StatusText = "开放",
                                    StatusBrush = BrushOpen,
                                    ElapsedText = $"{sw.ElapsedMilliseconds} ms",
                                    ServiceName = FormatUdpReplyDetail(port, recvBuf, n)
                                };
                            }
                        }
                        catch (SocketException)
                        {
                            // 收到 ICMP Port Unreachable (10054) 等错误 -> 明确关闭，不呈现
                        }
                        catch (ObjectDisposedException) { }
                    }
                }

                if (foundItem != null && !token.IsCancellationRequested)
                {
                    try
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!token.IsCancellationRequested)
                                InsertSorted(_openResults, foundItem);
                        });
                    }
                    catch (OperationCanceledException) { }
                }
                onDone(isConfirmedOpen);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogToMain($"[UDP探测异常] {ip}:{port} -> {ex.GetType().Name}: {ex.Message}");
                onDone(false);
            }
            finally
            {
                semaphore.Release();
            }
        }

        private static string FormatUdpReplyDetail(int port, byte[] buf, int len)
        {
            CommonServices.TryGetValue(port, out string svc);
            string baseName = svc ?? "UDP服务";

            if (port == 137 && len >= 58)
            {
                int count = buf[56];
                int macOffset = 57 + count * 18;
                if (macOffset + 6 <= len)
                {
                    string host = "";
                    for (int i = 0; i < count; i++)
                    {
                        int off = 57 + i * 18;
                        byte suffix = buf[off + 15];
                        ushort flags = (ushort)((buf[off + 16] << 8) | buf[off + 17]);
                        if (suffix == 0x00 && (flags & 0x8000) == 0)
                        {
                            host = Encoding.ASCII.GetString(buf, off, 15).Trim();
                            break;
                        }
                    }
                    string mac = $"{buf[macOffset]:X2}:{buf[macOffset + 1]:X2}:{buf[macOffset + 2]:X2}:{buf[macOffset + 3]:X2}:{buf[macOffset + 4]:X2}:{buf[macOffset + 5]:X2}";
                    return string.IsNullOrEmpty(host) ? $"{baseName} (MAC:{mac})" : $"{baseName} ({host} / {mac})";
                }
            }
            else if (port == 1434 && len > 3)
            {
                string info = Encoding.ASCII.GetString(buf, 3, Math.Min(len - 3, 120)).Replace(';', ' ').Trim();
                if (!string.IsNullOrEmpty(info))
                    return $"{baseName} ({info})";
            }
            else if (port == 11211 && len > 0)
            {
                string ver = Encoding.ASCII.GetString(buf, 0, Math.Min(len, 40)).Trim();
                if (!string.IsNullOrEmpty(ver))
                    return $"{baseName} ({ver})";
            }
            else if (port == 161)
            {
                return $"{baseName} (public可读)";
            }

            return $"{baseName} (响应{len}字节)";
        }

        private static void InsertSorted(ObservableCollection<PortScanResult> list, PortScanResult item)
        {
            int idx = list.Count;
            while (idx > 0 && list[idx - 1].OrderKey > item.OrderKey)
                idx--;
            list.Insert(idx, item);
        }

        private void SetInputsEnabled(bool enabled)
        {
            TextBoxTargetIp.IsEnabled = enabled;
            TextBoxTargetPorts.IsEnabled = enabled;
            TextBoxDelay.IsEnabled = enabled;
            TextBoxTimeout.IsEnabled = enabled;
            CheckBoxShuffle.IsEnabled = enabled;
            CheckBoxUdp.IsEnabled = enabled;
            CheckBoxShowUdpFiltered.IsEnabled = enabled;
        }

        private void ButtonExportCsv_Click(object sender, RoutedEventArgs e)
        {
            if (_openResults.Count == 0)
            {
                MessageBox.Show("当前没有结果可导出！");
                return;
            }

            var sfd = new SaveFileDialog
            {
                Filter = "CSV文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
                Title = "导出端口扫描结果",
                RestoreDirectory = true
            };
            if (sfd.ShowDialog() == true)
            {
                try
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("IP,端口,状态,耗时,服务");
                    foreach (var r in _openResults)
                        sb.AppendLine($"{r.IP},{r.Port},{r.StatusText},{r.ElapsedText},{r.ServiceName}");
                    File.WriteAllText(sfd.FileName, sb.ToString(), Encoding.UTF8);
                    MessageBox.Show("导出成功！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"导出失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double newHeight = e.NewSize.Width / AspectRatio;
            if (Math.Abs(this.Height - newHeight) > 0.5)
                this.Height = newHeight;
        }
    }

    public class PortScanResult
    {
        public int OrderKey { get; set; }
        public string IP { get; set; }
        public int Port { get; set; }
        public string StatusText { get; set; }
        public Brush StatusBrush { get; set; }
        public string ElapsedText { get; set; }
        public string ServiceName { get; set; }
    }
}
