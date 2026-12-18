using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace myipset
{
    public static class IpClass
    {
        // 标记应用是否以管理员权限运行
        public static bool IsElevated = false;
    }

    public static class NetValidation
    {
        public static bool IsValidIPv4(string ip, bool checkFirstOctet = false)
        {
            if (string.IsNullOrWhiteSpace(ip))
                return false;
            if (!IPAddress.TryParse(ip.Trim(), out IPAddress address) || address.AddressFamily != AddressFamily.InterNetwork)
                return false;
            if (checkFirstOctet)
            {
                byte first = address.GetAddressBytes()[0];
                if (first < 1 || first > 223)
                    return false;
            }
            return true;
        }

        public static uint IpToUInt32(IPAddress addr)
        {
            byte[] b = addr.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        public static bool IsValidMask(string mask)
        {
            if (string.IsNullOrWhiteSpace(mask))
                return false;
            if (!IPAddress.TryParse(mask.Trim(), out IPAddress subnet) || subnet.AddressFamily != AddressFamily.InterNetwork)
                return false;
            uint maskValue = IpToUInt32(subnet);
            if (maskValue == 0)
                return false;
            // 连续高位1后全为0等价于 (~maskValue + 1) 是2的幂
            uint inverted = ~maskValue;
            return (inverted & (inverted + 1)) == 0;
        }

        public static int GetMaskPrefixLength(string mask)
        {
            if (!IsValidMask(mask))
                return -1;
            uint maskVal = IpToUInt32(IPAddress.Parse(mask.Trim()));
            int prefixLen = 0;
            while ((maskVal & 0x80000000u) != 0)
            {
                prefixLen++;
                maskVal <<= 1;
            }
            return prefixLen;
        }

        public static string GetNetSegment(string ipAddress, string subnetMask)
        {
            byte[] ip = IPAddress.Parse(ipAddress.Trim()).GetAddressBytes();
            byte[] sub = IPAddress.Parse(subnetMask.Trim()).GetAddressBytes();
            for (int i = 0; i < ip.Length; i++)
            {
                ip[i] = (byte)(ip[i] & sub[i]);
            }
            return new IPAddress(ip).ToString();
        }

        public static bool IsInSameSubnet(IPAddress address, IPAddress subnetAddress, IPAddress subnetMask)
        {
            if (address == null || subnetAddress == null || subnetMask == null)
                return false;
            byte[] a = address.GetAddressBytes();
            byte[] s = subnetAddress.GetAddressBytes();
            byte[] m = subnetMask.GetAddressBytes();
            if (a.Length != s.Length || a.Length != m.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                if ((a[i] & m[i]) != (s[i] & m[i]))
                    return false;
            }
            return true;
        }

        public static string ValidateSchemeInputs(
            string ip1, string mask1, string gateway,
            string dns1, string dns2,
            bool enable2Ip, string ip2, string mask2,
            bool checkFirstOctet = true)
        {
            if (!IsValidIPv4(ip1, checkFirstOctet))
                return "无效的IP地址 (IP1): " + ip1;
            if (!IsValidMask(mask1))
                return "无效的网络掩码 (Mask1): " + mask1;
            if (!string.IsNullOrWhiteSpace(gateway) && !IsValidIPv4(gateway, checkFirstOctet))
                return "无效的网关IP地址: " + gateway;
            if (!string.IsNullOrWhiteSpace(dns1) && !IsValidIPv4(dns1, checkFirstOctet))
                return "无效的DNS地址 (DNS1): " + dns1;

            if (!string.IsNullOrWhiteSpace(dns2))
            {
                if (string.IsNullOrWhiteSpace(dns1))
                    return "设置了第二DNS地址，首选DNS地址必须不为空！";
                if (!IsValidIPv4(dns2, checkFirstOctet))
                    return "无效的第二DNS地址 (DNS2): " + dns2;
            }

            if (enable2Ip)
            {
                if (!IsValidIPv4(ip2, checkFirstOctet))
                    return "无效的第二IP地址: " + ip2;
                if (!IsValidMask(mask2))
                    return "无效的第二网络掩码: " + mask2;
                if (string.Equals(ip1.Trim(), ip2.Trim(), System.StringComparison.Ordinal))
                    return "第一IP与第二IP地址不能相同！";
            }

            if (!string.IsNullOrWhiteSpace(gateway))
            {
                bool sameSubnet = GetNetSegment(ip1, mask1) == GetNetSegment(gateway, mask1);
                if (!sameSubnet && enable2Ip && !string.IsNullOrWhiteSpace(ip2) && !string.IsNullOrWhiteSpace(mask2))
                {
                    sameSubnet = GetNetSegment(ip2, mask2) == GetNetSegment(gateway, mask2);
                }
                if (!sameSubnet)
                    return "无效的网关地址：网关与IP地址不在同一网段！";
            }

            return null;
        }
    }

    public class NetConfig
    {
        public string Name = "";           // 方案名字
        public string IP1 = "";             // IP地址
        public string Mask1 = "";           // 掩码
        public string Gateway = "";        // 网关
        public string DNS1 = "";            // DNS
        public string DNS2 = "";          // 第二DNS
        public string IP2 = "";           // 第二IP地址
        public string Mask2 = "";         // 第二掩码

        public NetConfig() { }

        public NetConfig(string config)
        {
            if (string.IsNullOrWhiteSpace(config))
                return;
            string[] data = config.Trim().Split('#');
            if (data.Length == 8)
            {
                Name = data[0];
                IP1 = data[1];
                Mask1 = data[2];
                Gateway = data[3];
                DNS1 = data[4];
                DNS2 = data[5];
                IP2 = data[6];
                Mask2 = data[7];
            }
        }

        public string Writebackfile()
        {
            return string.Join("#", Name, IP1, Mask1, Gateway, DNS1, DNS2, IP2, Mask2) + "|";
        }
    }

    public static class UiHelper
    {
        static UiHelper()
        {
            // 全局统一悬停 700ms 后弹出提示且不触发相邻连续快显，避免鼠标常规划过误触
            try
            {
                ToolTipService.InitialShowDelayProperty.OverrideMetadata(
                    typeof(FrameworkElement), new FrameworkPropertyMetadata(700));
                ToolTipService.BetweenShowDelayProperty.OverrideMetadata(
                    typeof(FrameworkElement), new FrameworkPropertyMetadata(0));
            }
            catch { }
        }

        [DllImport("winmm.dll", ExactSpelling = true, EntryPoint = "timeBeginPeriod")]
        public static extern uint TimeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", ExactSpelling = true, EntryPoint = "timeEndPeriod")]
        public static extern uint TimeEndPeriod(uint uPeriod);

        public static Brush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        public static void KeepAspectRatio(Window window, SizeChangedEventArgs e, double aspectRatio)
        {
            double newHeight = e.NewSize.Width / aspectRatio;
            if (Math.Abs(window.Height - newHeight) > 0.5)
                window.Height = newHeight;
        }

        public static void LogToMain(Window child, string msg)
        {
            (child?.Owner as ipset.MainWindow ?? Application.Current?.MainWindow as ipset.MainWindow)?.AddMessage(msg);
        }

        public static string FormatException(Exception ex)
        {
            return ex.InnerException != null
                ? $"{ex.GetType().Name}: {ex.Message} ({ex.InnerException.GetType().Name}: {ex.InnerException.Message})"
                : $"{ex.GetType().Name}: {ex.Message}";
        }

        public static void Shuffle<T>(IList<T> list)
        {
            var rng = new Random();
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                T tmp = list[i];
                list[i] = list[j];
                list[j] = tmp;
            }
        }

        public static int NextJitterDelay(int baseDelayMs, Random rng)
        {
            int span = baseDelayMs / 5;
            return span > 0 ? Math.Max(1, baseDelayMs + rng.Next(-span, span + 1)) : baseDelayMs;
        }

        public static void ExportCsv(string title, string content, string actionVerb)
        {
            var sfd = new SaveFileDialog
            {
                Filter = "CSV文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
                Title = title,
                RestoreDirectory = true
            };
            if (sfd.ShowDialog() != true)
                return;

            try
            {
                File.WriteAllText(sfd.FileName, content, Encoding.UTF8);
                MessageBox.Show($"{actionVerb}成功！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"{actionVerb}失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        public static void BindFocusToolTips(Window window, params Control[] controls)
        {
            if (window == null || controls == null || controls.Length == 0)
                return;

            void CloseAll() => CloseToolTips(controls);
            window.LocationChanged += (s, e) => CloseAll();
            window.Closed += (s, e) => CloseAll();

            foreach (Control ctrl in controls)
            {
                if (ctrl == null) continue;
                ctrl.GotFocus += (s, e) =>
                {
                    if (ctrl is ComboBox cb && cb.IsDropDownOpen)
                        return;
                    if (ctrl.ToolTip is ToolTip tip)
                    {
                        tip.PlacementTarget = ctrl;
                        tip.Placement = PlacementMode.Bottom;
                        tip.IsOpen = true;
                    }
                };
                ctrl.LostFocus += (s, e) =>
                {
                    if (ctrl.ToolTip is ToolTip tip)
                        tip.IsOpen = false;
                };
                if (ctrl is ComboBox combo)
                {
                    combo.DropDownOpened += (s, e) =>
                    {
                        if (combo.ToolTip is ToolTip tip)
                            tip.IsOpen = false;
                    };
                }
            }
        }

        public static void CloseToolTips(params Control[] controls)
        {
            if (controls == null) return;
            foreach (Control ctrl in controls)
            {
                if (ctrl?.ToolTip is ToolTip tip)
                    tip.IsOpen = false;
            }
        }
    }
}