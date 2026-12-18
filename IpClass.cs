using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;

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

        public static bool IsValidMask(string mask)
        {
            if (string.IsNullOrWhiteSpace(mask))
                return false;
            if (!IPAddress.TryParse(mask.Trim(), out IPAddress subnet) || subnet.AddressFamily != AddressFamily.InterNetwork)
                return false;
            byte[] bytes = subnet.GetAddressBytes();
            uint maskValue = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
            if (maskValue == 0)
                return false;
            // 连续高位1后全为0等价于 (~maskValue + 1) 是2的幂
            uint inverted = ~maskValue;
            return (inverted & (inverted + 1)) == 0;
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
}