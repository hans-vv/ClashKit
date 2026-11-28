// ClashKit Uninstaller
// 卸载：结束进程 -> 关代理 -> 删文件/快捷方式/注册表项 -> 自删除
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClashKitUninstall
{
    internal static class Program
    {
        private const string AppName = "ClashKit";
        private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClashKit";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ProxyKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        private const string ConnKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections";

        [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool InternetSetOption(IntPtr h, int opt, IntPtr buf, int len);

        [STAThread]
        private static void Main(string[] args)
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');

            bool silent = args.Length >= 1 && args[0] == "/silent";
            if (!silent)
            {
                DialogResult r = MessageBox.Show(
                    "确定要卸载 ClashKit 吗？\r\n\r\n" +
                    "会结束程序、关闭系统代理、删除安装目录（含已导入的订阅配置与日志）、" +
                    "删除快捷方式和开机启动项。",
                    "卸载 ClashKit", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (r != DialogResult.Yes) return;
            }

            try { KillApp(); } catch { }
            try { KillMihomo(dir); } catch { }
            try { DisableProxy(); } catch { }
            try { RemoveShortcuts(); } catch { }
            try { RemoveRunEntry(); } catch { }
            try { RemoveUninstallEntry(); } catch { }

            // 先把目录里除自己以外的都删掉
            try { DeleteAllExceptSelf(dir); } catch { }

            // 再让 cmd 在进程退出后清掉自己和空目录
            try
            {
                string self = Application.ExecutablePath;
                string cmd = "/c ping -n 3 127.0.0.1 >nul & " +
                             "rmdir /s /q \"" + dir + "\" & " +
                             "del /f /q \"" + self + "\" & " +
                             "rmdir /s /q \"" + dir + "\"";
                Process.Start(new ProcessStartInfo("cmd.exe", cmd)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
            catch { }

            if (!silent)
                MessageBox.Show("ClashKit 已卸载，系统代理已关闭。", "ClashKit",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static void KillApp()
        {
            foreach (string name in new string[] { "ClashKit" })
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }
            }
            Thread.Sleep(300);
        }

        private static void KillMihomo(string dir)
        {
            try
            {
                string pidFile = Path.Combine(dir, "core.pid");
                if (File.Exists(pidFile))
                {
                    int pid;
                    if (int.TryParse(File.ReadAllText(pidFile).Trim(), out pid))
                    {
                        try
                        {
                            Process p = Process.GetProcessById(pid);
                            if (p.ProcessName.IndexOf("mihomo", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                p.ProcessName.IndexOf("clash", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                p.Kill();
                                p.WaitForExit(2000);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        // 与 ClashKit 内一致的可靠顺序：关总开关 -> 通知 -> 等 -> 清 perConn（不再通知）
        private static void DisableProxy()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ProxyKey, true))
                {
                    if (k != null) k.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                }
            }
            catch { }

            try
            {
                InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
                InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
            }
            catch { }
            Thread.Sleep(350);

            for (int i = 0; i < 3; i++)
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ConnKey, true))
                    {
                        if (k != null)
                        {
                            byte[] b = k.GetValue("DefaultConnectionSettings") as byte[];
                            if (b != null && b.Length >= 16)
                            {
                                int flags = BitConverter.ToInt32(b, 8);
                                if ((flags & 1) != 0)
                                {
                                    int counter = BitConverter.ToInt32(b, 4);
                                    Array.Copy(BitConverter.GetBytes(flags & ~1), 0, b, 8, 4);
                                    Array.Copy(BitConverter.GetBytes(counter + 1), 0, b, 4, 4);
                                    k.SetValue("DefaultConnectionSettings", b, RegistryValueKind.Binary);
                                }
                            }
                        }
                    }
                }
                catch { }
                Thread.Sleep(120);
                bool on = false;
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ConnKey))
                    {
                        byte[] b = k == null ? null : k.GetValue("DefaultConnectionSettings") as byte[];
                        if (b != null && b.Length >= 12) on = (BitConverter.ToInt32(b, 8) & 1) != 0;
                    }
                }
                catch { }
                if (!on) break;
            }
        }

        private static void RemoveShortcuts()
        {
            // 只删除「指向本次安装目录」的快捷方式，避免误删其它安装（例如测试用的临时目录）建的同名快捷方式
            string selfDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\') + "\\";
            string[] dirs = new string[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs)
            };
            foreach (string d in dirs)
            {
                try
                {
                    if (!Directory.Exists(d)) continue;
                    foreach (string f in Directory.GetFiles(d, "ClashKit*.lnk", SearchOption.AllDirectories))
                    {
                        try
                        {
                            string target = GetShortcutTarget(f);
                            if (string.IsNullOrEmpty(target)) continue;
                            if (!Path.GetFullPath(target).StartsWith(selfDir, StringComparison.OrdinalIgnoreCase)) continue;
                            File.Delete(f);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        private static string GetShortcutTarget(string lnkPath)
        {
            object shell = null;
            object sc = null;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return null;
                shell = Activator.CreateInstance(t);
                sc = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                return (string)sc.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, sc, null);
            }
            catch { return null; }
            finally
            {
                try { if (sc != null) Marshal.ReleaseComObject(sc); } catch { }
                try { if (shell != null) Marshal.ReleaseComObject(shell); } catch { }
            }
        }

        private static void RemoveRunEntry()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k != null) k.DeleteValue(AppName, false);
                }
            }
            catch { }
        }

        private static void RemoveUninstallEntry()
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        }

        private static void DeleteAllExceptSelf(string dir)
        {
            string self = Path.GetFullPath(Application.ExecutablePath);
            foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(f), self, StringComparison.OrdinalIgnoreCase)) continue;
                    File.SetAttributes(f, FileAttributes.Normal);
                    File.Delete(f);
                }
                catch { }
            }
            foreach (string d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
            {
                try { Directory.Delete(d, true); } catch { }
            }
        }
    }
}
