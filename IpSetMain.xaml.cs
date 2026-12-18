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

        private static string GetWmiAdapterDescription(string netConnectionId)
        {
            if (string.IsNullOrEmpty(netConnectionId))
                return null;
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT NetConnectionID, Description FROM Win32_NetworkAdapter"))
                using (var collection = searcher.Get())
                {
                    foreach (ManagementObject mo in collection.Cast<ManagementObject>())
                    {
                        using (mo)
                        {
                            if (mo["NetConnectionID"]?.ToString() == netConnectionId)
                                return mo["Description"]?.ToString() ?? "";
                        }
                    }
                }
            }
            catch { }
            return null;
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
                string wmiDesc = GetWmiAdapterDescription(selectedName);
                if (wmiDesc == null)
                {
                    _ = RefreshNetworkListAsync();
                    MessageBox.Show("网卡名字不正确，已重新刷新网卡信息，选择的网卡可能变了，请重新选择...");
                    return;
                }

                _nicName = selectedName;
                this.Title = "修改器  " + wmiDesc + (IpClass.IsElevated ? "" : " （已禁用部分按钮，完整功能请用管理员身份运行）");
                ClearIpInputs();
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
            TextBox_IP1.Text = cfg[1];
            TextBox_Mask1.Text = cfg[2];
            TextBox_GateWay.Text = cfg[3];
            TextBox_DNS1.Text = cfg[4];
            TextBox_DNS2.Text = cfg[5];
            TextBox_IP2.Text = cfg[6];
            TextBox_Mask2.Text = cfg[7];
        }

        private static string[] ReadAdapterIpv4Config(NetworkInterface adapter, out bool useDhcp, out bool use2Ip, out int mtu)
        {
            var cfg = new string[9];
            for (int i = 0; i < cfg.Length; i++) cfg[i] = "";
            cfg[0] = "false";
            cfg[8] = "false";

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

            var ipv4List = new List<UnicastIPAddressInformation>();
            foreach (UnicastIPAddressInformation ipadd in ip.UnicastAddresses)
            {
                if (ipadd.Address != null && ipadd.Address.AddressFamily == AddressFamily.InterNetwork)
                    ipv4List.Add(ipadd);
            }

            if (useDhcp)
            {
                // DHCP 与静态第二 IP 共存时，优先把 DHCP 租约地址识别为 IP1，Manual 地址识别为 IP2
                UnicastIPAddressInformation primary = ipv4List.FirstOrDefault(u => u.PrefixOrigin == PrefixOrigin.Dhcp)
                    ?? ipv4List.FirstOrDefault(u => u.PrefixOrigin != PrefixOrigin.Manual);
                UnicastIPAddressInformation secondary = ipv4List.FirstOrDefault(u => u != primary && u.PrefixOrigin == PrefixOrigin.Manual)
                    ?? ipv4List.FirstOrDefault(u => u != primary);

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
            }
            else
            {
                if (ipv4List.Count >= 1)
                {
                    cfg[1] = ipv4List[0].Address.ToString();
                    cfg[2] = ipv4List[0].IPv4Mask?.ToString() ?? "";
                }
                if (ipv4List.Count >= 2)
                {
                    use2Ip = true;
                    cfg[6] = ipv4List[1].Address.ToString();
                    cfg[7] = ipv4List[1].IPv4Mask?.ToString() ?? "";
                    cfg[8] = "true";
                }
            }

            foreach (GatewayIPAddressInformation gateway in ip.GatewayAddresses)
            {
                if (gateway.Address != null && gateway.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    cfg[3] = gateway.Address.ToString();
                    break;
                }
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

            return cfg;
        }

        private void ClearIpInputs()
        {
            TextBox_IP1.Text = "";
            TextBox_Mask1.Text = "";
            TextBox_IP2.Text = "";
            TextBox_Mask2.Text = "";
            TextBox_GateWay.Text = "";
            TextBox_DNS1.Text = "";
            TextBox_DNS2.Text = "";
        }

        // 在 UI 线程采集当前网卡历史状态及待应用配置，随后后台执行互不阻塞
        private bool TryBuildApplyContext(out ApplyContext ctx)
        {
            ctx = null;
            string selectedName = ComboBox_NetCard.SelectedValue as string;
            NetworkInterface adapter = FindNetworkInterfaceByName(selectedName);
            if (adapter == null)
            {
                MessageBox.Show("保存历史IP信息不成功，请刷新网卡信息后再尝试（或确认网卡已启用）");
                return false;
            }

            string[] lastArray = ReadAdapterIpv4Config(adapter, out bool lastUseDhcp, out bool lastUse2Ip, out _);
            int ifIndex = -1;
            try { ifIndex = adapter.GetIPProperties().GetIPv4Properties().Index; } catch { }

            ctx = new ApplyContext
            {
                NicName = adapter.Name,
                AdapterId = adapter.Id,
                InterfaceIndex = ifIndex,
                UseDhcp = _useDhcp,
                Use2Ip = _use2Ip,
                LastUseDhcp = lastUseDhcp,
                LastUse2Ip = lastUse2Ip,
                LastArray = lastArray
            };

            if (!_useDhcp)
            {
                ctx.IP1 = TextBox_IP1.Text.Trim();
                ctx.Mask1 = TextBox_Mask1.Text.Trim();
                ctx.Gateway = TextBox_GateWay.Text.Trim();
                ctx.DNS1 = TextBox_DNS1.Text.Trim();
                ctx.DNS2 = TextBox_DNS2.Text.Trim();
                ctx.IP2 = _use2Ip ? TextBox_IP2.Text.Trim() : "";
                ctx.Mask2 = _use2Ip ? TextBox_Mask2.Text.Trim() : "";

                string err = NetValidation.ValidateSchemeInputs(
                    ctx.IP1, ctx.Mask1, ctx.Gateway, ctx.DNS1, ctx.DNS2,
                    ctx.Use2Ip, ctx.IP2, ctx.Mask2, checkFirstOctet: true);
                if (err != null)
                {
                    MessageBox.Show(err);
                    AddMessage("配置校验失败: " + err);
                    AddMessage("-----------需要修改的IP不符合规范,更改IP不成功-----------");
                    return false;
                }
            }
            else if (_use2Ip)
            {
                ctx.IP2 = TextBox_IP2.Text.Trim();
                ctx.Mask2 = TextBox_Mask2.Text.Trim();

                string err = null;
                if (!NetValidation.IsValidIPv4(ctx.IP2, checkFirstOctet: true))
                    err = "无效的第二IP地址: " + ctx.IP2;
                else if (!NetValidation.IsValidMask(ctx.Mask2))
                    err = "无效的第二网络掩码: " + ctx.Mask2;
                else if (!string.IsNullOrEmpty(lastArray[1]) && string.Equals(ctx.IP2, lastArray[1], StringComparison.Ordinal))
                    err = "第二IP与当前DHCP主IP地址不能相同！";

                if (err != null)
                {
                    MessageBox.Show(err);
                    AddMessage("配置校验失败: " + err);
                    AddMessage("-----------需要修改的IP不符合规范,更改IP不成功-----------");
                    return false;
                }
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
                    {
                        string cmd = $"interface ipv4 delete address \"{ctx.NicName}\" {ctx.LastArray[6]}";
                        AddMessage("netsh " + cmd);
                        allOk &= RunNetshCommand(cmd);
                    }
                }
                else if (mask2Changed && !TryUpdateMaskInPlace(ctx.InterfaceIndex, ctx.IP2, ctx.Mask2))
                {
                    string delCmd = $"interface ipv4 delete address \"{ctx.NicName}\" {ctx.LastArray[6]}";
                    AddMessage("netsh " + delCmd);
                    allOk &= RunNetshCommand(delCmd);
                    ip2Changed = true; // 触发下方重新添加
                }
            }

            if (ctx.Use2Ip && (primaryReset || !ctx.LastUse2Ip || ip2Changed) && !string.IsNullOrEmpty(ctx.IP2) && !string.IsNullOrEmpty(ctx.Mask2))
            {
                if (ctx.UseDhcp)
                {
                    // 允许 DHCP 与静态辅助 IP 共存（Win10 1703+ / Win11），避免改动主 DHCP 连接
                    string coexCmd = $"interface ipv4 set interface interface=\"{ctx.NicName}\" dhcpstaticipcoexistence=enabled";
                    AddMessage("netsh " + coexCmd);
                    allOk &= RunNetshCommand(coexCmd);
                }

                string cmd = $"interface ipv4 add address \"{ctx.NicName}\" {ctx.IP2} {ctx.Mask2}";
                AddMessage("netsh " + cmd);
                allOk &= RunNetshCommand(cmd);
            }

            return allOk;
        }

        // 纯后台执行网卡 IP/DNS 修改（IP不变时仅局部修改掩码/网关/DNS，不断开现有TCP连接与服务）
        private async Task<bool> ApplyNetworkConfigBackgroundAsync(ApplyContext ctx)
        {
            bool allOk = true;
            if (ctx.UseDhcp)
            {
                if (!ctx.LastUseDhcp)
                {
                    string addrCmd = $"interface ip set address name=\"{ctx.NicName}\" source=dhcp";
                    string dnsCmd = $"interface ip set dns name=\"{ctx.NicName}\" source=dhcp";
                    AddMessage("netsh " + addrCmd);
                    AddMessage("netsh " + dnsCmd);
                    allOk &= RunNetshCommand(addrCmd);
                    allOk &= RunNetshCommand(dnsCmd);

                    if (allOk)
                    {
                        var sw = Stopwatch.StartNew();
                        while (sw.ElapsedMilliseconds < 15000)
                        {
                            var adapter = FindNetworkInterfaceByName(ctx.NicName);
                            if (adapter != null)
                            {
                                bool isDhcp = false;
                                try { isDhcp = adapter.GetIPProperties().GetIPv4Properties().IsDhcpEnabled; } catch { }
                                if (isDhcp && HasValidIpv4(adapter))
                                    break;
                                if (adapter.OperationalStatus != OperationalStatus.Up && isDhcp && sw.ElapsedMilliseconds >= 1500)
                                    break;
                            }
                            await Task.Delay(500);
                        }
                    }
                }

                if (allOk)
                {
                    allOk &= ApplySecondaryIp(ctx, primaryReset: !ctx.LastUseDhcp);
                    if (allOk && (ctx.Use2Ip || ctx.LastUse2Ip))
                    {
                        var sw = Stopwatch.StartNew();
                        while (sw.ElapsedMilliseconds < 1500)
                        {
                            var adapter = FindNetworkInterfaceByName(ctx.NicName);
                            if (adapter != null)
                            {
                                string[] cur = ReadAdapterIpv4Config(adapter, out bool curDhcp, out bool curUse2Ip, out _);
                                if (curDhcp && curUse2Ip == ctx.Use2Ip && (!ctx.Use2Ip || (cur[6] == ctx.IP2 && cur[7] == ctx.Mask2)))
                                    break;
                            }
                            await Task.Delay(150);
                        }
                    }
                }
                return allOk;
            }

            bool ip1Changed = ctx.LastUseDhcp || ctx.IP1 != ctx.LastArray[1];
            bool mask1Changed = ctx.Mask1 != ctx.LastArray[2];
            bool gwChanged = ctx.Gateway != ctx.LastArray[3];
            bool primaryReset = ip1Changed;

            if (ip1Changed)
            {
                // IP1 本身改变（或 DHCP 转静态）：重置主地址
                string cmd = string.IsNullOrEmpty(ctx.Gateway)
                    ? $"interface ipv4 set address \"{ctx.NicName}\" static {ctx.IP1} {ctx.Mask1}"
                    : $"interface ipv4 set address \"{ctx.NicName}\" static {ctx.IP1} {ctx.Mask1} {ctx.Gateway}";
                AddMessage("netsh " + cmd);
                allOk &= RunNetshCommand(cmd);
            }
            else
            {
                // IP1 未变：尽量原地更新掩码与网关，避免触发 DAD 断开现有 TCP 连接与服务
                if (mask1Changed)
                {
                    if (TryUpdateMaskInPlace(ctx.InterfaceIndex, ctx.IP1, ctx.Mask1))
                    {
                        AddMessage($"原地更新掩码为 {ctx.Mask1}（保留现有TCP连接）");
                    }
                    else
                    {
                        primaryReset = true;
                        string cmd = string.IsNullOrEmpty(ctx.Gateway)
                            ? $"interface ipv4 set address \"{ctx.NicName}\" static {ctx.IP1} {ctx.Mask1}"
                            : $"interface ipv4 set address \"{ctx.NicName}\" static {ctx.IP1} {ctx.Mask1} {ctx.Gateway}";
                        AddMessage("netsh " + cmd);
                        allOk &= RunNetshCommand(cmd);
                    }
                }

                if (!primaryReset && gwChanged)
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
                        }
                        else
                        {
                            if (!string.IsNullOrEmpty(ctx.LastArray[3]))
                                RunNetshCommand($"interface ipv4 delete route 0.0.0.0/0 \"{ctx.NicName}\" {ctx.LastArray[3]}", logFailure: false);
                            string cmd = $"interface ipv4 add route 0.0.0.0/0 \"{ctx.NicName}\" {ctx.Gateway}";
                            AddMessage("netsh " + cmd);
                            allOk &= RunNetshCommand(cmd);
                        }
                    }
                    else if (!string.IsNullOrEmpty(ctx.LastArray[3]))
                    {
                        string cmd = $"interface ipv4 delete route 0.0.0.0/0 \"{ctx.NicName}\" {ctx.LastArray[3]}";
                        AddMessage("netsh " + cmd);
                        allOk &= RunNetshCommand(cmd);
                    }
                }
            }

            // 第二 IP：若主地址已重建则只需重新添加 IP2；否则原地改掩码或先删旧 IP2 再添新 IP2
            allOk &= ApplySecondaryIp(ctx, primaryReset);

            // DNS 修改：优先单次 WMI 调用（毫秒级，不影响现有连接），失败再回退 netsh
            if (ctx.LastUseDhcp || ctx.DNS1 != ctx.LastArray[4] || ctx.DNS2 != ctx.LastArray[5])
            {
                string[] dnsList = null;
                if (!string.IsNullOrEmpty(ctx.DNS1))
                    dnsList = string.IsNullOrEmpty(ctx.DNS2) ? new[] { ctx.DNS1 } : new[] { ctx.DNS1, ctx.DNS2 };

                if (InvokeWmiNetConfig(ctx.AdapterId, "SetDNSServerSearchOrder", p => p["DNSServerSearchOrder"] = dnsList))
                {
                    AddMessage(dnsList == null ? "已清空静态DNS（保留现有TCP连接）" : $"已更新DNS为 {string.Join(", ", dnsList)}（保留现有TCP连接）");
                }
                else
                {
                    if (!string.IsNullOrEmpty(ctx.DNS1))
                    {
                        string cmd = $"interface ipv4 set dns \"{ctx.NicName}\" static {ctx.DNS1} register=primary";
                        AddMessage("netsh " + cmd);
                        allOk &= RunNetshCommand(cmd);
                    }
                    else
                    {
                        string cmd = $"interface ipv4 delete dns \"{ctx.NicName}\" all";
                        AddMessage("netsh " + cmd);
                        allOk &= RunNetshCommand(cmd);
                    }

                    if (!string.IsNullOrEmpty(ctx.DNS2))
                    {
                        string cmd = $"interface ipv4 add dns \"{ctx.NicName}\" {ctx.DNS2}";
                        AddMessage("netsh " + cmd);
                        allOk &= RunNetshCommand(cmd);
                    }
                }
            }

            // 等待配置同步到系统网络接口：IP未变时最多等 1.5 秒（通常 0~150ms 即完成），IP改变时最多等 10 秒
            if (allOk && !string.IsNullOrEmpty(ctx.IP1))
            {
                int maxWaitMs = primaryReset ? 10000 : 1500;
                var sw = Stopwatch.StartNew();
                while (true)
                {
                    var adapter = FindNetworkInterfaceByName(ctx.NicName);
                    if (adapter != null)
                    {
                        string[] cur = ReadAdapterIpv4Config(adapter, out bool curDhcp, out bool curUse2Ip, out _);
                        bool matched = !curDhcp
                            && cur[1] == ctx.IP1 && cur[2] == ctx.Mask1 && cur[3] == ctx.Gateway
                            && cur[4] == ctx.DNS1 && cur[5] == ctx.DNS2
                            && curUse2Ip == ctx.Use2Ip
                            && (!ctx.Use2Ip || (cur[6] == ctx.IP2 && cur[7] == ctx.Mask2));
                        if (matched)
                            break;
                        if (adapter.OperationalStatus != OperationalStatus.Up && sw.ElapsedMilliseconds >= 1000)
                            break;
                    }
                    if (sw.ElapsedMilliseconds >= maxWaitMs)
                        break;
                    await Task.Delay(150);
                }
            }

            return allOk;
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

                // 若启用了 DHCP 且刚重启完尚未拿到有效 IP，再短等并刷新一次 IP 显示
                if (_nicEnable && _useDhcp && string.IsNullOrEmpty(TextBox_IP1.Text))
                {
                    for (int i = 0; i < 10; i++)
                    {
                        await Task.Delay(500);
                        var adapter = FindNetworkInterfaceByName(cardName);
                        if (adapter != null && HasValidIpv4(adapter))
                        {
                            ShowCurrentAdapterState();
                            break;
                        }
                    }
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

        private void RestartAdapter(string cardName)
        {
            if (InvokeWmiAdapterPower(cardName, false) != true)
                RunNetshCommand($"interface set interface name=\"{cardName}\" admin=disabled", logFailure: false);
            System.Threading.Thread.Sleep(1000);
            if (InvokeWmiAdapterPower(cardName, true) != true)
                RunNetshCommand($"interface set interface name=\"{cardName}\" admin=enabled", logFailure: false);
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
                                manage.InvokeMethod(enable ? "Enable" : "Disable", null);
                                return true;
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
                    var sw = Stopwatch.StartNew();
                    int maxWaitMs = isEnableAction ? 8000 : 4000;
                    while (sw.ElapsedMilliseconds < maxWaitMs)
                    {
                        await Task.Delay(500);
                        var adapter = FindNetworkInterfaceByName(cardName);
                        if (isEnableAction)
                        {
                            if (adapter != null && (HasValidIpv4(adapter) || sw.ElapsedMilliseconds >= 3000))
                                break;
                        }
                        else if (adapter == null)
                        {
                            break;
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
