using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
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
        private static readonly Brush BrushLime = CreateFrozenBrush(Colors.Lime);
        private static readonly Brush BrushYellow = CreateFrozenBrush(Colors.Yellow);
        private static readonly Brush BrushOrange = CreateFrozenBrush(Colors.Orange);
        private static readonly Brush BrushOrangeRed = CreateFrozenBrush(Colors.OrangeRed);
        private string _lastIpText;
        public ObservableCollection<PingResult> PingResults { get; set; }

        private static Brush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        public CPing()
        {
            InitializeComponent();
            InitPingResults("0.0.0");
            ItemsControlCping.ItemsSource = PingResults;
            try
            {
                TextBoxCping.LostFocus += (s, e) => SyncDelayIfIpChanged();
                TextBoxCping.KeyDown += (s, e) => { if (e.Key == Key.Enter) SyncDelayIfIpChanged(); };
                this.Loaded += (s, e) => UpdateDelayTextBox();
                this.PreviewMouseDown += Window_PreviewMouseDown;
                UpdateDelayTextBox();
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
                    UpdateDelayTextBox();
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

        // Update TextBoxDelay to show default inter-delay according to current TextBoxCping value
        private void UpdateDelayTextBox()
        {
            try
            {
                string txt = TextBoxCping?.Text?.Trim();
                int def = 5;
                if (!string.IsNullOrEmpty(txt) && IPAddress.TryParse(txt, out IPAddress ip))
                {
                    var nic = FindSameSubnetInterface(ip);
                    if (nic != null)
                        def = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 200 : 25;
                }
                TextBoxDelay.Text = def.ToString();
                TextBoxDelay.ToolTip = "扫描延时 毫秒";
                System.Windows.Controls.ToolTipService.SetInitialShowDelay(TextBoxDelay, 0);
                System.Windows.Controls.ToolTipService.SetShowDuration(TextBoxDelay, 5000);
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

        private static NetworkInterface FindSameSubnetInterface(IPAddress targetIp)
        {
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (UnicastIPAddressInformation ip in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork &&
                        NetValidation.IsInSameSubnet(targetIp, ip.Address, ip.IPv4Mask))
                    {
                        return adapter;
                    }
                }
            }
            return null;
        }

        private async void ButtonStartPing_Click(object sender, RoutedEventArgs e)
        {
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

            var matchedNic = FindSameSubnetInterface(baseIp);
            bool sameNetwork = matchedNic != null;

            TextBoxCping.Background = sameNetwork ? Brushes.LightGreen : Brushes.LightSalmon;
            ButtonStartPing.Content = "正在群ping...";
            ButtonStartPing.IsEnabled = false;
            ButtonSaveMac.IsEnabled = false;
            TextBoxDelay.IsEnabled = false;

            const int maxConcurrency = 64;
            var semaphore = new SemaphoreSlim(maxConcurrency);
            var pingTasks = new List<Task>(256);

            try
            {
                int interDelay = int.TryParse(TextBoxDelay.Text, out int userDelay) && userDelay > 0 ? userDelay : 5;
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 256; i++)
                {
                    if (token.IsCancellationRequested) break;
                    long waitMs = (long)i * interDelay - sw.ElapsedMilliseconds;
                    // Windows 时钟分辨率约 15.6ms，累计达 15ms 再延迟避免 5ms 退化成 15.6ms/次
                    if (waitMs >= 15)
                    {
                        try { await Task.Delay((int)Math.Min(waitMs, int.MaxValue), token); }
                        catch (TaskCanceledException) { break; }
                    }
                    pingTasks.Add(PingAndUpdateUI($"{prefix}.{i}", i, results, token, semaphore));
                }
                await Task.WhenAll(pingTasks);

                if (sameNetwork && !token.IsCancellationRequested)
                {
                    int targetIfIndex = -1;
                    try { targetIfIndex = matchedNic.GetIPProperties().GetIPv4Properties().Index; } catch { }

                    var arpEntries = GetArpTableEntries(targetIfIndex);
                    foreach (var entry in arpEntries)
                    {
                        if (entry.Key.StartsWith(prefix + ".", StringComparison.Ordinal))
                        {
                            if (!int.TryParse(entry.Key.Split('.')[3], out int lastOctet)) continue;
                            if (lastOctet < 0 || lastOctet >= results.Count) continue;
                            var pr = results[lastOctet];
                            pr.MAC = entry.Value;
                            if (pr.Color == BackColor)
                            {
                                pr.Color = Brushes.Fuchsia;
                                pr.ToolTip = "ping不通但可获取MAC地址";
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { MessageBox.Show($"扫描异常: {ex.Message}"); }
            finally { semaphore.Dispose(); }

            if (!token.IsCancellationRequested)
            {
                DataGridMAC.ItemsSource = sameNetwork
                    ? results.Where(p => !string.IsNullOrEmpty(p.MAC)).ToList()
                    : results.Where(p => p.ToolTip != null && p.Color != BackColor).ToList();

                ButtonStartPing.Content = "开始群ping";
                ButtonStartPing.IsEnabled = true;
                ButtonSaveMac.IsEnabled = true;
                TextBoxDelay.IsEnabled = true;
            }
        }

        private async Task PingAndUpdateUI(string targetIp, int idx, ObservableCollection<PingResult> results, CancellationToken token, SemaphoreSlim semaphore)
        {
            await semaphore.WaitAsync(token);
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
                catch (TaskCanceledException) { return; }

                if (token.IsCancellationRequested) return;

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
            finally { semaphore.Release(); }
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, bool bOrder);

        private static Dictionary<string, string> GetArpTableEntries(int targetIfIndex)
        {
            var entries = new Dictionary<string, string>();
            int size = 0;
            GetIpNetTable(IntPtr.Zero, ref size, false);
            if (size <= 0) return entries;

            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetIpNetTable(buffer, ref size, false) != 0)
                    return entries;

                int count = Marshal.ReadInt32(buffer);
                const int rowSize = 24; // sizeof(MIB_IPNETROW): dwIndex(4)+dwPhysAddrLen(4)+bPhysAddr(8)+dwAddr(4)+dwType(4)
                for (int i = 0; i < count; i++)
                {
                    IntPtr rowPtr = IntPtr.Add(buffer, 4 + i * rowSize);
                    int ifIndex = Marshal.ReadInt32(rowPtr, 0);
                    int physLen = Marshal.ReadInt32(rowPtr, 4);
                    int dwType = Marshal.ReadInt32(rowPtr, 20);
                    if (dwType == 2 || physLen != 6) continue; // 跳过 INVALID(2) 与非 6 字节 MAC
                    if (targetIfIndex >= 0 && ifIndex != targetIfIndex) continue;

                    byte[] macBytes = new byte[6];
                    Marshal.Copy(IntPtr.Add(rowPtr, 8), macBytes, 0, 6);
                    string mac = BitConverter.ToString(macBytes).Replace('-', ':');
                    if (mac == "FF:FF:FF:FF:FF:FF" || mac == "00:00:00:00:00:00")
                        continue;

                    byte[] ipBytes = new byte[4];
                    Marshal.Copy(IntPtr.Add(rowPtr, 16), ipBytes, 0, 4);
                    string ip = new IPAddress(ipBytes).ToString();
                    entries[ip] = mac;
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return entries;
        }

        private void ButtonSaveMac_Click(object sender, RoutedEventArgs e)
        {
            SaveFileDialog sfd = new SaveFileDialog
            {
                Filter = "CSV文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
                Title = "保存IP/MAC表",
                RestoreDirectory = true
            };
            if (sfd.ShowDialog() == true)
            {
                try
                {
                    StringBuilder sb = new StringBuilder();
                    foreach (var pr in PingResults)
                    {
                        if (!string.IsNullOrEmpty(pr.MAC))
                        {
                            sb.AppendLine($"{pr.FullIP},{pr.MAC}");
                        }
                    }
                    File.WriteAllText(sfd.FileName, sb.ToString(), Encoding.UTF8);
                    MessageBox.Show("保存成功！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"保存失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double newHeight = e.NewSize.Width / aspectRatio;
            if (Math.Abs(this.Height - newHeight) > 0.5)
                this.Height = newHeight;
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