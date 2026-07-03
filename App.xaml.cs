using System;
using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;
using System.Windows;

namespace ipset
{
    /// <summary>
    /// App.xaml 的交互逻辑
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            bool isAdmin = IsRunningAsAdmin();
            if (!isAdmin)
            {
                // 直接尝试以管理员权限重新启动（会触发 UAC），不显示显式提示
                try
                {
                    var exe = Assembly.GetEntryAssembly().Location;
                    var psi = new ProcessStartInfo
                    {
                        FileName = exe,
                        UseShellExecute = true,
                        Verb = "runas"
                    };
                    Process.Start(psi);
                    // 启动新的提升进程后退出当前进程
                    Application.Current.Shutdown();
                    return;
                }
                catch (Exception)
                {
                    // 用户取消或提升失败：继续以受限权限运行
                    myipset.IpClass.IsElevated = false;
                    return;
                }
            }

            // 当前已是管理员
            myipset.IpClass.IsElevated = true;
        }

        private bool IsRunningAsAdmin()
        {
            try
            {
                var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }
}
