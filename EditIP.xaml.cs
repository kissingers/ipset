using myipset;
using System;
using System.Windows;

namespace ipset
{
    public partial class EditSchemeWindow : Window
    {
        public NetConfig Scheme { get; private set; }
        private readonly double aspectRatio = 7.0 / 9; // 设置窗口的宽高比为16:18

        public EditSchemeWindow(NetConfig scheme = null)
        {
            InitializeComponent();
            if (scheme != null)
            {
                // 编辑已有方案时传入数据
                Scheme = scheme;
                TextBox_SchemeName.Text = scheme.Name;
                TextBox_IP1.Text = scheme.IP1;
                TextBox_Mask1.Text = scheme.Mask1;
                TextBox_Gateway.Text = scheme.Gateway;
                TextBox_DNS1.Text = scheme.DNS1;
                TextBox_DNS2.Text = scheme.DNS2;

                // 根据第二IP是否有值设置显示内容
                if (!string.IsNullOrEmpty(scheme.IP2) || !string.IsNullOrEmpty(scheme.Mask2))
                {
                    CheckBox_Enable2IP.IsChecked = true;
                    Panel_SecondIP.Visibility = Visibility.Visible;
                    TextBox_IP2.Text = scheme.IP2;
                    TextBox_Mask2.Text = scheme.Mask2;
                }
                else
                {
                    CheckBox_Enable2IP.IsChecked = false;
                    Panel_SecondIP.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                // 新建方案时默认传入主窗口当前显示的内容
                TextBox_SchemeName.Text = "方案:" + DateTime.Now.ToString();
                // 其他文本框默认留空，由主窗口传入初始值时可覆盖
            }
        }

        private void CheckBox_Enable2IP_Checked(object sender, RoutedEventArgs e)
        {
            Panel_SecondIP.Visibility = Visibility.Visible;
        }

        private void CheckBox_Enable2IP_Unchecked(object sender, RoutedEventArgs e)
        {
            Panel_SecondIP.Visibility = Visibility.Collapsed;
        }

        private void Button_Save_Click(object sender, RoutedEventArgs e)
        {
            string schemeName = TextBox_SchemeName.Text.Trim();
            if (string.IsNullOrEmpty(schemeName) || schemeName.IndexOfAny(new[] { '#', '|' }) >= 0)
            {
                MessageBox.Show("方案名称不能为空，且不能包含 '#' 或 '|' 字符！");
                return;
            }

            string ip1 = TextBox_IP1.Text.Trim();
            string mask1 = TextBox_Mask1.Text.Trim();
            string gw = TextBox_Gateway.Text.Trim();
            string dns1 = TextBox_DNS1.Text.Trim();
            string dns2 = TextBox_DNS2.Text.Trim();
            bool enable2Ip = CheckBox_Enable2IP.IsChecked == true;
            string ip2 = enable2Ip ? TextBox_IP2.Text.Trim() : "";
            string mask2 = enable2Ip ? TextBox_Mask2.Text.Trim() : "";

            string error = NetValidation.ValidateSchemeInputs(ip1, mask1, gw, dns1, dns2, enable2Ip, ip2, mask2);
            if (error != null)
            {
                MessageBox.Show(error);
                return;
            }

            // 根据是否启用第二IP保存对应的字段
            Scheme = new NetConfig
            {
                Name = schemeName,
                IP1 = ip1,
                Mask1 = mask1,
                Gateway = gw,
                DNS1 = dns1,
                DNS2 = dns2,
                IP2 = ip2,
                Mask2 = mask2
            };
            DialogResult = true;
            Close();
        }

        private void Button_Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 动态调整窗口高度以保持宽高比,故不需要定义窗口的高度,会用界面元素的高度填充
            double newHeight = e.NewSize.Width / aspectRatio;
            if (Math.Abs(this.Height - newHeight) > 0.5)
                this.Height = newHeight;
        }
    }
}