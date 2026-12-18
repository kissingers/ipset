using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace myipset
{
    public partial class CPing : Window
    {
        private CancellationTokenSource _cts;
        private readonly double aspectRatio = 16.0 / 9;
        private readonly Brush BackColor = Brushes.WhiteSmoke;
        private static readonly Brush BrushLime = UiHelper.CreateFrozenBrush(Colors.Lime);
        private static readonly Brush BrushYellow = UiHelper.CreateFrozenBrush(Colors.Yellow);
        private static readonly Brush BrushOrange = UiHelper.CreateFrozenBrush(Colors.Orange);
        private static readonly Brush BrushOrangeRed = UiHelper.CreateFrozenBrush(Colors.OrangeRed);
        private string _lastIpText;
        public ObservableCollection<PingResult> PingResults { get; set; }

        public CPing()
        {
            InitializeComponent();
            InitPingResults("0.0.0");
            ItemsControlCping.ItemsSource = PingResults;
            try
            {
                UiHelper.BindFocusToolTips(this, TextBoxCping, ComboBoxDelay);
                TextBoxCping.LostFocus += (s, e) => SyncDelayIfIpChanged();
                TextBoxCping.KeyDown += (s, e) => { if (e.Key == Key.Enter) SyncDelayIfIpChanged(); };
                this.Loaded += (s, e) => UpdateDelaySelector();
                this.PreviewMouseDown += Window_PreviewMouseDown;
                UpdateDelaySelector();
                _lastIpText = TextBoxCping.Text?.Trim();
            }
            catch { }
        }

        protected override void OnClosed(EventArgs e)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            base.OnClosed(e);
        }

        private void SyncDelayIfIpChanged()
        {
            try
            {
                var current = TextBoxCping.Text?.Trim();
                if (string.IsNullOrEmpty(_lastIpText) || !_lastIpText.Equals(current))
                {
                    UpdateDelaySelector();
                    _lastIpText = current;
                }
            }
            catch { }
        }

        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            try
            {
                if (TextBoxCping.IsFocused)
                {
                    DependencyObject src = e.OriginalSource as DependencyObject;
                    while (src != null && src != TextBoxCping)
                        src = VisualTreeHelper.GetParent(src);
                    if (src == null)
                        SyncDelayIfIpChanged();
                }
            }
            catch { }
        }

        // Update ComboBoxDelay to select default recommended inter-delay according to current TextBoxCping value
        private void UpdateDelaySelector()
        {
            try
            {
                string txt = TextBoxCping?.Text?.Trim();
                int def = 5;
                if (!string.IsNullOrEmpty(txt) && IPAddress.TryParse(txt, out IPAddress ip))
                {
                    var match = FindSameSubnetInfo(ip);
                    if (match != null)
                        def = match.Item1.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 100 : 25;
                }
                string val = def.ToString();
                ComboBoxDelay.SelectedValue = val;
                ComboBoxDelay.Text = val;
            }
            catch { }
        }

        private void InitPingResults(string prefix)
        {
            PingResults = new ObservableCollection<PingResult>();
            for (int i = 0; i < 256; i++)
            {
                PingResults.Add(new PingResult
                {
                    DisplayIP = i.ToString(),
                    FullIP = $"{prefix}.{i}",
                    MAC = "",
                    Color = BackColor,
                    ToolTip = null
                });
            }
        }

        private static Tuple<NetworkInterface, UnicastIPAddressInformation, HashSet<int>> FindSameSubnetInfo(IPAddress targetIp)
        {
            NetworkInterface upNic = null, downNic = null;
            UnicastIPAddressInformation upUni = null, downUni = null;
            var upIndices = new HashSet<int>();
            var downIndices = new HashSet<int>();

            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                IPInterfaceProperties props = adapter.GetIPProperties();
                bool isUp = adapter.OperationalStatus == OperationalStatus.Up;
                foreach (UnicastIPAddressInformation ip in props.UnicastAddresses)
                {
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork &&
                        NetValidation.IsInSameSubnet(targetIp, ip.Address, ip.IPv4Mask))
                    {
                        if (isUp)
                        {
                            if (upNic == null) { upNic = adapter; upUni = ip; }
                            try { upIndices.Add(props.GetIPv4Properties().Index); } catch { }
                        }
                        else
                        {
                            if (downNic == null) { downNic = adapter; downUni = ip; }
                            try { downIndices.Add(props.GetIPv4Properties().Index); } catch { }
                        }
                    }
                }
            }

            if (upNic != null)
                return Tuple.Create(upNic, upUni, upIndices);
            if (downNic != null)
                return Tuple.Create(downNic, downUni, downIndices);
            return null;
        }

        public static List<int> BuildScanIndices(
            string prefix,
            NetworkInterface matchedNic,
            UnicastIPAddressInformation matchedUnicast,
            ObservableCollection<PingResult> results,
            bool shuffle = true)
        {
            var indices = new List<int>(256);

            bool hasSubnet = matchedNic != null && matchedUnicast?.IPv4Mask != null;
            uint netAddr = 0, bcastAddr = 0;
            bool skipNetAndBcast = false;
            var localIps = new HashSet<uint>();
            string localMac = "";

            if (hasSubnet)
            {
                uint maskVal = NetValidation.IpToUInt32(matchedUnicast.IPv4Mask);
                uint localVal = NetValidation.IpToUInt32(matchedUnicast.Address);
                uint hostMask = ~maskVal;
                if (hostMask > 1) // /30 及以上网段才存在传统网络地址与广播地址
                {
                    netAddr = localVal & maskVal;
                    bcastAddr = netAddr | hostMask;
                    skipNetAndBcast = true;
                }

                byte[] macBytes = matchedNic.GetPhysicalAddress()?.GetAddressBytes();
                if (macBytes != null && macBytes.Length == 6)
                    localMac = BitConverter.ToString(macBytes).Replace('-', ':');

                foreach (var uni in matchedNic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address != null && uni.Address.AddressFamily == AddressFamily.InterNetwork)
                        localIps.Add(NetValidation.IpToUInt32(uni.Address));
                }
            }

            uint prefixBase = NetValidation.IpToUInt32(IPAddress.Parse(prefix + ".0"));
            for (int i = 0; i < 256; i++)
            {
                uint ipVal = prefixBase | (uint)i;
                if (localIps.Contains(ipVal))
                {
                    results[i].MAC = localMac;
                    results[i].Color = BrushLime;
                    results[i].ToolTip = "本机IP";
                    continue;
                }
                if (skipNetAndBcast && (ipVal == netAddr || ipVal == bcastAddr))
                {
                    results[i].ToolTip = ipVal == netAddr ? "网络地址（已跳过）" : "广播地址（已跳过）";
                    continue;
                }
                indices.Add(i);
            }

            // Fisher-Yates 洗牌乱序，避免连续递增扫描触发防火墙/交换机特征拦截
            if (shuffle)
                UiHelper.Shuffle(indices);
            return indices;
        }

        private async void ButtonStartPing_Click(object sender, RoutedEventArgs e)
        {
            UiHelper.CloseToolTips(TextBoxCping, ComboBoxDelay);
            // 取消上一次扫描
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            string ipText = TextBoxCping.Text.Trim();
            if (!IPAddress.TryParse(ipText, out IPAddress baseIp) || baseIp.AddressFamily != AddressFamily.InterNetwork)
            {
                MessageBox.Show("无效的IP地址！");
                return;
            }

            string[] parts = baseIp.ToString().Split('.');
            if (parts.Length != 4)
            {
                MessageBox.Show("IP地址格式错误！");
                return;
            }

            string prefix = $"{parts[0]}.{parts[1]}.{parts[2]}";
            InitPingResults(prefix);
            var results = PingResults;
            ItemsControlCping.ItemsSource = results;
            DataGridMAC.ItemsSource = null;

            var matchInfo = FindSameSubnetInfo(baseIp);
            NetworkInterface matchedNic = matchInfo?.Item1;
            UnicastIPAddressInformation matchedUnicast = matchInfo?.Item2;
            HashSet<int> targetIfIndices = matchInfo?.Item3;
            bool sameNetwork = matchedNic != null;

            bool shuffle = CheckBoxShuffle.IsChecked == true;
            TextBoxCping.Background = sameNetwork ? Brushes.LightGreen : Brushes.LightSalmon;
            ButtonStartPing.Content = "正在群ping...";
            ButtonStartPing.IsEnabled = false;
            ButtonSaveMac.IsEnabled = false;
            ComboBoxDelay.IsEnabled = false;
            CheckBoxShuffle.IsEnabled = false;

            int interDelay = int.TryParse(ComboBoxDelay.Text, out int userDelay) && userDelay > 0 ? userDelay : 5;
            // 按超时(1600ms)/间隔动态预留足够并发槽，避免发包循环因等待离线超时而被迫拖慢
            int maxConcurrency = Math.Max(64, Math.Min(256, 2000 / Math.Max(1, interDelay)));
            var semaphore = new SemaphoreSlim(maxConcurrency);
            var pingTasks = new List<Task>(256);
            bool timerBoosted = UiHelper.TimeBeginPeriod(1) == 0;

            try
            {
                List<int> scanIndices = BuildScanIndices(prefix, matchedNic, matchedUnicast, results, shuffle);

                // 先吸收本机已有同网段 ARP 缓存，防止长时间扫描过程中早期缓存老化丢失
                if (sameNetwork)
                    MergeArpEntries(prefix, targetIfIndices, results);

                // 相对间隔均匀发包 + ±20% 随机抖动，彻底避免绝对追赶造成的脉冲攒批突发
                var jitterRng = new Random();
                var arpWatch = Stopwatch.StartNew();

                for (int k = 0; k < scanIndices.Count; k++)
                {
                    if (token.IsCancellationRequested) break;
                    // 先获取并发槽再发包并等待，确保即使槽位打满后也不会出现“成批同时放行”的脉冲突发
                    await semaphore.WaitAsync(token);
                    int idx = scanIndices[k];
                    pingTasks.Add(PingAndUpdateUI($"{prefix}.{idx}", idx, results, token, semaphore));

                    // 扫描期间每 2 秒增量采集一次 ARP，防止长耗时（如无线200ms间隔）扫描结束前早期 ARP 缓存已老化过期
                    if (sameNetwork && arpWatch.ElapsedMilliseconds >= 2000)
                    {
                        MergeArpEntries(prefix, targetIfIndices, results);
                        arpWatch.Restart();
                    }

                    if (k < scanIndices.Count - 1)
                    {
                        try { await Task.Delay(UiHelper.NextJitterDelay(interDelay, jitterRng), token); }
                        catch (TaskCanceledException) { break; }
                    }
                }
                await Task.WhenAll(pingTasks);

                if (sameNetwork && !token.IsCancellationRequested)
                {
                    MergeArpEntries(prefix, targetIfIndices, results);
                    foreach (var pr in results)
                    {
                        if (!string.IsNullOrEmpty(pr.MAC) && pr.Color == BackColor)
                        {
                            pr.Color = Brushes.Fuchsia;
                            pr.ToolTip = "ping不通但可获取MAC地址";
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                UiHelper.LogToMain(this, $"[群Ping扫描异常] 网段={prefix}.x -> {UiHelper.FormatException(ex)}");
            }
            finally
            {
                try { await Task.WhenAll(pingTasks); } catch { }
                if (timerBoosted)
                    UiHelper.TimeEndPeriod(1);
                semaphore.Dispose();
            }

            if (!token.IsCancellationRequested)
            {
                DataGridMAC.ItemsSource = sameNetwork
                    ? results.Where(p => !string.IsNullOrEmpty(p.MAC)).ToList()
                    : results.Where(p => p.ToolTip != null && p.Color != BackColor).ToList();

                ButtonStartPing.Content = "开始群ping";
                ButtonStartPing.IsEnabled = true;
                ButtonSaveMac.IsEnabled = true;
                ComboBoxDelay.IsEnabled = true;
                CheckBoxShuffle.IsEnabled = true;
            }
        }

        private async Task PingAndUpdateUI(string targetIp, int idx, ObservableCollection<PingResult> results, CancellationToken token, SemaphoreSlim semaphore)
        {
            try
            {
                if (token.IsCancellationRequested || idx < 0 || idx >= results.Count)
                    return;

                PingReply reply = null;
                try
                {
                    using (var ping = new Ping())
                    {
                        reply = await ping.SendPingAsync(targetIp, 1600);
                    }
                }
                catch (PingException) { }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    UiHelper.LogToMain(this, $"[群Ping探测异常] {targetIp} -> {ex.GetType().Name}: {ex.Message}");
                    return;
                }

                if (token.IsCancellationRequested) return;

                try
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested || idx >= results.Count) return;
                        var item = results[idx];
                        if (reply?.Status == IPStatus.Success)
                        {
                            long rt = reply.RoundtripTime;
                            item.Color = rt < 10 ? BrushLime : rt < 100 ? BrushYellow : rt < 1000 ? BrushOrange : BrushOrangeRed;
                            item.ToolTip = $"{rt} ms";
                        }
                    }, DispatcherPriority.Background);
                }
                catch (OperationCanceledException) { }
            }
            finally { semaphore.Release(); }
        }

        private void MergeArpEntries(string prefix, HashSet<int> targetIfIndices, ObservableCollection<PingResult> results)
        {
            var arpEntries = GetArpTableEntries(targetIfIndices);
            foreach (var entry in arpEntries)
            {
                if (!entry.Key.StartsWith(prefix + ".", StringComparison.Ordinal))
                    continue;
                if (!int.TryParse(entry.Key.Split('.')[3], out int lastOctet))
                    continue;
                if (lastOctet < 0 || lastOctet >= results.Count)
                    continue;

                results[lastOctet].MAC = entry.Value;
            }
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, bool bOrder);

        private static Dictionary<string, string> GetArpTableEntries(HashSet<int> targetIfIndices)
        {
            var preferred = new Dictionary<string, string>();
            var fallback = new Dictionary<string, string>();
            int size = 0;
            GetIpNetTable(IntPtr.Zero, ref size, false);
            if (size <= 0) return preferred;

            bool filterByIf = targetIfIndices != null && targetIfIndices.Count > 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    int ret = GetIpNetTable(buffer, ref size, false);
                    if (ret == 122) // ERROR_INSUFFICIENT_BUFFER
                    {
                        size += 512;
                        continue;
                    }
                    if (ret != 0)
                        return preferred;

                    int count = Marshal.ReadInt32(buffer);
                    const int rowSize = 24; // sizeof(MIB_IPNETROW): dwIndex(4)+dwPhysAddrLen(4)+bPhysAddr(8)+dwAddr(4)+dwType(4)
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr rowPtr = IntPtr.Add(buffer, 4 + i * rowSize);
                        int ifIndex = Marshal.ReadInt32(rowPtr, 0);
                        int physLen = Marshal.ReadInt32(rowPtr, 4);
                        if (physLen != 6) continue; // 跳过非 6 字节 MAC（含未解析条目）

                        byte[] macBytes = new byte[6];
                        Marshal.Copy(IntPtr.Add(rowPtr, 8), macBytes, 0, 6);
                        string mac = BitConverter.ToString(macBytes).Replace('-', ':');
                        if (mac == "FF:FF:FF:FF:FF:FF" || mac == "00:00:00:00:00:00")
                            continue;

                        byte[] ipBytes = new byte[4];
                        Marshal.Copy(IntPtr.Add(rowPtr, 16), ipBytes, 0, 4);
                        string ip = new IPAddress(ipBytes).ToString();

                        if (!filterByIf || targetIfIndices.Contains(ifIndex))
                            preferred[ip] = mac;
                        else if (!fallback.ContainsKey(ip))
                            fallback[ip] = mac;
                    }
                    break;
                }
                catch { break; }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            foreach (var kv in fallback)
            {
                if (!preferred.ContainsKey(kv.Key))
                    preferred[kv.Key] = kv.Value;
            }
            return preferred;
        }

        private void ButtonSaveMac_Click(object sender, RoutedEventArgs e)
        {
            var sb = new StringBuilder();
            foreach (var pr in PingResults)
            {
                if (!string.IsNullOrEmpty(pr.MAC))
                    sb.AppendLine($"{pr.FullIP},{pr.MAC}");
            }
            UiHelper.ExportCsv("保存IP/MAC表", sb.ToString(), "保存");
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UiHelper.KeepAspectRatio(this, e, aspectRatio);
        }
    }

    // 实现INotifyPropertyChanged以支持实时UI更新（.NET Framework 4.8必需）
    public class PingResult : INotifyPropertyChanged
    {
        private string _displayIP;
        private string _fullIP;
        private string _mac;
        private Brush _color;
        private string _toolTip;

        public string DisplayIP
        {
            get => _displayIP;
            set { _displayIP = value; OnPropertyChanged(nameof(DisplayIP)); }
        }

        public string FullIP
        {
            get => _fullIP;
            set { _fullIP = value; OnPropertyChanged(nameof(FullIP)); }
        }

        public string MAC
        {
            get => _mac;
            set { _mac = value; OnPropertyChanged(nameof(MAC)); }
        }

        public Brush Color
        {
            get => _color;
            set { _color = value; OnPropertyChanged(nameof(Color)); }
        }

        public string ToolTip
        {
            get => _toolTip;
            set { _toolTip = value; OnPropertyChanged(nameof(ToolTip)); }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        protected virtual void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}