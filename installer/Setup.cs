// ClashKit Installer (单文件，内嵌 payload.zip)
// 安装到当前用户目录，不需要管理员权限。
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClashKitSetup
{
    internal static class Program
    {
        public const string AppName = "ClashKit";

        // 版本号来自构建时生成的 BuildInfo.g.cs（内容取自仓库根目录的 VERSION 文件）
        public static string Version { get { return BuildInfo.Version; } }
        public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClashKit";

        public static string DefaultDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClashKit"); }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            string dir = null;
            bool silent = false;
            bool launch = false;
            foreach (string a in args)
            {
                if (a.StartsWith("/dir=", StringComparison.OrdinalIgnoreCase)) dir = a.Substring(5).Trim('"');
                else if (a.Equals("/silent", StringComparison.OrdinalIgnoreCase)) silent = true;
                else if (a.Equals("/launch", StringComparison.OrdinalIgnoreCase)) launch = true;
            }
            if (string.IsNullOrEmpty(dir)) dir = DefaultDir;

            if (silent)
            {
                try
                {
                    Installer.Install(dir, true, launch, delegate(string s) { Console.WriteLine(s); });
                    Environment.Exit(0);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    Environment.Exit(1);
                }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm(dir));
        }
    }

    internal class SetupForm : Form
    {
        private readonly TextBox _txtDir;
        private readonly CheckBox _chkDesktop;
        private readonly CheckBox _chkLaunch;
        private readonly ProgressBar _bar;
        private readonly Label _lblStatus;
        private readonly Button _btnInstall;
        private readonly Button _btnCancel;
        private bool _installing;
        private bool _finished;

        public SetupForm(string dir)
        {
            Text = "ClashKit 安装程序 " + Program.Version;
            ClientSize = new Size(560, 348);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Label title = new Label();
            title.Text = "ClashKit";
            title.Font = new Font("Microsoft YaHei UI", 18f, FontStyle.Bold);
            title.Location = new Point(22, 18);
            title.Size = new Size(300, 36);
            Controls.Add(title);

            Label sub = new Label();
            sub.Text = "Clash / Mihomo 内核 + 系统代理管理 · 版本 " + Program.Version;
            sub.ForeColor = Color.FromArgb(110, 118, 129);
            sub.Location = new Point(24, 56);
            sub.Size = new Size(500, 22);
            Controls.Add(sub);

            Label lblDir = new Label();
            lblDir.Text = "安装到（当前用户，无需管理员）：";
            lblDir.Location = new Point(24, 96);
            lblDir.Size = new Size(300, 22);
            Controls.Add(lblDir);

            _txtDir = new TextBox();
            _txtDir.Text = dir;
            _txtDir.Location = new Point(24, 120);
            _txtDir.Size = new Size(420, 26);
            Controls.Add(_txtDir);

            Button browse = new Button();
            browse.Text = "浏览…";
            browse.Location = new Point(452, 119);
            browse.Size = new Size(84, 28);
            browse.FlatStyle = FlatStyle.System;
            browse.Click += delegate
            {
                using (FolderBrowserDialog f = new FolderBrowserDialog())
                {
                    f.Description = "选择安装目录";
                    if (Directory.Exists(_txtDir.Text)) f.SelectedPath = _txtDir.Text;
                    if (f.ShowDialog(this) == DialogResult.OK) _txtDir.Text = f.SelectedPath;
                }
            };
            Controls.Add(browse);

            _chkDesktop = new CheckBox();
            _chkDesktop.Text = "创建桌面快捷方式";
            _chkDesktop.Checked = true;
            _chkDesktop.Location = new Point(24, 160);
            _chkDesktop.Size = new Size(240, 22);
            _chkDesktop.FlatStyle = FlatStyle.System;
            Controls.Add(_chkDesktop);

            _chkLaunch = new CheckBox();
            _chkLaunch.Text = "安装完成后启动 ClashKit";
            _chkLaunch.Checked = true;
            _chkLaunch.Location = new Point(280, 160);
            _chkLaunch.Size = new Size(240, 22);
            _chkLaunch.FlatStyle = FlatStyle.System;
            Controls.Add(_chkLaunch);

            _bar = new ProgressBar();
            _bar.Location = new Point(24, 202);
            _bar.Size = new Size(512, 18);
            _bar.Style = ProgressBarStyle.Continuous;
            Controls.Add(_bar);

            _lblStatus = new Label();
            _lblStatus.Text = "准备就绪。安装包内含 ClashKit 程序、Mihomo 内核和地理数据（不含任何订阅配置）。";
            _lblStatus.ForeColor = Color.FromArgb(110, 118, 129);
            _lblStatus.Location = new Point(24, 228);
            _lblStatus.Size = new Size(512, 44);
            Controls.Add(_lblStatus);

            _btnInstall = new Button();
            _btnInstall.Text = "安装";
            _btnInstall.Location = new Point(330, 292);
            _btnInstall.Size = new Size(100, 34);
            _btnInstall.FlatStyle = FlatStyle.Flat;
            _btnInstall.FlatAppearance.BorderSize = 0;
            _btnInstall.BackColor = Color.FromArgb(46, 160, 67);
            _btnInstall.ForeColor = Color.White;
            _btnInstall.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            _btnInstall.UseVisualStyleBackColor = false;
            _btnInstall.Click += delegate { StartInstall(); };
            Controls.Add(_btnInstall);

            _btnCancel = new Button();
            _btnCancel.Text = "取消";
            _btnCancel.Location = new Point(440, 292);
            _btnCancel.Size = new Size(96, 34);
            _btnCancel.FlatStyle = FlatStyle.System;
            _btnCancel.Click += delegate { if (!_installing) Close(); };
            Controls.Add(_btnCancel);
        }

        private void StartInstall()
        {
            if (_installing) return;
            if (_finished) { Close(); return; }
            string dir = _txtDir.Text.Trim();
            if (dir.Length == 0) { MessageBox.Show("请填写安装目录。", "ClashKit"); return; }
            try { dir = Path.GetFullPath(dir); } catch { MessageBox.Show("安装路径不合法。", "ClashKit"); return; }
            if (dir.Length < 4) { MessageBox.Show("安装路径太短，请换一个。", "ClashKit"); return; }

            _installing = true;
            _btnInstall.Enabled = false;
            _btnCancel.Enabled = false;
            _txtDir.Enabled = false;
            _chkDesktop.Enabled = false;
            _chkLaunch.Enabled = false;
            _bar.Value = 0;

            bool desktop = _chkDesktop.Checked;
            bool launch = _chkLaunch.Checked;

            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try
                {
                    Installer.Install(dir, desktop, launch, delegate(string msg) { SetStatus(msg); }, delegate(int pct) { SetProgress(pct); });
                }
                catch (Exception ex) { error = ex.Message; }

                try
                {
                    BeginInvoke((Action)delegate
                    {
                        _installing = false;
                        if (error == null)
                        {
                            _bar.Value = 100;
                            _lblStatus.ForeColor = Color.FromArgb(46, 160, 67);
                            _lblStatus.Text = "安装完成：" + dir + "\r\n可以从桌面快捷方式启动了。";
                            _finished = true;
                            _btnInstall.Text = "完成";
                            _btnInstall.Enabled = true;
                            _btnCancel.Text = "关闭";
                            _btnCancel.Enabled = true;
                        }
                        else
                        {
                            _lblStatus.ForeColor = Color.FromArgb(203, 68, 74);
                            _lblStatus.Text = "安装失败：" + error;
                            _btnInstall.Enabled = true;
                            _btnCancel.Enabled = true;
                            _txtDir.Enabled = true;
                        }
                    });
                }
                catch { }
            });
        }

        private void SetStatus(string s)
        {
            try { if (!IsDisposed) BeginInvoke((Action)delegate { _lblStatus.Text = s; }); }
            catch { }
        }

        private void SetProgress(int pct)
        {
            try
            {
                if (IsDisposed) return;
                BeginInvoke((Action)delegate
                {
                    if (pct < 0) pct = 0;
                    if (pct > 100) pct = 100;
                    _bar.Value = pct;
                });
            }
            catch { }
        }
    }

    internal static class Installer
    {
        public static void Install(string dir, bool desktopShortcut, bool launchAfter,
            Action<string> log, Action<int> progress = null)
        {
            if (log == null) log = delegate { };
            if (progress == null) progress = delegate { };

            // 统一成完整路径：避免 8.3 短名（如 ADMINI~1）导致后续前缀校验误判
            dir = Path.GetFullPath(dir).TrimEnd('\\');

            Directory.CreateDirectory(dir);

            // 1. 结束正在运行的实例（避免文件占用）
            log("检查正在运行的 ClashKit…");
            foreach (string name in new string[] { "ClashKit", "mihomo" })
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }
            }
            Thread.Sleep(300);

            // 2. 解压内嵌 payload
            Assembly asm = Assembly.GetExecutingAssembly();
            Stream zipStream = asm.GetManifestResourceStream("payload");
            if (zipStream == null) throw new Exception("安装包损坏：找不到内嵌数据。");

            using (ZipArchive zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
            {
                long total = 0;
                foreach (ZipArchiveEntry e in zip.Entries) total += e.Length;
                if (total <= 0) total = 1;

                long done = 0;
                byte[] buffer = new byte[81920];
                string root = dir.TrimEnd('\\') + "\\";

                foreach (ZipArchiveEntry e in zip.Entries)
                {
                    string target = Path.GetFullPath(Path.Combine(dir, e.FullName.Replace('/', '\\')));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(target, dir, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new Exception("安装包内容异常：" + e.FullName);
                    }

                    if (string.IsNullOrEmpty(e.Name))
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    log("正在安装 " + e.FullName + "（" + (e.Length / 1048576.0).ToString("0.0") + " MB）…");

                    using (Stream src = e.Open())
                    using (FileStream dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        long copied = 0;
                        int read;
                        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            dst.Write(buffer, 0, read);
                            copied += read;
                            if (copied % (4 * 1048576) < buffer.Length)
                            {
                                int pct = (int)((done + copied) * 100 / total);
                                progress(pct);
                            }
                        }
                    }
                    done += e.Length;
                    progress((int)(done * 100 / total));
                }
            }

            // 3. 桌面快捷方式
            if (desktopShortcut)
            {
                log("创建桌面快捷方式…");
                try
                {
                    string exe = Path.Combine(dir, "ClashKit.exe");
                    string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ClashKit.lnk");
                    Shortcut.Create(lnk, exe, dir, "ClashKit - Clash/Mihomo 代理管理", exe);
                }
                catch (Exception ex) { log("快捷方式创建失败（不影响使用）：" + ex.Message); }
            }

            // 4. 卸载信息
            log("写入卸载信息…");
            long sizeKb = 0;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    sizeKb += new FileInfo(f).Length / 1024;
            }
            catch { }

            bool regOk = false;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Program.UninstallKey))
                {
                    k.SetValue("DisplayName", "ClashKit", RegistryValueKind.String);
                    k.SetValue("DisplayVersion", Program.Version, RegistryValueKind.String);
                    k.SetValue("Publisher", "ClashKit", RegistryValueKind.String);
                    k.SetValue("InstallLocation", dir, RegistryValueKind.String);
                    k.SetValue("DisplayIcon", Path.Combine(dir, "ClashKit.exe"), RegistryValueKind.String);
                    k.SetValue("UninstallString", "\"" + Path.Combine(dir, "Uninstaller.exe") + "\"", RegistryValueKind.String);
                    k.SetValue("QuietUninstallString", "\"" + Path.Combine(dir, "Uninstaller.exe") + "\" /silent", RegistryValueKind.String);
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    k.SetValue("EstimatedSize", (int)sizeKb, RegistryValueKind.DWord);
                    regOk = true;
                }
            }
            catch (Exception ex) { log("直接写注册表失败，改用 reg.exe 兜底：" + ex.Message); }

            if (!regOk) regOk = WriteUninstallViaRegExe(dir, sizeKb, log);
            if (!regOk) log("警告：卸载信息写入失败，控制面板里可能看不到 ClashKit（不影响程序使用）");

            progress(100);
            log("安装完成。");

            if (launchAfter)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(Path.Combine(dir, "ClashKit.exe")) { WorkingDirectory = dir });
                }
                catch { }
            }
        }

        // 直接写注册表被拦时，用 reg.exe 兜底（某些安全软件/受限环境会遇到）
        private static bool WriteUninstallViaRegExe(string dir, long sizeKb, Action<string> log)
        {
            string key = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\ClashKit";
            string exe = Path.Combine(dir, "ClashKit.exe");
            string uninst = "\"" + Path.Combine(dir, "Uninstaller.exe") + "\"";

            string[][] vals = new string[][]
            {
                new string[] { "DisplayName", "ClashKit", "REG_SZ" },
                new string[] { "DisplayVersion", Program.Version, "REG_SZ" },
                new string[] { "Publisher", "ClashKit", "REG_SZ" },
                new string[] { "InstallLocation", dir, "REG_SZ" },
                new string[] { "DisplayIcon", exe, "REG_SZ" },
                new string[] { "UninstallString", uninst, "REG_SZ" },
                new string[] { "QuietUninstallString", uninst + " /silent", "REG_SZ" },
                new string[] { "NoModify", "1", "REG_DWORD" },
                new string[] { "NoRepair", "1", "REG_DWORD" },
                new string[] { "EstimatedSize", sizeKb.ToString(), "REG_DWORD" }
            };

            foreach (string[] v in vals)
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo("reg.exe",
                        "add \"" + key + "\" /v " + v[0] + " /t " + v[2] + " /d \"" + v[1] + "\" /f");
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    using (Process p = Process.Start(psi))
                    {
                        p.WaitForExit(8000);
                        if (p.ExitCode != 0) { log("reg.exe 写入 " + v[0] + " 失败（退出码 " + p.ExitCode + "）"); return false; }
                    }
                }
                catch (Exception ex) { log("reg.exe 调用失败：" + ex.Message); return false; }
            }
            return true;
        }
    }
}
