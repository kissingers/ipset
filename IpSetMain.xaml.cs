using Microsoft.Win32;
using myipset;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ipset
{
    /// <summary>
    /// MainWindow.xaml 的交互逻辑
    /// </summary>
    public partial class MainWindow : Window
    {
        private const double AspectRatio = 16.0 / 10.0;
        private const int MaxMessageLength = 50000;
        private static readonly string ConfigFilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.cfg");
        private static readonly string[] PhysicalBusPrefixes = { "PCI\\", "USB\\", "ACPI\\", "IDE\\", "SCSI\\" };
        private static readonly Regex MacRegex = new Regex(@"^(?!0{12}$)([0-9a-f][02468ace])(?:[0-9a-f]{2}){5}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Brush BrushGreen = UiHelper.CreateFrozenBrush(Color.FromRgb(0, 128, 0));
        private static readonly Brush BrushRed = UiHelper.CreateFrozenBrush(Color.FromRgb(128, 0, 0));
        private static readonly Brush BrushDhcpConnected = UiHelper.CreateFrozenBrush(Color.FromRgb(128, 255, 128));
        private static readonly Brush BrushDisconnected = UiHelper.CreateFrozenBrush(Color.FromRgb(255, 128, 128));
        private static readonly Brush BrushWhite = UiHelper.CreateFrozenBrush(Color.FromRgb(255, 255, 255));
        private static readonly Brush BrushYellow = UiHelper.CreateFrozenBrush(Colors.Yellow);

        private readonly List<string[]> _historyRecords = new List<string[]>();
        private int _historyCurrentIndex = 0;
        private Dictionary<string, NetConfig> _netConfigDict = new Dictionary<string, NetConfig>();

        private bool _showVirtualCard = false;
        private bool _useDhcp = false;
        private bool _use2Ip = false;
        private bool _nicEnable = true;
        private bool _nicConnect = true;
        private string _nicName = "";
        private string _nicDefaultName = "";
        private string _lastNetCardSelection = string.Empty;

        private sealed class ApplyContext
        {
            public string NicName;
            public string AdapterId;
            public int InterfaceIndex;
            public bool IsEnabled = true;
            public bool IsConnected = true;
            public bool UseDhcp;
            public bool Use2Ip;
            public string IP1 = "";
            public string Mask1 = "";
            public string Gateway = "";
            public string DNS1 = "";
            public string DNS2 = "";
            public string IP2 = "";
            public string Mask2 = "";
            public bool LastUseDhcp;
            public bool LastUse2Ip;
            public string[] LastArray;
        }

        private readonly Dictionary<string, ApplyContext> _pendingDisabledConfigs = new Dictionary<string, ApplyContext>(StringComparer.OrdinalIgnoreCase);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int GetUnicastIpAddressTable(ushort family, out IntPtr table);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int SetUnicastIpAddressEntry(IntPtr row);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern void FreeMibTable(IntPtr memory);

        public MainWindow()
        {
            InitializeComponent();
            ReadConfig();
            this.Loaded += MainWindow_Loaded;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            ApplyElevationState();
            try
            {
                await RefreshNetworkListAsync();
                await Task.Run(() => ShowAdapterInfo());
            }
            catch (Exception ex)
            {
                AddMessage($"初始化网络信息出错: {ex.Message}");
            }
        }

        public void AddMessage(string message)
        {
            if (!TextBox_Message.Dispatcher.CheckAccess())
            {
                TextBox_Message.Dispatcher.BeginInvoke(new Action(() => AppendLogLine(message)));
            }
            else
            {
                AppendLogLine(message);
            }
        }

        private void AppendLogLine(string message)
        {
            if (TextBox_Message.Text.Length > MaxMessageLength)
            {
                int cut = TextBox_Message.Text.IndexOf('\n', TextBox_Message.Text.Length / 2);
                if (cut > 0)
                    TextBox_Message.Text = TextBox_Message.Text.Substring(cut + 1);
            }
            TextBox_Message.AppendText(message + Environment.NewLine);
            TextBox_Message.ScrollToEnd();
        }

        public void SetColor(Brush background, bool editEnable, bool? edit2IpEnable = null)
        {
            bool allow2Ip = edit2IpEnable ?? editEnable;
            TextBox_IP1.Background = background;
            TextBox_Mask1.Background = background;
            TextBox_GateWay.Background = background;
            TextBox_DNS1.Background = background;
            TextBox_DNS2.Background = background;
            TextBox_IP2.Background = allow2Ip && background == BrushDhcpConnected ? BrushWhite : background;
            TextBox_Mask2.Background = allow2Ip && background == BrushDhcpConnected ? BrushWhite : background;
            TextBox_IP1.IsEnabled = editEnable;
            TextBox_Mask1.IsEnabled = editEnable;
            TextBox_GateWay.IsEnabled = editEnable;
            TextBox_DNS1.IsEnabled = editEnable;
            TextBox_DNS2.IsEnabled = editEnable;
            TextBox_IP2.IsEnabled = allow2Ip;
            TextBox_Mask2.IsEnabled = allow2Ip;
        }

        // 查询网卡列表并刷新下拉框（在后台查询 WMI，在 UI 线程赋值）
        private async Task RefreshNetworkListAsync()
        {
            bool includeVirtual = _showVirtualCard;
            var result = await Task.Run(() =>
            {
                var list = new List<string>();
                string firstConnected = "";
                try
                {
                    using (var searcher = new ManagementObjectSearcher("SELECT NetConnectionID, PNPDeviceID, NetConnectionStatus FROM Win32_NetworkAdapter"))
                    using (var collection = searcher.Get())
                    {
                        foreach (ManagementObject mo in collection.Cast<ManagementObject>())
                        {
                            using (mo)
                            {
                                string nicName = mo["NetConnectionID"]?.ToString();
                                if (string.IsNullOrEmpty(nicName))
                                    continue;

                                string pnpId = mo["PNPDeviceID"]?.ToString() ?? "";
                                bool isPhysical = PhysicalBusPrefixes.Any(p => pnpId.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                                if (isPhysical || includeVirtual)
                                {
                                    list.Add(nicName);
                                    if (firstConnected == "" && mo["NetConnectionStatus"]?.ToString() == "2")
                                        firstConnected = nicName;
                                }
                            }
                        }
                    }
                }
                catch { }
                return Tuple.Create(list, firstConnected);
            });

            var nicList = result.Item1;
            var firstConnectedNic = result.Item2;
            ComboBox_NetCard.ItemsSource = nicList;
            if (nicList.Count == 0)
            {
                _nicDefaultName = "";
                _lastNetCardSelection = "";
                return;
            }

            if (string.IsNullOrEmpty(_nicDefaultName) || !nicList.Contains(_nicDefaultName))
                _nicDefaultName = !string.IsNullOrEmpty(firstConnectedNic) ? firstConnectedNic : nicList[0];

            // 强制触发同步选中以刷新界面
            _lastNetCardSelection = "";
            ComboBox_NetCard.SelectedItem = _nicDefaultName;
        }

        // 显示所有网卡硬件及 IP 信息
        public void ShowAdapterInfo()
        {
            AddMessage("主机名字：" + Dns.GetHostName());
            try
            {
                using (var ipConfigSearcher = new ManagementObjectSearcher("SELECT InterfaceIndex, MACAddress, IPEnabled, IPAddress, DNSServerSearchOrder, DHCPEnabled FROM Win32_NetworkAdapterConfiguration"))
                using (var ipConfigList = ipConfigSearcher.Get())
                using (var adapterSearcher = new ManagementObjectSearcher("SELECT NetConnectionID, Description, GUID, Manufacturer, MACAddress, Speed, NetConnectionStatus, InterfaceIndex FROM Win32_NetworkAdapter"))
                using (var adapterList = adapterSearcher.Get())
                {
                    var configByIndex = new Dictionary<string, ManagementObject>();
                    var configByMac = new Dictionary<string, ManagementObject>();
                    var allConfigs = new List<ManagementObject>();

                    foreach (ManagementObject ipMo in ipConfigList.Cast<ManagementObject>())
                    {
                        allConfigs.Add(ipMo);
                        string idxKey = ipMo["InterfaceIndex"]?.ToString();
                        if (!string.IsNullOrEmpty(idxKey))
                            configByIndex[idxKey] = ipMo;
                        string macKey = ipMo["MACAddress"]?.ToString();
                        if (!string.IsNullOrEmpty(macKey) && !configByMac.ContainsKey(macKey))
                            configByMac[macKey] = ipMo;
                    }

                    int index = 0;
                    foreach (ManagementObject mo in adapterList.Cast<ManagementObject>())
                    {
                        using (mo)
                        {
                            if (mo["NetConnectionID"] == null)
                                continue;

                            index++;
                            AddMessage($"--------------------第{index}个适配器信息--------------------");
                            AddMessage("网卡名字：" + mo["NetConnectionID"]?.ToString());
                            AddMessage("网卡描述：" + mo["Description"]?.ToString());
                            AddMessage("网卡标识：" + (mo["GUID"]?.ToString() ?? "N/A"));
                            AddMessage("网卡厂家：" + (mo["Manufacturer"]?.ToString() ?? ""));
                            AddMessage("网卡地址：" + (mo["MACAddress"]?.ToString() ?? ""));
                            AddMessage(mo["Speed"] != null
                                ? "网卡速度：" + (Convert.ToUInt64(mo["Speed"]) / 1000000) + "MB"
                                : "网卡速度：N/A");

                            string statusText;
                            switch (mo["NetConnectionStatus"]?.ToString())
                            {
                                case "0": statusText = "断开连接"; break;
                                case "1": statusText = "连接中"; break;
                                case "2": statusText = "已连接"; break;
                                case "3": statusText = "断开连接"; break;
                                case "4": statusText = "硬件不存在"; break;
                                case "5": statusText = "硬件禁用"; break;
                                case "6": statusText = "硬件故障"; break;
                                case "7": statusText = "媒体断开连接"; break;
                                case "8": statusText = "进行身份验证"; break;
                                case "9": statusText = "身份验证成功"; break;
                                case "10": statusText = "身份验证失败"; break;
                                case "11": statusText = "地址无效"; break;
                                case "12": statusText = "所需的凭据"; break;
                                default: statusText = "未知"; break;
                            }
                            AddMessage("点亮情况：" + statusText);

                            ManagementObject matchedConfig = null;
                            string ifIdx = mo["InterfaceIndex"]?.ToString();
                            string currentMac = mo["MACAddress"]?.ToString();
                            if (!string.IsNullOrEmpty(ifIdx))
                                configByIndex.TryGetValue(ifIdx, out matchedConfig);
                            if (matchedConfig == null && !string.IsNullOrEmpty(currentMac))
                                configByMac.TryGetValue(currentMac, out matchedConfig);

                            if (matchedConfig != null && matchedConfig["IPEnabled"] is bool ipEnabled && ipEnabled)
                            {
                                if (matchedConfig["IPAddress"] is string[] ipAddresses)
                                {
                                    foreach (string ipStr in ipAddresses)
                                    {
                                        if (ipStr.Contains(".")) AddMessage("IPV4地址：" + ipStr);
                                        else if (ipStr.Contains(":")) AddMessage("IPV6地址：" + ipStr);
                                    }
                                }
                                if (matchedConfig["DNSServerSearchOrder"] is string[] dnsServers)
                                {
                                    foreach (string dns in dnsServers)
                                    {
                                        if (dns.Contains(".")) AddMessage("IPV4域名：" + dns);
                                        else if (dns.Contains(":")) AddMessage("IPV6域名：" + dns);
                                    }
                                }
                                if (matchedConfig["DHCPEnabled"] != null)
                                    AddMessage("自动获取：" + matchedConfig["DHCPEnabled"].ToString());
                            }
                        }
                    }

                    foreach (var ipMo in allConfigs)
                        ipMo.Dispose();
                }
            }
            catch (Exception ex)
            {
                AddMessage("获取适配器信息出错：" + ex.Message);
            }
            AddMessage("-------------------适配器信息输出结束---------------------");
        }

        private static NetworkInterface FindNetworkInterfaceByName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            return NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(a => a.Name == name);
        }

        private static bool TryGetWmiAdapterInfo(string netConnectionId, out string description, out string guid, out string mac)
        {
            description = null;
            guid = "";
            mac = "";
            if (string.IsNullOrEmpty(netConnectionId))
                return false;
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT NetConnectionID, Description, GUID, MACAddress FROM Win32_NetworkAdapter"))
                using (var collection = searcher.Get())
                {
                    foreach (ManagementObject mo in collection.Cast<ManagementObject>())
                    {
                        using (mo)
                        {
                            if (mo["NetConnectionID"]?.ToString() == netConnectionId)
                            {
                                description = mo["Description"]?.ToString() ?? "";
                                guid = mo["GUID"]?.ToString() ?? "";
                                mac = (mo["MACAddress"]?.ToString() ?? "").Replace(":", "");
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        // 选择网卡下拉列表时刷新界面显示（需在 UI 线程调用）
        public void SelectNetCard()
        {
            string selectedName = ComboBox_NetCard.SelectedValue as string;
            NetworkInterface adapter = FindNetworkInterfaceByName(selectedName);

            _nicEnable = false;
            _useDhcp = false;
            _nicConnect = false;
            _use2Ip = false;

            if (adapter == null)
            {
                // 已停用的网卡不会出现在 NetworkInterface 列表中，需查 WMI 区分“停用”与“已移除/名字错误”
                if (!TryGetWmiAdapterInfo(selectedName, out string wmiDesc, out string wmiGuid, out string wmiMac))
                {
                    _ = RefreshNetworkListAsync();
                    MessageBox.Show("网卡名字不正确，已重新刷新网卡信息，选择的网卡可能变了，请重新选择...");
                    return;
                }

                _nicName = selectedName;
                this.Title = "修改器  " + wmiDesc + (IpClass.IsElevated ? "" : " （已禁用部分按钮，完整功能请用管理员身份运行）");
                TextBox_MAC.Text = wmiMac;
                TextBox_MTU.Text = "";
                ApplyConfigToInputs(!string.IsNullOrEmpty(wmiGuid)
                    ? ReadRegistryIpv4Config(wmiGuid, out _useDhcp, out _use2Ip)
                    : CreateEmptyConfigArray());
                return;
            }

            _nicEnable = true;
            _nicName = adapter.Name;
            this.Title = "修改器  " + adapter.Description + (IpClass.IsElevated ? "" : " （已禁用部分按钮，完整功能请用管理员身份运行）");

            TextBox_MAC.Text = adapter.GetPhysicalAddress().ToString();
            if (adapter.OperationalStatus == OperationalStatus.Up)
                _nicConnect = true;

            string[] cfg = ReadAdapterIpv4Config(adapter, out _useDhcp, out _use2Ip, out int mtu);
            TextBox_MTU.Text = mtu > 0 ? mtu.ToString() : "";
            ApplyConfigToInputs(cfg);
        }

        private static string[] CreateEmptyConfigArray()
        {
            return new[] { "false", "", "", "", "", "", "", "", "false" };
        }

        private void ApplyConfigToInputs(string[] cfg)
        {
            TextBox_IP1.Text = cfg[1];
            TextBox_Mask1.Text = cfg[2];
            TextBox_GateWay.Text = cfg[3];
            TextBox_DNS1.Text = cfg[4];
            TextBox_DNS2.Text = cfg[5];
            TextBox_IP2.Text = cfg[6];
            TextBox_Mask2.Text = cfg[7];
        }

        private static int GetIpv4InterfaceIndex(NetworkInterface adapter)
        {
            try { return adapter.GetIPProperties().GetIPv4Properties().Index; }
            catch { return -1; }
        }

        private static string[] ReadNonEmptyMultiString(RegistryKey key, string valueName)
        {
            return (key.GetValue(valueName) as string[] ?? new string[0])
                .Select(s => s?.Trim() ?? "")
                .Where(s => !string.IsNullOrEmpty(s) && s != "0.0.0.0")
                .ToArray();
        }

        private static void FillDnsFromString(string[] cfg, string raw)
        {
            string[] dns = (raw ?? "").Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (dns.Length >= 1) cfg[4] = dns[0].Trim();
            if (dns.Length >= 2) cfg[5] = dns[1].Trim();
        }

        private static void DeleteRegistryValues(RegistryKey key, params string[] names)
        {
            foreach (string name in names)
            {
                try { key.DeleteValue(name, false); } catch { }
            }
        }

        private static RegistryKey OpenInterfaceRegistryKey(string adapterId, bool writable)
        {
            if (string.IsNullOrEmpty(adapterId))
                return null;
            return Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{adapterId}", writable);
        }

        private static bool IsUsableIpv4(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip))
                return false;
            string s = ip.Trim();
            return s != "0.0.0.0" && !s.StartsWith("169.254.")
                && IPAddress.TryParse(s, out IPAddress parsed)
                && parsed.AddressFamily == AddressFamily.InterNetwork;
        }

        private static string ReadFirstStaticRegistryIp(string adapterId)
        {
            try
            {
                using (RegistryKey key = OpenInterfaceRegistryKey(adapterId, false))
                {
                    if (key?.GetValue("IPAddress") is string[] ips && ips.Length > 0 && ips[0] != "0.0.0.0")
                        return ips[0];
                }
            }
            catch { }
            return null;
        }

        private static string[] ReadRegistryIpv4Config(string adapterId, out bool useDhcp, out bool use2Ip)
        {
            string[] cfg = CreateEmptyConfigArray();
            useDhcp = false;
            use2Ip = false;

            try
            {
                using (RegistryKey key = OpenInterfaceRegistryKey(adapterId, false))
                {
                    if (key == null)
                        return cfg;

                    if (key.GetValue("EnableDHCP") is int dhcpVal)
                        useDhcp = dhcpVal != 0;
                    cfg[0] = useDhcp ? "true" : "false";

                    string[] staticIps = ReadNonEmptyMultiString(key, "IPAddress");
                    string[] staticMasks = ReadNonEmptyMultiString(key, "SubnetMask");

                    if (!useDhcp)
                    {
                        string[] gws = ReadNonEmptyMultiString(key, "DefaultGateway");
                        if (gws.Length > 0)
                            cfg[3] = gws[0];

                        // 与在线读取保持一致：双静态 IP 时优先把与网关同网段的 IP 放在 IP1
                        int primaryIdx = 0;
                        if (staticIps.Length >= 2 && !string.IsNullOrEmpty(cfg[3]) && IPAddress.TryParse(cfg[3], out IPAddress gwAddr))
                        {
                            for (int i = 0; i < staticIps.Length; i++)
                            {
                                string m = i < staticMasks.Length ? staticMasks[i] : "";
                                if (IPAddress.TryParse(staticIps[i], out IPAddress ipAddr)
                                    && IPAddress.TryParse(m, out IPAddress maskAddr)
                                    && NetValidation.IsInSameSubnet(ipAddr, gwAddr, maskAddr))
                                {
                                    primaryIdx = i;
                                    break;
                                }
                            }
                        }

                        if (staticIps.Length >= 1)
                        {
                            cfg[1] = staticIps[primaryIdx];
                            cfg[2] = primaryIdx < staticMasks.Length ? staticMasks[primaryIdx] : "";
                        }
                        if (staticIps.Length >= 2)
                        {
                            int secondaryIdx = primaryIdx == 0 ? 1 : 0;
                            use2Ip = true;
                            cfg[6] = staticIps[secondaryIdx];
                            cfg[7] = secondaryIdx < staticMasks.Length ? staticMasks[secondaryIdx] : "";
                            cfg[8] = "true";
                        }

                        FillDnsFromString(cfg, key.GetValue("NameServer")?.ToString());
                    }
                    else
                    {
                        string dhcpIp = key.GetValue("DhcpIPAddress")?.ToString()?.Trim() ?? "";
                        if (IsUsableIpv4(dhcpIp))
                        {
                            cfg[1] = dhcpIp;
                            string dhcpMask = key.GetValue("DhcpSubnetMask")?.ToString()?.Trim() ?? "";
                            if (!string.IsNullOrEmpty(dhcpMask) && dhcpMask != "0.0.0.0")
                                cfg[2] = dhcpMask;

                            string[] dhcpGws = ReadNonEmptyMultiString(key, "DhcpDefaultGateway");
                            if (dhcpGws.Length > 0)
                                cfg[3] = dhcpGws[0];

                            FillDnsFromString(cfg, key.GetValue("DhcpNameServer")?.ToString());
                        }

                        if (staticIps.Length >= 1)
                        {
                            use2Ip = true;
                            cfg[6] = staticIps[0];
                            cfg[7] = staticMasks.Length >= 1 ? staticMasks[0] : "";
                            cfg[8] = "true";
                        }
                    }
                }
            }
            catch { }
            return cfg;
        }

        private static string[] ReadAdapterIpv4Config(NetworkInterface adapter, out bool useDhcp, out bool use2Ip, out int mtu)
        {
            string[] cfg = CreateEmptyConfigArray();
            useDhcp = false;
            use2Ip = false;
            mtu = 0;

            IPInterfaceProperties ip = adapter.GetIPProperties();
            try
            {
                var ipv4Props = ip.GetIPv4Properties();
                mtu = ipv4Props.Mtu;
                useDhcp = ipv4Props.IsDhcpEnabled;
            }
            catch { }
            cfg[0] = useDhcp ? "true" : "false";

            foreach (GatewayIPAddressInformation gateway in ip.GatewayAddresses)
            {
                if (gateway.Address != null && gateway.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    cfg[3] = gateway.Address.ToString();
                    break;
                }
            }

            var ipv4List = new List<UnicastIPAddressInformation>();
            foreach (UnicastIPAddressInformation ipadd in ip.UnicastAddresses)
            {
                if (ipadd.Address != null && ipadd.Address.AddressFamily == AddressFamily.InterNetwork)
                    ipv4List.Add(ipadd);
            }

            UnicastIPAddressInformation primary = null;
            UnicastIPAddressInformation secondary = null;
            if (useDhcp)
            {
                // DHCP 与静态第二 IP 共存时，优先把 DHCP 租约地址识别为 IP1，Manual 地址识别为 IP2
                primary = ipv4List.FirstOrDefault(u => u.PrefixOrigin == PrefixOrigin.Dhcp)
                    ?? ipv4List.FirstOrDefault(u => u.PrefixOrigin != PrefixOrigin.Manual);
                secondary = ipv4List.FirstOrDefault(u => u != primary && u.PrefixOrigin == PrefixOrigin.Manual)
                    ?? ipv4List.FirstOrDefault(u => u != primary);
            }
            else if (ipv4List.Count > 0)
            {
                // 静态双 IP：优先将与网关同网段的 IP 作为 IP1（系统列表顺序不固定）；同网段多个或无网关时再按注册表首项兜底
                List<UnicastIPAddressInformation> candidates = null;
                if (!string.IsNullOrEmpty(cfg[3]) && IPAddress.TryParse(cfg[3], out IPAddress gwAddr))
                {
                    candidates = ipv4List
                        .Where(u => u.IPv4Mask != null && NetValidation.IsInSameSubnet(u.Address, gwAddr, u.IPv4Mask))
                        .ToList();
                }
                if (candidates == null || candidates.Count == 0)
                    candidates = ipv4List;

                if (candidates.Count > 1)
                {
                    string regFirstIp = ReadFirstStaticRegistryIp(adapter.Id);
                    if (!string.IsNullOrEmpty(regFirstIp))
                        primary = candidates.FirstOrDefault(u => string.Equals(u.Address.ToString(), regFirstIp, StringComparison.Ordinal));
                }
                primary = primary ?? candidates[0];
                secondary = ipv4List.FirstOrDefault(u => u != primary);
            }

            if (primary != null)
            {
                cfg[1] = primary.Address.ToString();
                cfg[2] = primary.IPv4Mask?.ToString() ?? "";
            }
            if (secondary != null)
            {
                use2Ip = true;
                cfg[6] = secondary.Address.ToString();
                cfg[7] = secondary.IPv4Mask?.ToString() ?? "";
                cfg[8] = "true";
            }

            int dnsIdx = 0;
            foreach (IPAddress dns in ip.DnsAddresses)
            {
                if (dns.AddressFamily != AddressFamily.InterNetwork)
                    continue;
                dnsIdx++;
                if (dnsIdx == 1) cfg[4] = dns.ToString();
                else if (dnsIdx == 2) { cfg[5] = dns.ToString(); break; }
            }

            // 未点亮（媒体断开）时，ActiveStore 可能仍残留旧 DHCP/169.254.x.x 且无网关/DNS，优先读取持久注册表配置
            if (adapter.OperationalStatus != OperationalStatus.Up)
            {
                string[] regCfg = ReadRegistryIpv4Config(adapter.Id, out bool regDhcp, out bool reg2Ip);
                useDhcp = regDhcp;
                cfg[0] = useDhcp ? "true" : "false";

                if (!useDhcp && !string.IsNullOrEmpty(regCfg[1]))
                {
                    cfg[1] = regCfg[1];
                    cfg[2] = regCfg[2];
                    cfg[3] = regCfg[3];
                    cfg[4] = regCfg[4];
                    cfg[5] = regCfg[5];
                    use2Ip = reg2Ip;
                    cfg[6] = regCfg[6];
                    cfg[7] = regCfg[7];
                    cfg[8] = reg2Ip ? "true" : "false";
                }
                else if (useDhcp)
                {
                    if (!IsUsableIpv4(cfg[1]) && !string.IsNullOrEmpty(regCfg[1]))
                    {
                        cfg[1] = regCfg[1];
                        cfg[2] = regCfg[2];
                    }
                    // 媒体断开后 ActiveStore 会摘除网关与 DNS，用注册表缓存补齐以保持离线/在线显示一致
                    if (string.IsNullOrEmpty(cfg[3]) && !string.IsNullOrEmpty(regCfg[3]))
                        cfg[3] = regCfg[3];
                    if (string.IsNullOrEmpty(cfg[4]) && !string.IsNullOrEmpty(regCfg[4]))
                    {
                        cfg[4] = regCfg[4];
                        if (string.IsNullOrEmpty(cfg[5])) cfg[5] = regCfg[5];
                    }
                    if (!use2Ip && reg2Ip)
                    {
                        use2Ip = true;
                        cfg[6] = regCfg[6];
                        cfg[7] = regCfg[7];
                        cfg[8] = "true";
                    }
                }
            }

            return cfg;
        }

        // 在 UI 线程采集当前网卡历史状态及待应用配置，随后后台执行互不阻塞
        private bool TryBuildApplyContext(out ApplyContext ctx)
        {
            ctx = null;
            string selectedName = ComboBox_NetCard.SelectedValue as string;
            NetworkInterface adapter = FindNetworkInterfaceByName(selectedName);

            string adapterId;
            string[] lastArray;
            bool lastUseDhcp;
            bool lastUse2Ip;
            if (adapter != null)
            {
                adapterId = adapter.Id;
                lastArray = ReadAdapterIpv4Config(adapter, out lastUseDhcp, out lastUse2Ip, out _);
            }
            else
            {
                if (!TryGetWmiAdapterInfo(selectedName, out _, out adapterId, out _) || string.IsNullOrEmpty(adapterId))
                {
                    MessageBox.Show("保存历史IP信息不成功，请刷新网卡信息后再尝试（或确认网卡有效）");
                    return false;
                }
                lastArray = ReadRegistryIpv4Config(adapterId, out lastUseDhcp, out lastUse2Ip);
            }

            ctx = new ApplyContext
            {
                NicName = adapter != null ? adapter.Name : selectedName,
                AdapterId = adapterId,
                InterfaceIndex = adapter != null ? GetIpv4InterfaceIndex(adapter) : -1,
                IsEnabled = adapter != null,
                IsConnected = adapter != null && adapter.OperationalStatus == OperationalStatus.Up,
                UseDhcp = _useDhcp,
                Use2Ip = _use2Ip,
                LastUseDhcp = lastUseDhcp,
                LastUse2Ip = lastUse2Ip,
                LastArray = lastArray
            };

            string err = null;
            if (!_useDhcp)
            {
                ctx.IP1 = TextBox_IP1.Text.Trim();
                ctx.Mask1 = TextBox_Mask1.Text.Trim();
                ctx.Gateway = TextBox_GateWay.Text.Trim();
                ctx.DNS1 = TextBox_DNS1.Text.Trim();
                ctx.DNS2 = TextBox_DNS2.Text.Trim();
                ctx.IP2 = _use2Ip ? TextBox_IP2.Text.Trim() : "";
                ctx.Mask2 = _use2Ip ? TextBox_Mask2.Text.Trim() : "";

                err = NetValidation.ValidateSchemeInputs(
                    ctx.IP1, ctx.Mask1, ctx.Gateway, ctx.DNS1, ctx.DNS2,
                    ctx.Use2Ip, ctx.IP2, ctx.Mask2, checkFirstOctet: true);
            }
            else if (_use2Ip)
            {
                ctx.IP2 = TextBox_IP2.Text.Trim();
                ctx.Mask2 = TextBox_Mask2.Text.Trim();

                if (!NetValidation.IsValidIPv4(ctx.IP2, checkFirstOctet: true))
                    err = "无效的第二IP地址: " + ctx.IP2;
                else if (!NetValidation.IsValidMask(ctx.Mask2))
                    err = "无效的第二网络掩码: " + ctx.Mask2;
                else if (!string.IsNullOrEmpty(lastArray[1]) && string.Equals(ctx.IP2, lastArray[1], StringComparison.Ordinal))
                    err = "第二IP与当前DHCP主IP地址不能相同！";
            }

            if (err != null)
            {
                MessageBox.Show(err);
                AddMessage("配置校验失败: " + err);
                AddMessage("-----------需要修改的IP不符合规范,更改IP不成功-----------");
                return false;
            }

            // 校验通过后再记录历史，避免无效输入污染历史列表；当前索引指向末尾的“当前实际状态”位
            _historyRecords.Add(lastArray);
            _historyCurrentIndex = _historyRecords.Count;
            return true;
        }

        private static bool TryUpdateMaskInPlace(int ifIndex, string ipAddress, string subnetMask)
        {
            if (ifIndex < 0 || string.IsNullOrEmpty(ipAddress) || string.IsNullOrEmpty(subnetMask))
                return false;

            int prefixLenInt = NetValidation.GetMaskPrefixLength(subnetMask);
            if (prefixLenInt < 0)
                return false;

            byte[] ipBytes = IPAddress.Parse(ipAddress).GetAddressBytes();
            int targetIp = BitConverter.ToInt32(ipBytes, 0);
            byte prefixLen = (byte)prefixLenInt;

            IntPtr tablePtr = IntPtr.Zero;
            try
            {
                if (GetUnicastIpAddressTable(2 /* AF_INET */, out tablePtr) != 0 || tablePtr == IntPtr.Zero)
                    return false;

                int count = Marshal.ReadInt32(tablePtr, 0);
                const int tableOffset = 8; // 4字节 NumEntries + 4字节对齐填充
                const int rowSize = 80;    // sizeof(MIB_UNICASTIPADDRESS_ROW)
                for (int i = 0; i < count; i++)
                {
                    IntPtr rowPtr = IntPtr.Add(tablePtr, tableOffset + i * rowSize);
                    if (Marshal.ReadInt16(rowPtr, 0) == 2 &&
                        Marshal.ReadInt32(rowPtr, 40) == ifIndex &&
                        Marshal.ReadInt32(rowPtr, 4) == targetIp)
                    {
                        Marshal.WriteByte(rowPtr, 60, prefixLen);
                        return SetUnicastIpAddressEntry(rowPtr) == 0;
                    }
                }
            }
            catch { }
            finally
            {
                if (tablePtr != IntPtr.Zero)
                    FreeMibTable(tablePtr);
            }
            return false;
        }

        private static bool InvokeWmiNetConfig(string adapterId, string methodName, Action<ManagementBaseObject> fillParams)
        {
            if (string.IsNullOrEmpty(adapterId))
                return false;

            try
            {
                string safeId = adapterId.Replace("'", "''");
                using (var searcher = new ManagementObjectSearcher($"SELECT * FROM Win32_NetworkAdapterConfiguration WHERE SettingID = '{safeId}'"))
                using (var collection = searcher.Get())
                {
                    foreach (ManagementObject mo in collection.Cast<ManagementObject>())
                    {
                        using (mo)
                        {
                            using (var inParams = mo.GetMethodParameters(methodName))
                            {
                                fillParams(inParams);
                                using (var outParams = mo.InvokeMethod(methodName, inParams, null))
                                {
                                    uint ret = outParams?["ReturnValue"] != null ? Convert.ToUInt32(outParams["ReturnValue"]) : 1u;
                                    return ret == 0;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private bool RunNetshLogged(string args, bool logFailure = true)
        {
            AddMessage("netsh " + args);
            return RunNetshCommand(args, logFailure);
        }

        private bool SetStaticPrimaryAddress(string nicName, string ip, string mask, string gateway, bool logFailure = true)
        {
            string cmd = string.IsNullOrEmpty(gateway)
                ? $"interface ipv4 set address \"{nicName}\" static {ip} {mask}"
                : $"interface ipv4 set address \"{nicName}\" static {ip} {mask} {gateway}";
            return RunNetshLogged(cmd, logFailure);
        }

        private bool SetDhcpAddressAndDns(string nicName)
        {
            bool ok = RunNetshLogged($"interface ip set address name=\"{nicName}\" source=dhcp");
            ok &= RunNetshLogged($"interface ip set dns name=\"{nicName}\" source=dhcp");
            return ok;
        }

        private bool ApplyStaticDnsViaNetsh(string nicName, string dns1, string dns2, bool offline)
        {
            if (offline)
            {
                // 离线设置 DNS 必须带 validate=no，否则 netsh 会阻塞等待探测不可达的 DNS 服务器
                if (!string.IsNullOrEmpty(dns1))
                {
                    RunNetshCommand($"interface ipv4 set dns name=\"{nicName}\" source=static address={dns1} register=none validate=no", logFailure: false);
                    if (!string.IsNullOrEmpty(dns2))
                        RunNetshCommand($"interface ipv4 add dns name=\"{nicName}\" address={dns2} validate=no", logFailure: false);
                }
                else
                {
                    RunNetshCommand($"interface ipv4 delete dns name=\"{nicName}\" all", logFailure: false);
                }
                return true;
            }

            bool ok = !string.IsNullOrEmpty(dns1)
                ? RunNetshLogged($"interface ipv4 set dns \"{nicName}\" static {dns1} register=primary")
                : RunNetshLogged($"interface ipv4 delete dns \"{nicName}\" all");

            if (!string.IsNullOrEmpty(dns2))
                ok &= RunNetshLogged($"interface ipv4 add dns \"{nicName}\" {dns2}");
            return ok;
        }

        private bool ApplySecondaryIp(ApplyContext ctx, bool primaryReset)
        {
            bool allOk = true;
            bool ip2Changed = ctx.IP2 != ctx.LastArray[6];
            bool mask2Changed = ctx.Mask2 != ctx.LastArray[7];

            if (!primaryReset && ctx.LastUse2Ip)
            {
                if (!ctx.Use2Ip || ip2Changed)
                {
                    if (!string.IsNullOrEmpty(ctx.LastArray[6]))
                        allOk &= RunNetshLogged($"interface ipv4 delete address \"{ctx.NicName}\" {ctx.LastArray[6]}");
                }
                else if (mask2Changed && !TryUpdateMaskInPlace(ctx.InterfaceIndex, ctx.IP2, ctx.Mask2))
                {
                    allOk &= RunNetshLogged($"interface ipv4 delete address \"{ctx.NicName}\" {ctx.LastArray[6]}");
                    ip2Changed = true; // 原地改掩码失败，触发下方重新添加
                }
            }

            if (ctx.Use2Ip && (primaryReset || !ctx.LastUse2Ip || ip2Changed) && !string.IsNullOrEmpty(ctx.IP2) && !string.IsNullOrEmpty(ctx.Mask2))
            {
                if (ctx.UseDhcp)
                    // 允许 DHCP 与静态辅助 IP 共存（Win10 1703+ / Win11），避免改动主 DHCP 连接
                    allOk &= RunNetshLogged($"interface ipv4 set interface interface=\"{ctx.NicName}\" dhcpstaticipcoexistence=enabled");

                allOk &= RunNetshLogged($"interface ipv4 add address \"{ctx.NicName}\" {ctx.IP2} {ctx.Mask2}");
            }

            return allOk;
        }

        private static readonly string[] StaleDhcpRegistryValueNames =
        {
            "DhcpIPAddress", "DhcpSubnetMask", "DhcpDefaultGateway", "DhcpServer",
            "DhcpNameServer", "DhcpDomain", "Lease", "LeaseObtainedTime", "T1", "T2",
            "LeaseTerminatesTime", "DhcpInterfaceOptions", "DhcpGatewayHardware",
            "DhcpGatewayHardwareCount"
        };

        private static bool HasIp2Changed(ApplyContext ctx)
        {
            return ctx.Use2Ip != ctx.LastUse2Ip || ctx.IP2 != ctx.LastArray[6] || ctx.Mask2 != ctx.LastArray[7];
        }

        private static bool IsAdapterMatched(ApplyContext target, string[] cur, bool curDhcp, bool curUse2Ip)
        {
            return curDhcp == target.UseDhcp
                && curUse2Ip == target.Use2Ip
                && (!target.Use2Ip || (cur[6] == target.IP2 && cur[7] == target.Mask2))
                && (target.UseDhcp || (cur[1] == target.IP1 && cur[2] == target.Mask1 && cur[3] == target.Gateway && cur[4] == target.DNS1 && cur[5] == target.DNS2));
        }

        private static void ClearStaleDhcpRegistryValues(string adapterId)
        {
            try
            {
                using (RegistryKey key = OpenInterfaceRegistryKey(adapterId, true))
                {
                    if (key != null)
                        DeleteRegistryValues(key, StaleDhcpRegistryValueNames);
                }
            }
            catch { }
        }

        private static bool WriteRegistryIpv4Config(ApplyContext ctx)
        {
            try
            {
                using (RegistryKey key = OpenInterfaceRegistryKey(ctx.AdapterId, true))
                {
                    if (key == null)
                        return false;

                    if (ctx.UseDhcp)
                    {
                        key.SetValue("EnableDHCP", 1, RegistryValueKind.DWord);
                        if (ctx.Use2Ip && !string.IsNullOrEmpty(ctx.IP2) && !string.IsNullOrEmpty(ctx.Mask2))
                        {
                            key.SetValue("IPAddress", new[] { ctx.IP2 }, RegistryValueKind.MultiString);
                            key.SetValue("SubnetMask", new[] { ctx.Mask2 }, RegistryValueKind.MultiString);
                        }
                        else
                        {
                            DeleteRegistryValues(key, "IPAddress", "SubnetMask");
                        }
                        DeleteRegistryValues(key, "DefaultGateway", "DefaultGatewayMetric");
                        key.SetValue("NameServer", "", RegistryValueKind.String);
                    }
                    else
                    {
                        key.SetValue("EnableDHCP", 0, RegistryValueKind.DWord);
                        string[] ips = ctx.Use2Ip && !string.IsNullOrEmpty(ctx.IP2) ? new[] { ctx.IP1, ctx.IP2 } : new[] { ctx.IP1 };
                        string[] masks = ctx.Use2Ip && !string.IsNullOrEmpty(ctx.Mask2) ? new[] { ctx.Mask1, ctx.Mask2 } : new[] { ctx.Mask1 };
                        key.SetValue("IPAddress", ips, RegistryValueKind.MultiString);
                        key.SetValue("SubnetMask", masks, RegistryValueKind.MultiString);

                        if (!string.IsNullOrEmpty(ctx.Gateway))
                        {
                            key.SetValue("DefaultGateway", new[] { ctx.Gateway }, RegistryValueKind.MultiString);
                            key.SetValue("DefaultGatewayMetric", new[] { "0" }, RegistryValueKind.MultiString);
                        }
                        else
                        {
                            DeleteRegistryValues(key, "DefaultGateway", "DefaultGatewayMetric");
                        }

                        string ns = string.IsNullOrEmpty(ctx.DNS1)
                            ? ""
                            : (string.IsNullOrEmpty(ctx.DNS2) ? ctx.DNS1 : $"{ctx.DNS1},{ctx.DNS2}");
                        key.SetValue("NameServer", ns, RegistryValueKind.String);
                        DeleteRegistryValues(key, StaleDhcpRegistryValueNames);
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        // 写入原 IP/掩码/网关作为 DHCP 租约提示，让 DhcpClient 接上网线时优先走 INIT-REBOOT 快速请求原 IP
        private static void SeedDhcpLeaseHint(string adapterId, string[] lastArray)
        {
            if (lastArray == null || lastArray.Length < 6 || !IsUsableIpv4(lastArray[1]))
                return;

            string ip = lastArray[1].Trim();
            string mask = lastArray[2]?.Trim() ?? "";
            if (!IPAddress.TryParse(mask, out _))
                mask = "255.255.255.0";
            string gw = lastArray[3]?.Trim() ?? "";
            string dns1 = lastArray[4]?.Trim() ?? "";
            string dns2 = lastArray[5]?.Trim() ?? "";

            try
            {
                using (RegistryKey key = OpenInterfaceRegistryKey(adapterId, true))
                {
                    if (key == null)
                        return;

                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    const int leaseSec = 86400;
                    key.SetValue("EnableDHCP", 1, RegistryValueKind.DWord);
                    key.SetValue("DhcpIPAddress", ip, RegistryValueKind.String);
                    key.SetValue("DhcpSubnetMask", mask, RegistryValueKind.String);
                    key.SetValue("DhcpSubnetMaskOpt", new[] { mask }, RegistryValueKind.MultiString);
                    key.SetValue("AddressType", 0, RegistryValueKind.DWord);
                    key.SetValue("Lease", leaseSec, RegistryValueKind.DWord);
                    key.SetValue("LeaseObtainedTime", unchecked((int)now), RegistryValueKind.DWord);
                    key.SetValue("T1", unchecked((int)(now + leaseSec / 2)), RegistryValueKind.DWord);
                    key.SetValue("T2", unchecked((int)(now + leaseSec * 7 / 8)), RegistryValueKind.DWord);
                    key.SetValue("LeaseTerminatesTime", unchecked((int)(now + leaseSec)), RegistryValueKind.DWord);

                    if (IPAddress.TryParse(gw, out _))
                    {
                        key.SetValue("DhcpDefaultGateway", new[] { gw }, RegistryValueKind.MultiString);
                        key.SetValue("DhcpServer", gw, RegistryValueKind.String);
                    }
                    else
                    {
                        DeleteRegistryValues(key, "DhcpDefaultGateway", "DhcpServer");
                    }

                    string dhcpNs = string.IsNullOrEmpty(dns1)
                        ? ""
                        : (string.IsNullOrEmpty(dns2) ? dns1 : $"{dns1} {dns2}");
                    if (!string.IsNullOrEmpty(dhcpNs))
                        key.SetValue("DhcpNameServer", dhcpNs, RegistryValueKind.String);
                }
            }
            catch { }
        }

        // 等待接口拿到有效 IP 与网关（纯局域网无网关时拿到 IP 后最多补等 2s 兜底）
        private static async Task<bool> WaitForIpv4ReadyAsync(string nicName, int maxWaitMs, bool requireDhcp = false, int noIpCutoffMs = -1)
        {
            var sw = Stopwatch.StartNew();
            long ipReadyAt = -1;
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                var adapter = FindNetworkInterfaceByName(nicName);
                if (adapter != null)
                {
                    bool dhcpOk = true;
                    if (requireDhcp)
                    {
                        dhcpOk = false;
                        try { dhcpOk = adapter.GetIPProperties().GetIPv4Properties().IsDhcpEnabled; } catch { }
                    }

                    // 无线网卡启用后扫描并关联热点通常需 2~5s，避免 1.5s 提前退出
                    int offlineCutoffMs = adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 5000 : 1500;
                    if (adapter.OperationalStatus != OperationalStatus.Up && dhcpOk && sw.ElapsedMilliseconds >= offlineCutoffMs)
                        return false;

                    if (dhcpOk && HasValidIpv4(adapter))
                    {
                        if (HasIpv4Gateway(adapter))
                            return true;
                        if (ipReadyAt < 0)
                            ipReadyAt = sw.ElapsedMilliseconds;
                        else if (sw.ElapsedMilliseconds - ipReadyAt >= 2000)
                            return true;
                    }
                    else if (noIpCutoffMs > 0 && adapter.OperationalStatus == OperationalStatus.Up && sw.ElapsedMilliseconds >= noIpCutoffMs)
                    {
                        return false;
                    }
                }
                await Task.Delay(300);
            }
            return ipReadyAt >= 0;
        }

        // ===================== 入口：按“在线修改”与“离线/禁用修改”两类分流 =====================
        private Task<bool> ApplyNetworkConfigBackgroundAsync(ApplyContext ctx)
        {
            return (ctx.IsEnabled && ctx.IsConnected)
                ? ApplyOnlineConfigAsync(ctx)
                : ApplyOfflineOrDisabledConfigAsync(ctx);
        }

        // ===================== 类别一：网卡在线修改（优先原地更新，不断现有 TCP） =====================
        private Task<bool> ApplyOnlineConfigAsync(ApplyContext ctx)
        {
            lock (_pendingDisabledConfigs)
                _pendingDisabledConfigs.Remove(ctx.NicName);
            return ctx.UseDhcp ? ApplyOnlineDhcpAsync(ctx) : ApplyOnlineStaticAsync(ctx);
        }

        private async Task<bool> ApplyOnlineDhcpAsync(ApplyContext ctx)
        {
            bool allOk = true;
            if (!ctx.LastUseDhcp)
            {
                allOk &= SetDhcpAddressAndDns(ctx.NicName);
                if (allOk)
                    await WaitForIpv4ReadyAsync(ctx.NicName, 15000, requireDhcp: true);
            }

            if (allOk)
            {
                bool ip2Changed = HasIp2Changed(ctx);
                allOk &= ApplySecondaryIp(ctx, primaryReset: !ctx.LastUseDhcp);
                if (allOk && ip2Changed)
                    WriteRegistryIpv4Config(ctx);
                if (allOk && (ctx.Use2Ip || ctx.LastUse2Ip))
                    await WaitForAdapterMatchedAsync(ctx, 1500);
            }
            return allOk;
        }

        private async Task<bool> ApplyOnlineStaticAsync(ApplyContext ctx)
        {
            bool allOk = true;
            bool ip1Changed = ctx.LastUseDhcp || ctx.IP1 != ctx.LastArray[1];
            bool mask1Changed = ctx.Mask1 != ctx.LastArray[2];
            bool gwChanged = ctx.Gateway != ctx.LastArray[3];
            bool primaryReset = ip1Changed;

            if (ip1Changed)
            {
                allOk &= SetStaticPrimaryAddress(ctx.NicName, ctx.IP1, ctx.Mask1, ctx.Gateway);
            }
            else
            {
                // IP1 未变：尽量原地更新掩码与网关，避免触发 DAD 断开现有 TCP 连接
                if (mask1Changed)
                {
                    if (TryUpdateMaskInPlace(ctx.InterfaceIndex, ctx.IP1, ctx.Mask1))
                    {
                        AddMessage($"原地更新掩码为 {ctx.Mask1}（保留现有TCP连接）");
                    }
                    else
                    {
                        primaryReset = true;
                        allOk &= SetStaticPrimaryAddress(ctx.NicName, ctx.IP1, ctx.Mask1, ctx.Gateway);
                    }
                }

                if (!primaryReset && gwChanged)
                    allOk &= UpdateOnlineGatewayInPlace(ctx);
            }

            allOk &= ApplySecondaryIp(ctx, primaryReset);

            if (ctx.LastUseDhcp || ctx.DNS1 != ctx.LastArray[4] || ctx.DNS2 != ctx.LastArray[5])
                allOk &= UpdateOnlineDns(ctx);

            // 原地改掩码（SetUnicastIpAddressEntry）不一定同步回 Tcpip 注册表，补齐以保证拔线/禁用时读到一致配置
            if (allOk && !primaryReset && (mask1Changed || (ctx.Use2Ip && ctx.Mask2 != ctx.LastArray[7])))
                WriteRegistryIpv4Config(ctx);

            if (allOk && !string.IsNullOrEmpty(ctx.IP1))
                await WaitForAdapterMatchedAsync(ctx, primaryReset ? 10000 : 1500);

            return allOk;
        }

        private static async Task WaitForAdapterMatchedAsync(ApplyContext ctx, int maxWaitMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                var adapter = FindNetworkInterfaceByName(ctx.NicName);
                if (adapter != null)
                {
                    string[] cur = ReadAdapterIpv4Config(adapter, out bool curDhcp, out bool curUse2Ip, out _);
                    if (IsAdapterMatched(ctx, cur, curDhcp, curUse2Ip))
                        break;
                    if (!ctx.UseDhcp && adapter.OperationalStatus != OperationalStatus.Up && sw.ElapsedMilliseconds >= 1000)
                        break;
                }
                await Task.Delay(150);
            }
        }

        private bool UpdateOnlineGatewayInPlace(ApplyContext ctx)
        {
            if (!string.IsNullOrEmpty(ctx.Gateway))
            {
                bool gwOk = InvokeWmiNetConfig(ctx.AdapterId, "SetGateways", p =>
                {
                    p["DefaultIPGateway"] = new[] { ctx.Gateway };
                    p["GatewayCostMetric"] = new ushort[] { 1 };
                });
                if (gwOk)
                {
                    AddMessage($"更新网关为 {ctx.Gateway}（保留现有TCP连接）");
                    return true;
                }

                if (!string.IsNullOrEmpty(ctx.LastArray[3]))
                    RunNetshCommand($"interface ipv4 delete route 0.0.0.0/0 \"{ctx.NicName}\" {ctx.LastArray[3]}", logFailure: false);
                return RunNetshLogged($"interface ipv4 add route 0.0.0.0/0 \"{ctx.NicName}\" {ctx.Gateway}");
            }

            if (!string.IsNullOrEmpty(ctx.LastArray[3]))
                return RunNetshLogged($"interface ipv4 delete route 0.0.0.0/0 \"{ctx.NicName}\" {ctx.LastArray[3]}");
            return true;
        }

        private bool UpdateOnlineDns(ApplyContext ctx)
        {
            string[] dnsList = null;
            if (!string.IsNullOrEmpty(ctx.DNS1))
                dnsList = string.IsNullOrEmpty(ctx.DNS2) ? new[] { ctx.DNS1 } : new[] { ctx.DNS1, ctx.DNS2 };

            if (InvokeWmiNetConfig(ctx.AdapterId, "SetDNSServerSearchOrder", p => p["DNSServerSearchOrder"] = dnsList))
            {
                AddMessage(dnsList == null ? "已清空静态DNS（保留现有TCP连接）" : $"已更新DNS为 {string.Join(", ", dnsList)}（保留现有TCP连接）");
                return true;
            }
            return ApplyStaticDnsViaNetsh(ctx.NicName, ctx.DNS1, ctx.DNS2, offline: false);
        }

        // ===================== 类别二：网卡离线 / 禁用修改（写入持久配置并处理租约状态） =====================
        private async Task<bool> ApplyOfflineOrDisabledConfigAsync(ApplyContext ctx)
        {
            // 1. 网卡已停用：仅写注册表持久配置（静态→DHCP 时同步保留原 IP 作为快速续租提示），并记录待启用同步
            if (!ctx.IsEnabled)
            {
                bool regOk = WriteRegistryIpv4Config(ctx);
                if (regOk)
                {
                    if (ctx.UseDhcp && !ctx.LastUseDhcp)
                        SeedDhcpLeaseHint(ctx.AdapterId, ctx.LastArray);
                    lock (_pendingDisabledConfigs)
                        _pendingDisabledConfigs[ctx.NicName] = ctx;
                }
                AddMessage(regOk ? "网卡当前已停用，已写入注册表配置（启用网卡后自动生效）" : "写入注册表配置失败");
                return regOk;
            }

            lock (_pendingDisabledConfigs)
                _pendingDisabledConfigs.Remove(ctx.NicName);

            // 2. 网卡已启用但未点亮，按 4 种状态迁移分别处理：
            // 2a. DHCP → DHCP：不清空已有租约，仅在第二 IP 变化时局部更新
            if (ctx.UseDhcp && ctx.LastUseDhcp)
            {
                if (!HasIp2Changed(ctx))
                {
                    AddMessage("网卡当前未点亮，已保持原有DHCP租约配置（点亮后可快速重连）");
                    return true;
                }

                bool ip2Ok = ApplySecondaryIp(ctx, primaryReset: false);
                WriteRegistryIpv4Config(ctx);
                AddMessage(ip2Ok ? "网卡当前未点亮，已保持原有DHCP租约并更新第二IP" : "网卡当前未点亮，更新第二IP失败");
                return ip2Ok;
            }

            // 2b. 静态 → DHCP：切 DHCP 后在停用/启用间隙写入原 IP 租约提示，插线时直接 INIT-REBOOT 秒连原 IP
            if (ctx.UseDhcp)
            {
                bool ok = SetDhcpAddressAndDns(ctx.NicName);
                if (ctx.Use2Ip)
                    ok &= ApplySecondaryIp(ctx, primaryReset: true);
                ok |= WriteRegistryIpv4Config(ctx);

                if (ok && IsUsableIpv4(ctx.LastArray[1]))
                {
                    AddMessage($"离线 静态→DHCP：保留原 IP({ctx.LastArray[1]}) 为快速续租提示并重载离线网卡...");
                    RestartAdapter(ctx.NicName, () => SeedDhcpLeaseHint(ctx.AdapterId, ctx.LastArray));
                }
                AddMessage(ok ? "网卡当前未点亮，已写入持久配置（点亮后自动生效）" : "网卡未点亮且写入持久配置失败");
                return ok;
            }

            // 2c. DHCP → 静态：先经临时假 IP/假网关 + 清租约键 + 重载离线网卡释放 DhcpClient 旧上下文，防插线时误删同 IP/网关
            if (ctx.LastUseDhcp)
            {
                string tempIp = "198.18.254.2";
                string tempGw = "198.18.254.1";
                if (ctx.IP1 == tempIp || ctx.IP2 == tempIp || ctx.Gateway == tempGw
                    || ctx.LastArray[1] == tempIp || ctx.LastArray[3] == tempGw || ctx.LastArray[6] == tempIp)
                {
                    tempIp = "198.18.253.2";
                    tempGw = "198.18.253.1";
                }

                AddMessage("离线 DHCP→静态：先切换临时过渡 IP/网关以释放旧租约...");
                SetStaticPrimaryAddress(ctx.NicName, tempIp, "255.255.255.252", tempGw, logFailure: false);
                ClearStaleDhcpRegistryValues(ctx.AdapterId);
                await Task.Delay(400);
                RestartAdapter(ctx.NicName);
            }

            // 2d. 写入目标静态配置（静态→静态直达；DHCP→静态在释放旧租约后直达）
            bool staticOk = SetStaticPrimaryAddress(ctx.NicName, ctx.IP1, ctx.Mask1, ctx.Gateway);
            if (ctx.Use2Ip)
                staticOk &= ApplySecondaryIp(ctx, primaryReset: true);
            ApplyStaticDnsViaNetsh(ctx.NicName, ctx.DNS1, ctx.DNS2, offline: true);
            staticOk |= WriteRegistryIpv4Config(ctx);

            AddMessage(staticOk ? "网卡当前未点亮，已写入持久配置（点亮后自动生效）" : "网卡未点亮且写入持久配置失败");
            return staticOk;
        }

        private async Task ExecuteApplyConfigAsync()
        {
            if (!IpClass.IsElevated)
            {
                MessageBox.Show("当前未以管理员权限运行，请以管理员身份重新启动后再修改网络配置。");
                return;
            }

            if (!TryBuildApplyContext(out ApplyContext ctx))
            {
                AddMessage("应用配置完成，结果: 失败");
                return;
            }

            double originalApplyOpacity = Botton_ApplyConfig.Opacity;
            double originalRefreshOpacity = Botton_RefreshConfig.Opacity;
            Botton_ApplyConfig.IsEnabled = false;
            Botton_RefreshConfig.IsEnabled = false;
            ComboBox_NetCard.IsEnabled = false;
            Botton_ApplyConfig.Opacity = 0.5;
            Botton_RefreshConfig.Opacity = 0.5;

            try
            {
                bool result = await Task.Run(() => ApplyNetworkConfigBackgroundAsync(ctx));
                ShowCurrentAdapterState();
                if (ctx.UseDhcp)
                {
                    if (ctx.LastUseDhcp)
                        AddMessage($"保持DHCP IP={TextBox_IP1.Text} 掩码={TextBox_Mask1.Text} 网关={TextBox_GateWay.Text}");
                    else
                        AddMessage($"获得了 IP={TextBox_IP1.Text} 掩码={TextBox_Mask1.Text} 网关={TextBox_GateWay.Text}");
                    if (ctx.Use2Ip)
                        AddMessage($"第二IP={TextBox_IP2.Text} 掩码={TextBox_Mask2.Text}");
                    AddMessage("-------------网卡自动获取IP地址结束---------------");
                }
                else
                {
                    AddMessage("---------------修改网卡结束-----------------");
                }
                AddMessage($"应用配置完成，结果: {(result ? "成功" : "失败")}");
            }
            catch (Exception ex)
            {
                AddMessage("应用配置时出错: " + ex.Message);
            }
            finally
            {
                Botton_ApplyConfig.IsEnabled = true;
                Botton_RefreshConfig.IsEnabled = true;
                ComboBox_NetCard.IsEnabled = true;
                Botton_ApplyConfig.Opacity = originalApplyOpacity;
                Botton_RefreshConfig.Opacity = originalRefreshOpacity;
            }
        }

        public void ChangeUI()
        {
            if (_nicEnable)
            {
                Button_TurnCardOnOff.Content = "停用";
                Button_TurnCardOnOff.Background = BrushGreen;
            }
            else
            {
                Button_TurnCardOnOff.Content = "启用";
                Button_TurnCardOnOff.Background = BrushRed;
            }

            CheckBox_DHCP.IsChecked = _useDhcp;
            if (_useDhcp)
                SetColor(_nicConnect ? BrushDhcpConnected : BrushDisconnected, false, true);
            else
                SetColor(_nicConnect ? BrushWhite : BrushDisconnected, true);

            CheckBox_Enable2IP.IsChecked = _use2Ip;
            Visibility vis2Ip = _use2Ip ? Visibility.Visible : Visibility.Hidden;
            TextBox_IP2.Visibility = vis2Ip;
            TextBox_Mask2.Visibility = vis2Ip;
            Lable_IP2.Visibility = vis2Ip;
            Lable_Mask2.Visibility = vis2Ip;
        }

        private void ApplyElevationState()
        {
            if (IpClass.IsElevated)
                return;

            AddMessage("当前未以管理员权限运行，已禁用修改操作。若需修改请以管理员身份重新启动。\n");

            Button[] disabledWithOpacity =
            {
                Botton_ApplyConfig, Button_ChangeCardName,
                Botton_RandomMAC, Botton_ManualMAC, Botton_DefaultMAC,
                Botton_ManualMTU, Botton_DefaultMTU
            };
            foreach (Button btn in disabledWithOpacity)
            {
                btn.IsEnabled = false;
                btn.Opacity = 0.5;
            }

            Button_TurnCardOnOff.IsEnabled = false; // 保留默认外观
            Botton_SaveFangAn.IsEnabled = true;     // 保存方案无需管理员权限
            FanAn_MenuItem_Apply.IsEnabled = false;
        }

        private bool RunNetshCommand(string command, bool logFailure = true)
        {
            try
            {
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = "netsh.exe",
                        Arguments = command,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };

                    var errorSb = new StringBuilder();
                    process.ErrorDataReceived += (s, e) => { if (e.Data != null) errorSb.AppendLine(e.Data); };

                    process.Start();
                    process.BeginErrorReadLine();
                    string output = process.StandardOutput.ReadToEnd();
                    if (!process.WaitForExit(30000))
                    {
                        try { process.Kill(); } catch { }
                        if (logFailure) AddMessage($"netsh 执行超时: {command}");
                        return false;
                    }
                    // 确保异步 stderr 读取完成
                    process.WaitForExit();

                    string error = errorSb.ToString().Trim();
                    if (process.ExitCode != 0 || !string.IsNullOrEmpty(error))
                    {
                        string detail = !string.IsNullOrEmpty(error) ? error : output.Trim();
                        if (logFailure && !string.IsNullOrEmpty(detail))
                            AddMessage($"netsh 返回提示({process.ExitCode}): {detail}");
                        return process.ExitCode == 0;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                if (logFailure) AddMessage($"执行 netsh 出错: {ex.Message}");
                return false;
            }
        }

        // 读取配置文件 config.cfg
        public void ReadConfig()
        {
            _netConfigDict = new Dictionary<string, NetConfig>();
            if (!File.Exists(ConfigFilePath))
            {
                ListBox_FangAn.ItemsSource = null;
                return;
            }

            try
            {
                string content = File.ReadAllText(ConfigFilePath, Encoding.UTF8)
                    .Replace("\n", "")
                    .Replace("\r", "");

                foreach (string raw in content.Split('|'))
                {
                    if (string.IsNullOrWhiteSpace(raw))
                        continue;

                    NetConfig nc = new NetConfig(raw);
                    if (string.IsNullOrWhiteSpace(nc.Name))
                        continue;

                    _netConfigDict[nc.Name] = nc;
                    AddMessage($"========== 方案：{nc.Name} ==========");
                    AddMessage($"IP1 地址\t\t{(nc.IP1 == "" ? "无" : nc.IP1)}");
                    AddMessage($"IP1 掩码\t\t{(nc.Mask1 != "" ? nc.Mask1 : "无")}");
                    AddMessage($"网关地址\t{(nc.Gateway != "" ? nc.Gateway : "无")}");
                    AddMessage($"DNS1地址\t{(nc.DNS1 != "" ? nc.DNS1 : "无")}");
                    AddMessage($"DNS2地址\t{(nc.DNS2 != "" ? nc.DNS2 : "无")}");
                    AddMessage($"IP2 地址\t\t{(nc.IP2 != "" ? nc.IP2 : "无")}");
                    AddMessage($"IP2 掩码\t\t{(nc.Mask2 != "" ? nc.Mask2 : "无")}");
                }
                ListBox_FangAn.ItemsSource = _netConfigDict.Keys.ToList();
            }
            catch (Exception ex)
            {
                AddMessage("读取配置文件出错: " + ex.Message);
            }
        }

        public void SaveConfig()
        {
            try
            {
                using (var sw = new StreamWriter(ConfigFilePath, false, Encoding.UTF8))
                {
                    foreach (NetConfig config in _netConfigDict.Values)
                    {
                        string saveString = config.Writebackfile();
                        AddMessage("写入  " + saveString);
                        sw.WriteLine(saveString);
                    }
                }
                AddMessage("已保存配置方案");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"保存配置方案失败: {ex.Message}");
            }
        }

        private void DisplayHistoryRecord(string[] record)
        {
            bool isDhcp = record[0] == "true";
            bool has2Ip = record[8] == "true";

            _useDhcp = isDhcp;
            _use2Ip = has2Ip;
            TextBox_IP1.Text = record[1];
            TextBox_Mask1.Text = record[2];
            TextBox_GateWay.Text = record[3];
            TextBox_DNS1.Text = record[4];
            TextBox_DNS2.Text = record[5];
            TextBox_IP2.Text = record[6];
            TextBox_Mask2.Text = record[7];

            ChangeUI();
            SetColor(BrushYellow, !isDhcp, true);
        }

        private async Task ChangeMacAddressAsync(string newMac)
        {
            string cardName = ComboBox_NetCard.SelectedValue as string;
            if (string.IsNullOrEmpty(cardName))
            {
                MessageBox.Show("请先选择有效的网卡！");
                return;
            }

            if (MessageBox.Show(
                "并非所有MAC地址都能绑定到网卡，以实际是否生效为准。\n更改后将自动重启网卡使新MAC生效（网络将短暂断开，IP可能会改变），确认继续？",
                "确认更改MAC",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Information) != MessageBoxResult.OK)
            {
                return;
            }

            string oldMac = TextBox_MAC.Text.Trim();
            SetMacButtonsEnabled(false);
            ComboBox_NetCard.IsEnabled = false;
            try
            {
                var info = await Task.Run(() =>
                {
                    string deviceId = "";
                    string guid = "";
                    using (var searcher = new ManagementObjectSearcher("SELECT NetConnectionID, DeviceId, GUID FROM Win32_NetworkAdapter"))
                    using (var collection = searcher.Get())
                    {
                        foreach (ManagementObject manage in collection.Cast<ManagementObject>())
                        {
                            using (manage)
                            {
                                if (manage["NetConnectionID"]?.ToString() == cardName)
                                {
                                    if (int.TryParse(manage["DeviceId"]?.ToString(), out int id))
                                        deviceId = id.ToString("D4");
                                    guid = manage["GUID"]?.ToString() ?? "";
                                    break;
                                }
                            }
                        }
                    }
                    return Tuple.Create(deviceId, guid);
                });

                string resolvedDeviceId = info.Item1;
                string resolvedGuid = info.Item2;
                if (string.IsNullOrEmpty(resolvedDeviceId) && string.IsNullOrEmpty(resolvedGuid))
                {
                    MessageBox.Show("未找到所选网卡的注册表信息！");
                    return;
                }

                if (!UpdateMacRegistry(resolvedGuid, resolvedDeviceId, newMac))
                {
                    MessageBox.Show("未找到或无权限写入该网卡的注册表项！");
                    return;
                }

                AddMessage(string.IsNullOrEmpty(newMac) ? "已清除自定义MAC，正在重启网卡恢复默认MAC..." : $"已写入目标MAC: {newMac}，正在重启网卡...");

                // 先停用并稍等驱动卸载完成，再启用以保证网卡重读注册表 NetworkAddress（WMI 失败时回退 netsh）
                await Task.Run(() => RestartAdapter(cardName));

                // 轮询等待网卡恢复并读取新 MAC（最多 12 秒，拿到新 MAC 即提前结束）
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 12000)
                {
                    await Task.Delay(500);
                    var adapter = FindNetworkInterfaceByName(cardName);
                    if (adapter == null)
                        continue;

                    string curMac = adapter.GetPhysicalAddress().ToString();
                    bool macChanged = !string.IsNullOrEmpty(newMac)
                        ? string.Equals(curMac, newMac, StringComparison.OrdinalIgnoreCase)
                        : (!string.IsNullOrEmpty(oldMac) && !string.Equals(curMac, oldMac, StringComparison.OrdinalIgnoreCase));

                    if (macChanged || (sw.ElapsedMilliseconds >= 4000 && adapter.OperationalStatus == OperationalStatus.Up))
                        break;
                }

                ShowCurrentAdapterState();

                // 若启用了 DHCP 且刚重启完尚未拿到完整 IP/网关，再短等并刷新一次显示
                if (_nicEnable && _useDhcp && (string.IsNullOrEmpty(TextBox_IP1.Text) || string.IsNullOrEmpty(TextBox_GateWay.Text)))
                {
                    if (await WaitForIpv4ReadyAsync(cardName, 4500))
                        ShowCurrentAdapterState();
                }

                string actualMac = TextBox_MAC.Text.Trim();
                AddMessage("当前界面MAC地址: " + actualMac);
                if (!string.IsNullOrEmpty(newMac) && !string.Equals(actualMac, newMac, StringComparison.OrdinalIgnoreCase))
                    AddMessage("提示：网卡实际MAC未变为目标值，可能受限于网卡驱动规则或网卡尚未完全就绪，可稍后点击“刷新网卡信息”。");
            }
            finally
            {
                SetMacButtonsEnabled(true);
                ComboBox_NetCard.IsEnabled = true;
            }
        }

        private void SetMacButtonsEnabled(bool enabled)
        {
            Botton_RandomMAC.IsEnabled = enabled;
            Botton_ManualMAC.IsEnabled = enabled;
            Botton_DefaultMAC.IsEnabled = enabled;
        }

        private static bool UpdateMacRegistry(string netCfgInstanceId, string fallbackDeviceId, string newMac)
        {
            const string classPath = @"SYSTEM\CurrentControlSet\Control\Class\{4D36E972-E325-11CE-BFC1-08002bE10318}";
            using (RegistryKey classKey = Registry.LocalMachine.OpenSubKey(classPath, false))
            {
                if (classKey == null)
                    return false;

                string targetSubKey = null;
                if (!string.IsNullOrEmpty(netCfgInstanceId))
                {
                    foreach (string subName in classKey.GetSubKeyNames())
                    {
                        try
                        {
                            using (RegistryKey sub = classKey.OpenSubKey(subName, false))
                            {
                                string cfgId = sub?.GetValue("NetCfgInstanceId")?.ToString();
                                if (string.Equals(cfgId, netCfgInstanceId, StringComparison.OrdinalIgnoreCase))
                                {
                                    targetSubKey = subName;
                                    break;
                                }
                            }
                        }
                        catch { }
                    }
                }

                if (targetSubKey == null && !string.IsNullOrEmpty(fallbackDeviceId))
                    targetSubKey = fallbackDeviceId;

                if (targetSubKey == null)
                    return false;

                using (RegistryKey adapterKey = classKey.OpenSubKey(targetSubKey, true))
                {
                    if (adapterKey == null)
                        return false;

                    if (string.IsNullOrEmpty(newMac))
                    {
                        try { adapterKey.DeleteValue("NetworkAddress", false); } catch { }
                    }
                    else
                    {
                        adapterKey.SetValue("NetworkAddress", newMac);
                    }
                    return true;
                }
            }
        }

        private static bool HasValidIpv4(NetworkInterface adapter)
        {
            return adapter.GetIPProperties().UnicastAddresses.Any(uni =>
            {
                if (uni.Address == null || uni.Address.AddressFamily != AddressFamily.InterNetwork)
                    return false;
                byte[] b = uni.Address.GetAddressBytes();
                return !(b.Length >= 2 && b[0] == 169 && b[1] == 254);
            });
        }

        private static bool HasIpv4Gateway(NetworkInterface adapter)
        {
            return adapter.GetIPProperties().GatewayAddresses.Any(g =>
                g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetwork);
        }

        private void RestartAdapter(string cardName, Action beforeEnable = null)
        {
            if (InvokeWmiAdapterPower(cardName, false) != true)
                RunNetshCommand($"interface set interface name=\"{cardName}\" admin=disabled", logFailure: false);

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000)
            {
                System.Threading.Thread.Sleep(250);
                if (FindNetworkInterfaceByName(cardName) == null)
                    break;
            }
            System.Threading.Thread.Sleep(300);

            beforeEnable?.Invoke();

            if (InvokeWmiAdapterPower(cardName, true) != true)
                RunNetshCommand($"interface set interface name=\"{cardName}\" admin=enabled", logFailure: false);

            sw.Restart();
            while (sw.ElapsedMilliseconds < 6000)
            {
                System.Threading.Thread.Sleep(250);
                if (FindNetworkInterfaceByName(cardName) != null)
                    break;
            }
        }

        // 查找 WMI 网卡并执行启用/停用（同时支持物理与虚拟网卡）；null=未找到，true=成功，false=失败
        private static bool? InvokeWmiAdapterPower(string netWorkName, bool enable)
        {
            if (string.IsNullOrEmpty(netWorkName))
                return null;

            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_NetworkAdapter"))
                using (var collection = searcher.Get())
                {
                    foreach (ManagementObject manage in collection.Cast<ManagementObject>())
                    {
                        using (manage)
                        {
                            if (manage["NetConnectionID"]?.ToString() != netWorkName)
                                continue;
                            try
                            {
                                object ret = manage.InvokeMethod(enable ? "Enable" : "Disable", null);
                                return ret != null && Convert.ToUInt32(ret) == 0;
                            }
                            catch
                            {
                                return false;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private async void Button_TurnCardOnOff_Click(object sender, RoutedEventArgs e)
        {
            string cardName = ComboBox_NetCard.SelectedValue as string;
            if (string.IsNullOrEmpty(cardName))
            {
                MessageBox.Show("请先选择有效的网卡!");
                return;
            }

            _nicDefaultName = cardName;
            bool isEnableAction = Button_TurnCardOnOff.Content?.ToString() == "启用";
            Button_TurnCardOnOff.IsEnabled = false;

            try
            {
                bool? powerResult = await Task.Run(() => InvokeWmiAdapterPower(cardName, isEnableAction));
                if (!powerResult.HasValue)
                {
                    MessageBox.Show("网卡未找到!");
                    return;
                }

                if (powerResult.Value)
                {
                    if (isEnableAction)
                    {
                        await WaitForIpv4ReadyAsync(cardName, 10000, requireDhcp: false, noIpCutoffMs: 3000);
                    }
                    else
                    {
                        var sw = Stopwatch.StartNew();
                        while (sw.ElapsedMilliseconds < 4000 && FindNetworkInterfaceByName(cardName) != null)
                            await Task.Delay(300);
                    }
                }

                if (powerResult.Value && isEnableAction)
                {
                    ApplyContext pending = null;
                    lock (_pendingDisabledConfigs)
                    {
                        if (_pendingDisabledConfigs.TryGetValue(cardName, out pending))
                            _pendingDisabledConfigs.Remove(cardName);
                    }

                    var enabledAdapter = pending != null ? FindNetworkInterfaceByName(cardName) : null;
                    if (pending != null && enabledAdapter != null)
                    {
                        // 必须检查系统 NSI 实际的 IsDhcpEnabled，不能只看离线时从注册表回填的 curDhcp
                        bool actualDhcp = false;
                        try { actualDhcp = enabledAdapter.GetIPProperties().GetIPv4Properties().IsDhcpEnabled; } catch { }
                        string[] cur = ReadAdapterIpv4Config(enabledAdapter, out _, out bool curUse2Ip, out _);
                        if (!IsAdapterMatched(pending, cur, actualDhcp, curUse2Ip))
                        {
                            pending.IsEnabled = true;
                            pending.IsConnected = enabledAdapter.OperationalStatus == OperationalStatus.Up;
                            pending.InterfaceIndex = GetIpv4InterfaceIndex(enabledAdapter);
                            pending.LastUseDhcp = actualDhcp;
                            pending.LastUse2Ip = curUse2Ip;
                            if (!pending.UseDhcp || IsUsableIpv4(cur[1]))
                                pending.LastArray = cur;
                            AddMessage("正在同步网卡停用期间修改的配置...");
                            await Task.Run(() => ApplyNetworkConfigBackgroundAsync(pending));
                        }
                    }
                }

                ShowCurrentAdapterState();

                if (isEnableAction)
                    MessageBox.Show(powerResult.Value ? "开启网卡成功!" : "开启网卡失败!");
                else
                    MessageBox.Show(powerResult.Value ? "禁用网卡成功!" : "禁用网卡失败!");
            }
            finally
            {
                Button_TurnCardOnOff.IsEnabled = true;
            }
        }

        private async void Button_ChangeCardName_Click(object sender, RoutedEventArgs e)
        {
            string newName = ComboBox_NetCard.Text?.Trim();
            if (string.IsNullOrEmpty(_nicName) || string.IsNullOrEmpty(newName))
            {
                MessageBox.Show("网卡名字不能为空！");
                return;
            }

            string cmd = $"interface set interface name=\"{_nicName}\" newname=\"{newName}\"";
            AddMessage("netsh " + cmd);
            bool ok = await Task.Run(() => RunNetshCommand(cmd));
            if (ok)
            {
                _nicDefaultName = newName;
                await Task.Delay(300);
            }
            await RefreshNetworkListAsync();
        }

        private async void Button_FindRouting_Click(object sender, RoutedEventArgs e)
        {
            AddMessage("目的地址  \t掩码\t\t下一跳\t\t接口\t代价");
            string lines = await Task.Run(() =>
            {
                var sb = new StringBuilder();
                try
                {
                    using (var routeClass = new ManagementClass("Win32_IP4RouteTable"))
                    using (var routeColl = routeClass.GetInstances())
                    {
                        foreach (ManagementObject mor in routeColl.Cast<ManagementObject>())
                        {
                            using (mor)
                            {
                                string dest = mor["Destination"]?.ToString() ?? "";
                                string mask = mor["Mask"]?.ToString() ?? "";
                                string hop = mor["NextHop"]?.ToString() ?? "";
                                sb.Append(dest).Append(dest.Length < 9 ? "\t\t" : "\t");
                                sb.Append(mask).Append(mask.Length < 9 ? "\t\t" : "\t");
                                sb.Append(hop).Append(hop.Length < 9 ? "\t\t" : "\t");
                                sb.Append(mor["InterfaceIndex"]).Append('\t').AppendLine(mor["Metric1"]?.ToString());
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    sb.AppendLine("查询路由表出错: " + ex.Message);
                }
                return sb.ToString();
            });
            if (!string.IsNullOrEmpty(lines))
                AddMessage(lines.TrimEnd('\r', '\n'));
            AddMessage("-------------------------------------------------------");
        }

        private async void Botton_RandomMAC_Click(object sender, RoutedEventArgs e)
        {
            byte[] macBytes = new byte[6];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(macBytes);
            }
            // 清零多播位(bit0=0)并置位本地管理位(bit1=1)，确保单播LAA合法且兼容无线网卡
            macBytes[0] = (byte)((macBytes[0] & 0xFC) | 0x02);
            await ChangeMacAddressAsync(BitConverter.ToString(macBytes).Replace("-", ""));
        }

        private async void Botton_ManualMAC_Click(object sender, RoutedEventArgs e)
        {
            string mac = TextBox_MAC.Text.Trim();
            if (!MacRegex.IsMatch(mac))
            {
                MessageBox.Show("输入的MAC地址不合法，本次更改无效");
                return;
            }
            await ChangeMacAddressAsync(mac.ToUpperInvariant());
        }

        private async void Botton_DefaultMAC_Click(object sender, RoutedEventArgs e)
        {
            await ChangeMacAddressAsync("");
        }

        private async Task ApplyMtuAsync(int mtuValue)
        {
            if (string.IsNullOrEmpty(_nicName))
            {
                MessageBox.Show("请先选择有效的网卡！");
                return;
            }

            string ipv4Cmd = $"interface ipv4 set subinterface \"{_nicName}\" mtu={mtuValue} store=persistent";
            string ipv6Cmd = $"interface ipv6 set subinterface \"{_nicName}\" mtu={mtuValue} store=persistent";
            AddMessage("netsh " + ipv4Cmd);
            AddMessage("netsh " + ipv6Cmd);

            await Task.Run(() =>
            {
                RunNetshCommand(ipv4Cmd);
                RunNetshCommand(ipv6Cmd, logFailure: false); // 兼容已禁用 IPv6 的系统
            });

            ShowCurrentAdapterState();
        }

        private async void Botton_ManualMTU_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TextBox_MTU.Text, out int mtuValue))
            {
                MessageBox.Show("请输入一个有效的整数作为 MTU 值。");
                return;
            }
            if (mtuValue < 64 || mtuValue > 9600)
            {
                MessageBox.Show("MTU 值必须在 64 到 9600 之间。");
                return;
            }
            await ApplyMtuAsync(mtuValue);
        }

        private async void Botton_DefaultMTU_Click(object sender, RoutedEventArgs e)
        {
            await ApplyMtuAsync(1500);
        }

        private void Botton_Cping_Click(object sender, RoutedEventArgs e)
        {
            CPing cpingWindow = new CPing
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            cpingWindow.TextBoxCping.Text = TextBox_IP1.Text;
            cpingWindow.ShowDialog();
        }

        private void Botton_PortScan_Click(object sender, RoutedEventArgs e)
        {
            PortScan portScanWindow = new PortScan
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            portScanWindow.TextBoxTargetIp.Text = TextBox_IP1.Text;
            portScanWindow.ShowDialog();
        }

        private async void CheckBox_VirtualCard_Checked(object sender, RoutedEventArgs e)
        {
            _showVirtualCard = true;
            await RefreshNetworkListAsync();
        }

        private async void CheckBox_VirtualCard_Unchecked(object sender, RoutedEventArgs e)
        {
            _showVirtualCard = false;
            await RefreshNetworkListAsync();
        }

        private void CheckBox_DHCP_Checked(object sender, RoutedEventArgs e)
        {
            _useDhcp = true;
            ChangeUI();
        }

        private void CheckBox_DHCP_Unchecked(object sender, RoutedEventArgs e)
        {
            _useDhcp = false;
            ChangeUI();
        }

        private void CheckBox_Enable2IP_Checked(object sender, RoutedEventArgs e)
        {
            _use2Ip = true;
            ChangeUI();
        }

        private void CheckBox_Enable2IP_Unchecked(object sender, RoutedEventArgs e)
        {
            _use2Ip = false;
            ChangeUI();
        }

        private void ShowCurrentAdapterState()
        {
            SelectNetCard();
            ChangeUI();
            _historyCurrentIndex = _historyRecords.Count;
        }

        private void Botton_RefreshConfig_Click(object sender, RoutedEventArgs e)
        {
            ShowCurrentAdapterState();
            if (_historyRecords.Count > 0)
            {
                AddMessage("历史记录已切到最新，序号: " + _historyCurrentIndex);
            }
        }

        private async void Botton_ApplyConfig_Click(object sender, RoutedEventArgs e)
        {
            await ExecuteApplyConfigAsync();
        }

        private void Botton_PreventIP_Click(object sender, RoutedEventArgs e)
        {
            if (_historyRecords.Count == 0)
            {
                MessageBox.Show("还没有历史记录");
                return;
            }
            if (_historyCurrentIndex > _historyRecords.Count)
                _historyCurrentIndex = _historyRecords.Count;

            if (_historyCurrentIndex > 0)
            {
                _historyCurrentIndex--;
                DisplayHistoryRecord(_historyRecords[_historyCurrentIndex]);
                AddMessage("显示前一条历史记录，序号: " + _historyCurrentIndex);
            }
            else
            {
                DisplayHistoryRecord(_historyRecords[0]);
                AddMessage("显示前一条历史记录，序号: " + _historyCurrentIndex);
                MessageBox.Show("没有更多历史记录了");
            }
        }

        private void Botton_NextIP_Click(object sender, RoutedEventArgs e)
        {
            if (_historyRecords.Count == 0)
            {
                MessageBox.Show("还没有历史记录");
                return;
            }
            if (_historyCurrentIndex < _historyRecords.Count - 1)
            {
                _historyCurrentIndex++;
                DisplayHistoryRecord(_historyRecords[_historyCurrentIndex]);
                AddMessage("显示后一条历史记录，序号: " + _historyCurrentIndex);
            }
            else if (_historyCurrentIndex == _historyRecords.Count - 1)
            {
                ShowCurrentAdapterState();
                AddMessage("已切到当前实际IP和状态，序号: " + _historyCurrentIndex);
            }
            else
            {
                ShowCurrentAdapterState();
                AddMessage("已是当前实际IP和状态，序号: " + _historyCurrentIndex);
                MessageBox.Show("已是当前实际IP和状态");
            }
        }

        private void ComboBox_NetCard_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            string newSelection = ComboBox_NetCard.SelectedItem as string;
            if (string.IsNullOrEmpty(newSelection) || newSelection == _lastNetCardSelection)
                return;

            _lastNetCardSelection = newSelection;
            ShowCurrentAdapterState();
        }

        private bool TryGetSelectedScheme(out string name, out NetConfig config)
        {
            name = ListBox_FangAn.SelectedItem?.ToString();
            config = null;
            return !string.IsNullOrEmpty(name) && _netConfigDict.TryGetValue(name, out config);
        }

        private void ListBox_FangAn_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!TryGetSelectedScheme(out string name, out NetConfig config))
                return;

            AddMessage($"========== 方案：{name} ==========");
            if (!string.IsNullOrEmpty(config.IP1)) AddMessage("IP1 地址\t\t" + config.IP1);
            if (!string.IsNullOrEmpty(config.Mask1)) AddMessage("IP1 掩码\t\t" + config.Mask1);
            if (!string.IsNullOrEmpty(config.Gateway)) AddMessage("网关地址\t" + config.Gateway);
            if (!string.IsNullOrEmpty(config.DNS1)) AddMessage("DNS1地址\t" + config.DNS1);
            if (!string.IsNullOrEmpty(config.DNS2)) AddMessage("DNS2地址\t" + config.DNS2);
            if (!string.IsNullOrEmpty(config.IP2)) AddMessage("IP2 地址\t\t" + config.IP2);
            if (!string.IsNullOrEmpty(config.Mask2)) AddMessage("IP2 掩码\t\t" + config.Mask2);
        }

        private void Botton_SaveFangAn_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetSelectedScheme(out _, out NetConfig config))
                return;

            MessageBoxResult af = MessageBox.Show(
                "确定用当前界面的IP覆盖选中的配置方案?\n\n你可以鼠标右键方案栏新建一个全新方案",
                "已有方案覆盖确认",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Information);
            if (af == MessageBoxResult.OK)
            {
                string[] fields =
                {
                    TextBox_IP1.Text.Trim(), TextBox_Mask1.Text.Trim(), TextBox_GateWay.Text.Trim(),
                    TextBox_DNS1.Text.Trim(), TextBox_DNS2.Text.Trim(),
                    _use2Ip ? TextBox_IP2.Text.Trim() : "",
                    _use2Ip ? TextBox_Mask2.Text.Trim() : ""
                };
                if (fields.Any(f => f.IndexOfAny(new[] { '#', '|' }) >= 0))
                {
                    MessageBox.Show("配置字段中不能包含 '#' 或 '|' 字符！");
                    return;
                }
                config.IP1 = fields[0];
                config.Mask1 = fields[1];
                config.Gateway = fields[2];
                config.DNS1 = fields[3];
                config.DNS2 = fields[4];
                config.IP2 = fields[5];
                config.Mask2 = fields[6];
                SaveConfig();
            }
            else
            {
                ListBox_FangAn.UnselectAll();
            }
        }

        private async void FanAn_MenuItem_Apply_Click(object sender, EventArgs e)
        {
            if (!IpClass.IsElevated)
                return;

            if (!TryGetSelectedScheme(out _, out NetConfig config))
                return;

            AddMessage("已选择" + config.Name + "\r\n");
            CheckBox_DHCP.IsChecked = false;
            TextBox_IP1.Text = config.IP1;
            TextBox_Mask1.Text = config.Mask1;
            TextBox_GateWay.Text = config.Gateway;
            TextBox_DNS1.Text = config.DNS1;
            TextBox_DNS2.Text = config.DNS2;
            CheckBox_Enable2IP.IsChecked = config.IP2 != "" && config.Mask2 != "";
            TextBox_IP2.Text = config.IP2;
            TextBox_Mask2.Text = config.Mask2;

            await ExecuteApplyConfigAsync();
        }

        private string EnsureUniqueSchemeName(string baseName)
        {
            if (!_netConfigDict.ContainsKey(baseName))
                return baseName;

            int suffix = 1;
            string candidate;
            do
            {
                candidate = $"{baseName}_{suffix}";
                suffix++;
            } while (_netConfigDict.ContainsKey(candidate));
            return candidate;
        }

        private string BuildDefaultSchemeName(string ip1, string mask1)
        {
            string ip = ip1?.Trim() ?? "";
            int prefixLen = NetValidation.GetMaskPrefixLength(mask1);
            string baseName;
            if (NetValidation.IsValidIPv4(ip) && prefixLen > 0)
                baseName = $"{ip}/{prefixLen}";
            else if (!string.IsNullOrEmpty(ip) && ip.IndexOfAny(new[] { '#', '|' }) < 0)
                baseName = ip;
            else
                baseName = "新方案";
            return EnsureUniqueSchemeName(baseName);
        }

        private string ResolveConflictSchemeName(string requestedName)
        {
            string finalName = EnsureUniqueSchemeName(requestedName);
            if (finalName != requestedName)
                AddMessage($"方案名 \"{requestedName}\" 已存在，已自动重命名为 \"{finalName}\"");
            return finalName;
        }

        private void FanAn_MenuItem_Edit_Click(object sender, EventArgs e)
        {
            if (!TryGetSelectedScheme(out string name, out NetConfig existingScheme))
                return;

            EditSchemeWindow editWindow = new EditSchemeWindow(existingScheme);
            if (editWindow.ShowDialog() == true)
            {
                NetConfig updatedScheme = editWindow.Scheme;
                if (updatedScheme.Name != name)
                {
                    updatedScheme.Name = ResolveConflictSchemeName(updatedScheme.Name);
                    _netConfigDict.Remove(name);
                }
                _netConfigDict[updatedScheme.Name] = updatedScheme;
                SaveConfig();
                ReadConfig();
            }
        }

        private void FanAn_MenuItem_Refer_Click(object sender, EventArgs e)
        {
            if (!TryGetSelectedScheme(out _, out NetConfig config))
                return;

            CheckBox_DHCP.IsChecked = false;
            TextBox_IP1.Text = config.IP1;
            TextBox_Mask1.Text = config.Mask1;
            TextBox_GateWay.Text = config.Gateway;
            TextBox_DNS1.Text = config.DNS1;
            TextBox_DNS2.Text = config.DNS2;
            TextBox_IP2.Text = config.IP2;
            TextBox_Mask2.Text = config.Mask2;
            CheckBox_Enable2IP.IsChecked = config.IP2 != "" && config.Mask2 != "";
            SetColor(BrushYellow, true); // 写在后面，因为更改 CheckBox 会触发 ChangeUI()
        }

        private void FanAn_MenuItem_New_Click(object sender, EventArgs e)
        {
            string ip1 = TextBox_IP1.Text.Trim();
            string mask1 = TextBox_Mask1.Text.Trim();
            var defaultConfig = new NetConfig
            {
                Name = BuildDefaultSchemeName(ip1, mask1),
                IP1 = ip1,
                Mask1 = mask1,
                Gateway = TextBox_GateWay.Text.Trim(),
                DNS1 = TextBox_DNS1.Text.Trim(),
                DNS2 = TextBox_DNS2.Text.Trim(),
                IP2 = _use2Ip ? TextBox_IP2.Text.Trim() : "",
                Mask2 = _use2Ip ? TextBox_Mask2.Text.Trim() : ""
            };

            EditSchemeWindow editWindow = new EditSchemeWindow(defaultConfig);
            if (editWindow.ShowDialog() == true)
            {
                NetConfig newScheme = editWindow.Scheme;
                newScheme.Name = ResolveConflictSchemeName(newScheme.Name);
                _netConfigDict.Add(newScheme.Name, newScheme);
                SaveConfig();
                ReadConfig();
            }
        }

        private void FanAn_MenuItem_Delete_Click(object sender, EventArgs e)
        {
            if (!TryGetSelectedScheme(out string name, out _))
                return;

            _netConfigDict.Remove(name);
            SaveConfig();
            ReadConfig();
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 动态调整窗口高度以保持宽高比
            UiHelper.KeepAspectRatio(this, e, AspectRatio);
        }
    }
}
