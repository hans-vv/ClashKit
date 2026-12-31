// ClashKit - Clash 内核 + 系统代理管理器（带图形界面）
// 设计目标：代理的开启/清理与进程生命周期严格绑定，退出即清理，不依赖轮询。
//
// 运行模式：
//   ClashKit.exe                     正常启动：托盘 + 主界面
//   ClashKit.exe --minimized         启动后只留托盘
//   ClashKit.exe --watch <pid>       看门狗：父进程一死，立刻清代理并收尸
//   ClashKit.exe --selftest          自检：跑一遍完整流程并写日志

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClashKit
{
    // ================================================================== 路径

    internal static class Paths
    {
        public static readonly string BaseDir = ResolveBaseDir();
        public static readonly string ClashHome = ResolveClashHome();

        private static string ResolveBaseDir()
        {
            string env = Environment.GetEnvironmentVariable("CLASHKIT_HOME");
            if (!string.IsNullOrEmpty(env)) return env;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClashKit");
        }

        private static string ResolveClashHome()
        {
            string env = Environment.GetEnvironmentVariable("CLASHKIT_CLASH_HOME");
            if (!string.IsNullOrEmpty(env)) return env;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "clash");
        }

        public static string RuntimeConfig { get { return Path.Combine(BaseDir, "runtime.yaml"); } }
        public static string CoreLog { get { return Path.Combine(BaseDir, "core.log"); } }
        public static string AppLog { get { return Path.Combine(BaseDir, "clashkit.log"); } }
        public static string CorePid { get { return Path.Combine(BaseDir, "core.pid"); } }
        public static string SelfTestLog { get { return Path.Combine(BaseDir, "selftest.log"); } }
        public static string DirectDomains { get { return Path.Combine(BaseDir, "direct-domains.txt"); } }

        public static void Ensure() { Directory.CreateDirectory(BaseDir); }
    }

    // ================================================================== 日志

    internal static class Log
    {
        private static readonly object Gate = new object();
        private static readonly List<string> Buffer = new List<string>();
        private const int MaxBuffer = 600;

        public static void Write(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg;
            try
            {
                lock (Gate)
                {
                    Buffer.Add(line);
                    if (Buffer.Count > MaxBuffer) Buffer.RemoveRange(0, Buffer.Count - MaxBuffer);
                }
                Paths.Ensure();
                File.AppendAllText(Paths.AppLog,
                    DateTime.Now.ToString("yyyy-MM-dd ") + line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        public static string[] Snapshot()
        {
            lock (Gate) { return Buffer.ToArray(); }
        }
    }

    internal static class CoreLogBuffer
    {
        private static readonly object Gate = new object();
        private static readonly List<string> Buffer = new List<string>();
        private const int MaxBuffer = 400;

        public static void Add(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            lock (Gate)
            {
                Buffer.Add(line);
                if (Buffer.Count > MaxBuffer) Buffer.RemoveRange(0, Buffer.Count - MaxBuffer);
            }
        }

        public static string[] Snapshot()
        {
            lock (Gate) { return Buffer.ToArray(); }
        }

        public static void Clear() { lock (Gate) { Buffer.Clear(); } }
    }

    // ================================================================== 设置

    internal static class Settings
    {
        private static Dictionary<string, string> _map = Load();

        private static Dictionary<string, string> Load()
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string f = Path.Combine(Paths.BaseDir, "settings.ini");
                if (!File.Exists(f)) return map;
                foreach (string raw in File.ReadAllLines(f, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    map[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                }
            }
            catch { }
            return map;
        }

        public static void Reload() { _map = Load(); }

        public static string Get(string key, string def)
        {
            string v;
            if (_map.TryGetValue(key, out v) && !string.IsNullOrEmpty(v)) return v;
            return def;
        }

        public static int GetInt(string key, int def)
        {
            int n;
            if (int.TryParse(Get(key, ""), out n)) return n;
            return def;
        }

        public static void Set(string key, string value)
        {
            _map[key] = value ?? "";
            Persist();
        }

        private static void Persist()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                foreach (KeyValuePair<string, string> kv in _map) sb.AppendLine(kv.Key + "=" + kv.Value);
                Paths.Ensure();
                File.WriteAllText(Path.Combine(Paths.BaseDir, "settings.ini"), sb.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }
    }

    // ================================================================== 系统代理

    internal static class SystemProxy
    {
        private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        private const string ConnKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections";
        private const string DefaultBypass =
            "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;<local>";

        [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        private static void Notify()
        {
            InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); // SETTINGS_CHANGED
            InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); // REFRESH
        }

        public static int ProxyEnable
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key))
                    {
                        object v = k == null ? null : k.GetValue("ProxyEnable");
                        return v == null ? 0 : Convert.ToInt32(v);
                    }
                }
                catch { return 0; }
            }
        }

        public static bool On { get { return ProxyEnable == 1; } }

        public static bool PerConnOn()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ConnKey))
                {
                    byte[] b = k == null ? null : k.GetValue("DefaultConnectionSettings") as byte[];
                    if (b == null || b.Length < 12) return false;
                    return (BitConverter.ToInt32(b, 8) & 1) != 0;
                }
            }
            catch { return false; }
        }

        private static void SetPerConn(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ConnKey, true))
                {
                    if (k == null) return;
                    byte[] b = k.GetValue("DefaultConnectionSettings") as byte[];
                    if (b == null || b.Length < 16) return;
                    int flags = BitConverter.ToInt32(b, 8);
                    int counter = BitConverter.ToInt32(b, 4);
                    int newFlags = on ? (flags | 1) : (flags & ~1);
                    Array.Copy(BitConverter.GetBytes(newFlags), 0, b, 8, 4);
                    Array.Copy(BitConverter.GetBytes(counter + 1), 0, b, 4, 4);
                    k.SetValue("DefaultConnectionSettings", b, RegistryValueKind.Binary);
                }
            }
            catch { }
        }

        public static void Enable(int port)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key, true))
                {
                    if (k != null)
                    {
                        k.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                        k.SetValue("ProxyServer", "127.0.0.1:" + port, RegistryValueKind.String);
                        string ov = k.GetValue("ProxyOverride") as string;
                        if (string.IsNullOrEmpty(ov)) k.SetValue("ProxyOverride", DefaultBypass, RegistryValueKind.String);
                    }
                }
            }
            catch { }
            SetPerConn(true);
            Notify();
            bool ok = ProxyEnable == 1 && PerConnOn();
            Log.Write(ok ? "系统代理已开启 -> 127.0.0.1:" + port
                         : "系统代理开启可能未完全生效");
        }

        public static void Disable()
        {
            // 顺序很重要（实测结论）：
            //   1. 先关总开关 ProxyEnable=0
            //   2. 立刻通知 WinINET —— 各程序按“无代理”刷新，但系统会把 perConn 的 bit0 写回 1
            //   3. 等它写完，再清 perConn 的 bit0，且**不再通知**，否则又会被写回
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key, true))
                {
                    if (k != null) k.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                }
            }
            catch { }

            Notify();
            Thread.Sleep(350);

            for (int i = 0; i < 3; i++)
            {
                SetPerConn(false);
                Thread.Sleep(120);
                if (!PerConnOn()) break;
            }

            bool ok = ProxyEnable == 0 && !PerConnOn();
            Log.Write(ok ? "系统代理已关闭" : "系统代理关闭可能未完全生效");
        }
    }

    // ================================================================== 订阅管理

    internal static class ProfileStore
    {
        public static string Dir { get { return Path.Combine(Paths.BaseDir, "profiles"); } }

        public static void EnsureDir() { Directory.CreateDirectory(Dir); }

        public static string ActiveProfile()
        {
            string name = Settings.Get("Profile", null);
            if (string.IsNullOrEmpty(name)) return null;
            string p = Path.Combine(Dir, name);
            return File.Exists(p) ? p : null;
        }

        public static string ActiveName() { return Settings.Get("Profile", null); }

        public static void SetActive(string fileName) { Settings.Set("Profile", fileName); }

        public static List<KeyValuePair<string, DateTime>> List()
        {
            List<KeyValuePair<string, DateTime>> list = new List<KeyValuePair<string, DateTime>>();
            try
            {
                EnsureDir();
                foreach (string f in Directory.GetFiles(Dir, "*.yml"))
                {
                    list.Add(new KeyValuePair<string, DateTime>(Path.GetFileName(f), File.GetLastWriteTime(f)));
                }
                list.Sort(delegate(KeyValuePair<string, DateTime> a, KeyValuePair<string, DateTime> b)
                {
                    return b.Value.CompareTo(a.Value);
                });
            }
            catch { }
            return list;
        }

        public static void Delete(string fileName)
        {
            try
            {
                string p = Path.Combine(Dir, fileName);
                if (File.Exists(p)) File.Delete(p);
                try { if (File.Exists(p + ".name")) File.Delete(p + ".name"); } catch { }
                if (string.Equals(ActiveName(), fileName, StringComparison.OrdinalIgnoreCase))
                    Settings.Set("Profile", "");
            }
            catch { }
        }
    }

    internal static class SubscriptionImporter
    {
        private static string Download(string url, out string message, out string effectiveUrl)
        {
            message = "";
            effectiveUrl = url;

            // 候选地址：原地址 + 备用端点（/x/ <-> /s/，不少面板两种都提供，行为还不一样）
            List<string> candidates = new List<string>();
            candidates.Add(url);
            string alt = AlternateUrl(url);
            if (alt != null) candidates.Add(alt);

            int port = Settings.GetInt("ProxyPort", 7890);
            bool portOk = PortAlive(port);
            int lastStatus = 0;
            string lastDetail = "";

            foreach (string cand in candidates)
            {
                int status;
                string detail;

                // 1) 直连
                string text = DownloadOnce(cand, null, out status, out detail);
                if (text != null)
                {
                    effectiveUrl = cand;
                    if (cand != url) Log.Write("原地址失败，备用端点直连成功：" + cand);
                    return text;
                }
                lastStatus = status;
                lastDetail = detail;

                // 2) 直连被拒（IP 鉴权等）→ 内核在跑就改走本地代理
                if (!portOk) continue;
                if (!(status == 0 || status == 401 || status == 403 || status == 422)) continue;

                Log.Write("直连被拒（HTTP " + status + "），改走本地代理 127.0.0.1:" + port + " 重试：" + cand);
                text = DownloadOnce(cand, new WebProxy("127.0.0.1", port), out status, out detail);
                if (text != null)
                {
                    effectiveUrl = cand;
                    Log.Write("走本地代理下载成功：" + cand);
                    return text;
                }
                lastStatus = status;
                lastDetail = detail;
                Log.Write("走本地代理仍失败（HTTP " + status + "）：" + cand);
            }

            message = DescribeFailure(lastStatus, lastDetail, portOk);
            Log.Write("订阅下载失败 " + url + " -> " + message.Replace("\r\n", " "));
            return null;
        }

        // /x/<token> 与 /s/<token> 互换；不认识的路径返回 null
        private static string AlternateUrl(string url)
        {
            try
            {
                Uri u = new Uri(url);
                string path = u.AbsolutePath;
                string alt = null;
                if (path.StartsWith("/x/", StringComparison.OrdinalIgnoreCase)) alt = "/s/" + path.Substring(3);
                else if (path.StartsWith("/s/", StringComparison.OrdinalIgnoreCase)) alt = "/x/" + path.Substring(3);
                if (alt == null) return null;

                UriBuilder b = new UriBuilder(u);
                b.Path = alt;
                string result = b.Uri.ToString();
                return result == url ? null : result;
            }
            catch { return null; }
        }

        private static string DownloadOnce(string url, IWebProxy proxy, out int status, out string detail)
        {
            status = 0;
            detail = "";
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "clash.meta/1.18.0";
                req.Timeout = 20000;
                req.ReadWriteTimeout = 20000;
                req.Proxy = proxy;
                req.AllowAutoRedirect = true;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    status = (int)resp.StatusCode;
                    string text = sr.ReadToEnd();
                    if (text == null || text.Length < 100) { detail = "下载到的内容太短，可能不是订阅配置"; return null; }
                    if (text.IndexOf("proxies:", StringComparison.OrdinalIgnoreCase) < 0 &&
                        text.IndexOf("proxy-providers:", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        detail = "内容里没有 proxies: 段，不像 Clash 配置";
                        return null;
                    }
                    return text;
                }
            }
            catch (WebException wex)
            {
                HttpWebResponse er = wex.Response as HttpWebResponse;
                if (er != null) { status = (int)er.StatusCode; detail = ErrorBody(wex); }
                else { status = 0; detail = wex.Message; }
                return null;
            }
            catch (Exception ex)
            {
                status = 0;
                detail = ex.Message;
                return null;
            }
        }

        // 把技术性失败翻译成「发生了什么 + 你该怎么做」，最多三行，适配导入框的状态标签
        private static string DescribeFailure(int status, string detail, bool triedProxy)
        {
            string server = ServerHint(detail);

            if (status == 0)
            {
                return "没能连上订阅服务器。\r\n" +
                       "可能是网络不通、地址写错了，或者这条链接需要用代理访问。\r\n" +
                       "检查一下地址，再点一次「导入并启用」。";
            }

            // HTTP 通了但内容不对（不是 Clash 配置 / 太短）
            if (status == 200 && detail.Length > 0)
            {
                return "这个地址能打开，但拿到的不是 Clash 配置。\r\n" +
                       "确认服务商页面里选的是 Clash 格式；也可以直接下载文件后点「从文件导入」。";
            }

            if (status == 401 || status == 403)
            {
                string head = "服务商拒绝了这次请求（HTTP " + status + "），通常是没登录或本机 IP 不在白名单。";
                if (server.Length > 0 && server != "需要登录 / IP 未授权") head += "服务端说：" + server + "。";
                string tail = triedProxy
                    ? "直连和走代理都试过了：到服务商网站登录一下，或让对方授权你的 IP。\r\n" +
                      "也可以用浏览器打开订阅链接下载文件，再点「从文件导入」。"
                    : "先点「启动代理」再导入；如果还没法启动（比如全新订阅），\r\n用上面的「用浏览器打开」下载后点「导入最新下载」。";
                return head + "\r\n" + tail;
            }

            if (status == 422)
            {
                string head = "服务商不认这次请求（HTTP 422）。";
                if (server.Length > 0 && server != "需要登录 / IP 未授权") head += "服务端说：" + server + "。";
                string tail = triedProxy
                    ? "直连和走代理都试过了：可能是链接已失效，或需要在服务商网站登录。\r\n" +
                      "备选方案：浏览器打开链接下载配置，再点「从文件导入」。"
                    : "先点「启动代理」再导入；不行就用上面的「用浏览器打开」下载后点「导入最新下载」。";
                return head + "\r\n" + tail;
            }

            if (status == 404)
            {
                return "订阅地址打不开（HTTP 404）。\r\n" +
                       "链接可能已经失效或被服务商换掉了，回网页重新复制一次。";
            }

            if (status >= 500)
            {
                return "服务商那边出错了（HTTP " + status + "），不是你的问题。\r\n" +
                       "过几分钟再试一次；一直这样就联系服务商。";
            }

            return "下载没能完成（HTTP " + status + "）。\r\n" +
                   "确认链接是否正确；也可以用浏览器下载配置后点「从文件导入」。" +
                   (server.Length > 0 ? "\r\n服务端提示：" + server : "");
        }

        // 把服务端原文压成一句人话
        private static string ServerHint(string detail)
        {
            if (string.IsNullOrEmpty(detail)) return "";
            if (detail.IndexOf("AUTH_FAIL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                detail.IndexOf("鉴权", StringComparison.Ordinal) >= 0 ||
                detail.IndexOf("登陆", StringComparison.Ordinal) >= 0 ||
                detail.IndexOf("登录", StringComparison.Ordinal) >= 0)
            {
                return "需要登录 / IP 未授权";
            }
            if (detail.IndexOf("proxies:", StringComparison.OrdinalIgnoreCase) < 0 &&
                (detail.IndexOf("配置", StringComparison.Ordinal) >= 0 || detail.IndexOf("订阅", StringComparison.Ordinal) >= 0))
            {
                return "服务端返回的内容不是 Clash 配置";
            }
            string d = detail.Replace("\r", " ").Replace("\n", " ").Trim();
            if (d.Length > 50) d = d.Substring(0, 50) + "…";
            return d;
        }

        private static bool PortAlive(int port)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect("127.0.0.1", port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(400)) return false;
                    c.EndConnect(ar);
                    return true;
                }
            }
            catch { return false; }
        }

        // 从 4xx 响应里抠出可读的错误（订阅面板常返回 {"error":"AUTH_FAIL，IP鉴权失败…"}）
        private static string ErrorBody(WebException wex)
        {
            try
            {
                HttpWebResponse er = wex.Response as HttpWebResponse;
                if (er == null) return "";
                using (Stream s = er.GetResponseStream())
                using (StreamReader sr = new StreamReader(s, Encoding.UTF8))
                {
                    string raw = (sr.ReadToEnd() ?? "").Trim();
                    if (raw.Length == 0) return "";
                    try
                    {
                        JavaScriptSerializer js = new JavaScriptSerializer();
                        Dictionary<string, object> d = js.DeserializeObject(raw) as Dictionary<string, object>;
                        if (d != null)
                        {
                            object v;
                            if (d.TryGetValue("error", out v) && v != null) return v.ToString();
                            if (d.TryGetValue("message", out v) && v != null) return v.ToString();
                        }
                    }
                    catch { }
                    if (raw.Length > 140) raw = raw.Substring(0, 140) + "…";
                    return raw;
                }
            }
            catch { return ""; }
        }

        public static string GetUrl(string fileName)
        {
            try
            {
                string side = Path.Combine(ProfileStore.Dir, fileName + ".url");
                if (File.Exists(side))
                {
                    string u = File.ReadAllText(side, Encoding.UTF8).Trim();
                    if (u.Length > 0) return u;
                }
            }
            catch { }
            return null;
        }

        public static string Import(string url, string note, out string message)
        {
            message = "";
            url = (url ?? "").Trim();
            if (url.Length == 0) { message = "还没填订阅地址。"; return null; }
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                message = "地址要以 http:// 或 https:// 开头。";
                return null;
            }

            string effectiveUrl;
            string text = Download(url, out message, out effectiveUrl);
            if (text == null) return null;

            try
            {
                ProfileStore.EnsureDir();
                string fileName = "sub-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".yml";
                string path = Path.Combine(ProfileStore.Dir, fileName);
                File.WriteAllText(path, text, new UTF8Encoding(false));

                string display = note == null ? "" : note.Trim();
                if (display.Length == 0)
                {
                    try { display = new Uri(url).Host; } catch { display = "订阅"; }
                }
                try { File.WriteAllText(path + ".name", display, new UTF8Encoding(false)); } catch { }
                // 记下真正可用的地址（备用端点生效时下次更新直接用它）
                try { File.WriteAllText(path + ".url", effectiveUrl ?? url, new UTF8Encoding(false)); } catch { }

                ProfileStore.SetActive(fileName);
                message = "订阅已导入并启用：" + display;
                Log.Write("导入订阅成功 " + url + " -> " + fileName);
                return path;
            }
            catch (Exception ex)
            {
                message = "没能把配置保存到磁盘：" + ex.Message;
                return null;
            }
        }

        // 用记录下来的地址重新下载，覆盖原文件
        // 从本地文件导入（浏览器下载的 yml / 从 CFW 导出的配置都行）
        public static string ImportFile(string localPath, string note, out string message)
        {
            message = "";
            try
            {
                localPath = (localPath ?? "").Trim().Trim('"');
                if (!File.Exists(localPath)) { message = "找不到这个文件：" + localPath; return null; }

                string text = File.ReadAllText(localPath, Encoding.UTF8);
                if (text == null || text.Length < 50) { message = "文件内容太短，不像配置"; return null; }
                if (text.IndexOf("proxies:", StringComparison.OrdinalIgnoreCase) < 0 &&
                    text.IndexOf("proxy-providers:", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    message = "文件里没有 proxies: 段，不像 Clash 配置";
                    return null;
                }

                ProfileStore.EnsureDir();
                string fileName = "file-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".yml";
                string path = Path.Combine(ProfileStore.Dir, fileName);
                File.WriteAllText(path, text, new UTF8Encoding(false));

                string display = note == null ? "" : note.Trim();
                if (display.Length == 0) display = Path.GetFileNameWithoutExtension(localPath);
                try { File.WriteAllText(path + ".name", display, new UTF8Encoding(false)); } catch { }

                ProfileStore.SetActive(fileName);
                message = "已从文件导入并启用：" + display;
                Log.Write("从文件导入配置 " + localPath + " -> " + fileName);
                return path;
            }
            catch (Exception ex)
            {
                message = "这个文件读不了：" + ex.Message;
                return null;
            }
        }

        public static bool Update(string fileName, out string message)
        {
            message = "";
            string url = GetUrl(fileName);
            if (string.IsNullOrEmpty(url)) { message = "这条订阅是本地文件导入的，没有来源地址，不能在线更新。"; return false; }

            string effectiveUrl;
            string text = Download(url, out message, out effectiveUrl);
            if (text == null) return false;

            try
            {
                string path = Path.Combine(ProfileStore.Dir, fileName);
                if (File.Exists(path))
                {
                    try { File.Copy(path, path + ".bak", true); } catch { }
                }
                File.WriteAllText(path, text, new UTF8Encoding(false));
                File.SetLastWriteTime(path, DateTime.Now);

                if (!string.IsNullOrEmpty(effectiveUrl) && effectiveUrl != url)
                {
                    try { File.WriteAllText(path + ".url", effectiveUrl, new UTF8Encoding(false)); } catch { }
                    Log.Write("订阅地址已切换为可用端点：" + effectiveUrl);
                }
                message = "订阅已更新：" + DisplayName(fileName);
                Log.Write("订阅已更新 " + url);
                return true;
            }
            catch (Exception ex)
            {
                message = "没能把配置保存到磁盘：" + ex.Message;
                return false;
            }
        }

        public static string DisplayName(string fileName)
        {
            try
            {
                string side = Path.Combine(ProfileStore.Dir, fileName + ".name");
                if (File.Exists(side))
                {
                    string n = File.ReadAllText(side, Encoding.UTF8).Trim();
                    if (n.Length > 0) return n;
                }
            }
            catch { }
            return fileName;
        }
    }

    // ================================================================== 直连域名（不走代理）

    internal static class DirectRules
    {
        public const int MaxCount = 500;

        public static string FilePath { get { return Paths.DirectDomains; } }

        // 整理输入：每行去掉首尾空白，丢弃空行，保留一行一条（CRLF）。
        public static string NormalizeText(string text)
        {
            string[] lines = (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            List<string> kept = new List<string>();
            foreach (string raw in lines)
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0) continue;
                kept.Add(line);
            }
            return string.Join("\r\n", kept.ToArray());
        }

        // 读取文件里有效的规则（不含 "- " 前缀）；invalid 返回无法识别的行
        public static List<string> LoadRules(out List<string> invalid)
        {
            invalid = new List<string>();
            List<string> rules = new List<string>();
            if (!File.Exists(FilePath)) return rules;
            string[] lines;
            try { lines = File.ReadAllLines(FilePath, Encoding.UTF8); }
            catch { return rules; }
            foreach (string raw in lines)
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string rule = ToRule(line);
                if (rule == null) { invalid.Add(line); continue; }
                if (!rules.Contains(rule)) rules.Add(rule);
                if (rules.Count >= MaxCount) break;
            }
            return rules;
        }

        // 把一行输入转成 mihomo 规则；无法识别返回 null
        //   example.com  -> DOMAIN-SUFFIX（含子域）
        //   =a.b.com     -> DOMAIN（精确）
        //   *.a.b.com    -> DOMAIN-SUFFIX
        //   keyword      -> DOMAIN-KEYWORD（模糊）
        //   1.2.3.4/24   -> IP-CIDR
        public static string ToRule(string input)
        {
            string s = (input ?? "").Trim();
            if (s.Length == 0) return null;

            if (s.StartsWith("=", StringComparison.Ordinal))
            {
                string d0 = NormalizeHost(s.Substring(1));
                return d0 == null ? null : "DOMAIN," + d0 + ",DIRECT";
            }

            if (s.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                try { s = new Uri(s).Host; }
                catch { return null; }
            }

            int slash = s.IndexOf('/');
            if (slash > 0)
            {
                string head = s.Substring(0, slash);
                string tail = s.Substring(slash + 1);
                IPAddress ip;
                int bits;
                if (IPAddress.TryParse(head, out ip) && int.TryParse(tail, out bits))
                {
                    int max = head.IndexOf(':') >= 0 ? 128 : 32;
                    if (bits >= 0 && bits <= max) return "IP-CIDR," + head + "/" + bits + ",DIRECT";
                }
                s = head;   // 域名后面带路径：去掉路径
            }

            if (s.StartsWith("*.", StringComparison.Ordinal)) s = s.Substring(2);
            else if (s.StartsWith("*", StringComparison.Ordinal)) s = s.Substring(1);

            string h = NormalizeHost(s);
            if (h == null) return null;

            IPAddress addr;
            if (IPAddress.TryParse(h, out addr))
            {
                return "IP-CIDR," + h + (h.IndexOf(':') >= 0 ? "/128" : "/32") + ",DIRECT";
            }

            return h.IndexOf('.') >= 0
                ? "DOMAIN-SUFFIX," + h + ",DIRECT"
                : "DOMAIN-KEYWORD," + h + ",DIRECT";
        }

        private static string NormalizeHost(string s)
        {
            string h = (s ?? "").Trim().Trim('.').ToLowerInvariant();
            if (h.Length == 0 || h.Length > 253) return null;
            foreach (char c in h)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_';
                if (!ok) return null;
            }
            if (h.Contains("..")) return null;
            return h;
        }

        // 校验并保存；返回 null 表示成功，否则是给用户看的错误说明
        public static string Save(string text)
        {
            string normalized = NormalizeText(text);
            string[] lines = normalized.Length == 0
                ? new string[0]
                : normalized.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            List<string> bad = new List<string>();
            int n = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.StartsWith("#")) continue;
                if (ToRule(line) == null) bad.Add("第 " + (i + 1) + " 行：" + line);
                else n++;
            }
            if (bad.Count > 0)
                return "这些行无法识别（应为域名、关键字、=精确域名、*.通配 或 IP/24）：\r\n" + string.Join("\r\n", bad.ToArray());
            if (n > MaxCount) return "规则太多（" + n + " 条），上限 " + MaxCount + " 条。";

            try
            {
                Paths.Ensure();
                File.WriteAllText(FilePath, normalized.Length == 0 ? "" : normalized + "\r\n", new UTF8Encoding(false));
                Log.Write("直连域名已保存：" + n + " 条");
                return null;
            }
            catch (Exception ex) { return "保存失败：" + ex.Message; }
        }
    }
    // ================================================================== 运行配置

    internal static class ConfigBuilder
    {
        private static readonly string[] OverrideKeys = new string[]
        {
            "port", "socks-port", "redir-port", "tproxy-port", "mixed-port",
            "allow-lan", "external-controller", "secret", "mode", "log-level",
            "interface-name", "routing-mark", "authentication", "bind-address"
        };

        public static string PickProfile()
        {
            string dir = Path.Combine(Paths.ClashHome, "profiles");
            if (!Directory.Exists(dir)) return null;

            try
            {
                string listFile = Path.Combine(dir, "list.yml");
                if (File.Exists(listFile))
                {
                    string[] lines = File.ReadAllLines(listFile, Encoding.UTF8);
                    int index = 0;
                    List<string> files = new List<string>();
                    foreach (string raw in lines)
                    {
                        string t = raw.Trim();
                        if (t.StartsWith("index:")) int.TryParse(t.Substring(6).Trim(), out index);
                        if (t.StartsWith("- time:")) files.Add(t.Substring(7).Trim().Trim('\'', '"'));
                    }
                    if (files.Count > 0)
                    {
                        if (index < 0 || index >= files.Count) index = 0;
                        string cand = Path.Combine(dir, files[index]);
                        if (File.Exists(cand)) return cand;
                    }
                }
            }
            catch { }

            string best = null;
            long bestLen = -1;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*.yml"))
                {
                    string name = Path.GetFileNameWithoutExtension(f);
                    long n;
                    if (!long.TryParse(name, out n)) continue;
                    long len = new FileInfo(f).Length;
                    if (len > bestLen) { bestLen = len; best = f; }
                }
            }
            catch { }
            return best;
        }

        // 老内核（Clash Premium 2022）不认 Mihomo 的两种写法：
        //   hosts: { domain: [ip1, ip2] }
        //   dns.nameserver-policy: { domain: [doh1, doh2] }
        // 这里把这类「标量位置写成序列」的条目降级成取第一个值，其余原样保留。
        private static List<string> NormalizeYaml(string[] lines)
        {
            List<string> outp = new List<string>();
            int i = 0;
            while (i < lines.Length)
            {
                string line = lines[i];
                string trimmed = line.TrimStart();
                int indent = line.Length - trimmed.Length;

                bool isTarget =
                    (indent == 0 && trimmed.StartsWith("hosts:", StringComparison.Ordinal)) ||
                    (indent == 2 && trimmed.StartsWith("nameserver-policy:", StringComparison.Ordinal));

                outp.Add(line);
                i++;
                if (!isTarget) continue;

                int blockIndent = indent;
                while (i < lines.Length)
                {
                    string l = lines[i];
                    string t = l.TrimStart();
                    int ind = l.Length - t.Length;

                    if (t.Length > 0 && ind <= blockIndent) break;   // 块结束

                    if (t.EndsWith(":") && t.Length > 1)
                    {
                        int entryIndent = ind;
                        int j = i + 1;
                        bool hasSeq = false;
                        List<string> items = new List<string>();
                        while (j < lines.Length)
                        {
                            string l2 = lines[j];
                            string t2 = l2.TrimStart();
                            if (t2.Length == 0) { j++; continue; }
                            int ind2 = l2.Length - t2.Length;
                            if (ind2 <= entryIndent) break;
                            if (t2.StartsWith("- "))
                            {
                                hasSeq = true;
                                items.Add(t2.Substring(2).Trim().Trim('\'', '"'));
                                j++;
                                continue;
                            }
                            hasSeq = false;
                            break;
                        }
                        if (hasSeq && items.Count > 0)
                        {
                            outp.Add(l.TrimEnd() + " " + items[0]);
                            i = j;
                            continue;
                        }
                    }

                    outp.Add(l);
                    i++;
                }
            }
            return outp;
        }

        public static string Build(int proxyPort, int apiPort)
        {
            string profile = ProfileStore.ActiveProfile();
            string source = "ClashKit 导入";
            if (profile == null)
            {
                profile = PickProfile();
                source = "Clash for Windows";
            }
            if (profile == null) throw new Exception("找不到 Clash 订阅配置，请先在「导入订阅」里导入一个地址");

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# generated by ClashKit at " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("# source profile: " + Path.GetFileName(profile));
            sb.AppendLine("mixed-port: " + proxyPort);
            sb.AppendLine("allow-lan: false");
            sb.AppendLine("mode: rule");
            sb.AppendLine("log-level: info");
            sb.AppendLine("external-controller: 127.0.0.1:" + apiPort);
            sb.AppendLine("secret: \"\"");

            List<string> normalized = NormalizeYaml(File.ReadAllLines(profile, Encoding.UTF8));
            List<string> kept = new List<string>();
            foreach (string line in normalized)
            {
                bool skip = false;
                foreach (string key in OverrideKeys)
                {
                    if (line.StartsWith(key + ":", StringComparison.Ordinal)) { skip = true; break; }
                }
                if (!skip) kept.Add(line);
            }

            // 手动「不走代理的域名」：插到 rules: 最前面（mihomo 首个命中生效）
            List<string> badLines;
            List<string> direct = DirectRules.LoadRules(out badLines);
            if (badLines.Count > 0) Log.Write("直连域名有 " + badLines.Count + " 行无法识别，已忽略");
            bool injected;
            List<string> finalLines = InjectDirectRules(kept, direct, out injected);
            if (direct.Count > 0)
                Log.Write("直连域名：" + (injected ? ("已注入 " + direct.Count + " 条到 rules 最前") : "未能注入（订阅的 rules 不是块状写法）"));

            foreach (string line in finalLines) sb.AppendLine(line);

            Paths.Ensure();
            File.WriteAllText(Paths.RuntimeConfig, sb.ToString(), new UTF8Encoding(false));
            Log.Write("已生成运行配置（来源 " + source + " / " + Path.GetFileName(profile) + "）");
            return Paths.RuntimeConfig;
        }

        // 把我们自己的直连规则插到 rules: 的第一条之前。
        // 兼容块状列表（缩进 0 / 2 / 4）与文件末尾没有 rules 的情况；流式 rules: [...] 不处理并返回 injected=false。
        public static List<string> InjectDirectRules(List<string> lines, List<string> rules, out bool injected)
        {
            injected = false;
            List<string> outp = new List<string>(lines.Count + (rules == null ? 0 : rules.Count) + 2);
            if (rules == null || rules.Count == 0) { outp.AddRange(lines); return outp; }

            int keyIdx = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith("rules:", StringComparison.Ordinal)) { keyIdx = i; break; }
            }

            if (keyIdx < 0)
            {
                outp.AddRange(lines);
                outp.Add("rules:");
                foreach (string r in rules) outp.Add("- " + r);
                injected = true;
                return outp;
            }

            string rest = lines[keyIdx].Substring(6).Trim();
            if (rest.Length > 0 && !rest.StartsWith("#"))
            {
                outp.AddRange(lines);   // 流式写法或不认识的内容，保持原样
                return outp;
            }

            string indent = "";
            for (int i = keyIdx + 1; i < lines.Count; i++)
            {
                string t = lines[i].TrimStart();
                if (t.Length == 0 || t.StartsWith("#")) continue;
                if (t.StartsWith("- ")) indent = lines[i].Substring(0, lines[i].Length - t.Length);
                break;
            }

            for (int i = 0; i <= keyIdx; i++) outp.Add(lines[i]);
            foreach (string r in rules) outp.Add(indent + "- " + r);
            for (int i = keyIdx + 1; i < lines.Count; i++) outp.Add(lines[i]);
            injected = true;
            return outp;
        }
    }

    // ================================================================== 内核 API

    internal static class ClashApi
    {
        public static int Port = 19090;

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        public static string BaseUrl { get { return "http://127.0.0.1:" + Port; } }

        public static Dictionary<string, object> Get(string path, int timeoutMs)
        {
            return Request("GET", path, null, timeoutMs);
        }

        public static Dictionary<string, object> Request(string method, string path, string body, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(BaseUrl + path);
            req.Method = method;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Proxy = null;
            if (body != null)
            {
                req.ContentType = "application/json";
                byte[] data = Encoding.UTF8.GetBytes(body);
                req.ContentLength = data.Length;
                using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
            }
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                string text = sr.ReadToEnd();
                if (string.IsNullOrEmpty(text)) return new Dictionary<string, object>();
                object parsed = Json.DeserializeObject(text);
                Dictionary<string, object> d = parsed as Dictionary<string, object>;
                return d ?? new Dictionary<string, object>();
            }
        }

        public static bool Ping(int timeoutMs)
        {
            try { Get("/configs", timeoutMs); return true; }
            catch { return false; }
        }

        // 取所有可选择的组（Selector / URLTest / Fallback / LoadBalance）
        public static List<string> GetGroups()
        {
            List<string> groups = new List<string>();
            try
            {
                Dictionary<string, object> root = Get("/proxies", 2500);
                object proxiesObj;
                if (!root.TryGetValue("proxies", out proxiesObj)) return groups;
                Dictionary<string, object> proxies = proxiesObj as Dictionary<string, object>;
                if (proxies == null) return groups;

                foreach (KeyValuePair<string, object> kv in proxies)
                {
                    Dictionary<string, object> p = kv.Value as Dictionary<string, object>;
                    if (p == null) continue;
                    object type;
                    if (!p.TryGetValue("type", out type)) continue;
                    string t = Convert.ToString(type);
                    if (t == "Selector" || t == "URLTest" || t == "Fallback" || t == "LoadBalance")
                        groups.Add(kv.Key);
                }
            }
            catch { }
            return groups;
        }

        public static string GetNow(string group)
        {
            try
            {
                Dictionary<string, object> root = Get("/proxies", 2500);
                object proxiesObj;
                if (!root.TryGetValue("proxies", out proxiesObj)) return null;
                Dictionary<string, object> proxies = proxiesObj as Dictionary<string, object>;
                if (proxies == null) return null;
                Dictionary<string, object> g = GetDict(proxies, group);
                if (g == null) return null;
                object now;
                return g.TryGetValue("now", out now) ? Convert.ToString(now) : null;
            }
            catch { return null; }
        }

        public static List<string> GetNodes(string group)
        {
            List<string> nodes = new List<string>();
            try
            {
                Dictionary<string, object> root = Get("/proxies", 2500);
                object proxiesObj;
                if (!root.TryGetValue("proxies", out proxiesObj)) return nodes;
                Dictionary<string, object> proxies = proxiesObj as Dictionary<string, object>;
                if (proxies == null) return nodes;
                Dictionary<string, object> g = GetDict(proxies, group);
                if (g == null) return nodes;
                object all;
                if (!g.TryGetValue("all", out all)) return nodes;
                object[] arr = all as object[];
                if (arr == null) return nodes;
                foreach (object o in arr) nodes.Add(Convert.ToString(o));
            }
            catch { }
            return nodes;
        }

        public static string GetMode()
        {
            try
            {
                Dictionary<string, object> cfg = Get("/configs", 2000);
                object mode;
                return cfg.TryGetValue("mode", out mode) ? Convert.ToString(mode) : null;
            }
            catch { return null; }
        }

        public static bool SetMode(string mode)
        {
            try
            {
                Request("PATCH", "/configs", "{\"mode\":\"" + mode + "\"}", 2500);
                Log.Write("切换模式为 " + mode);
                return true;
            }
            catch (Exception ex) { Log.Write("切换模式失败：" + ex.Message); return false; }
        }

        public static bool Select(string group, string node)
        {
            try
            {
                string body = "{\"name\":" + Quote(node) + "}";
                Request("PUT", "/proxies/" + Uri.EscapeDataString(group), body, 3000);
                Log.Write("切换节点 " + group + " -> " + node);
                return true;
            }
            catch (Exception ex) { Log.Write("切换节点失败：" + ex.Message); return false; }
        }

        public static int TestDelay(string node)
        {
            string path = "/proxies/" + Uri.EscapeDataString(node) +
                          "/delay?timeout=3000&url=" + Uri.EscapeDataString("http://www.gstatic.com/generate_204");
            try
            {
                Dictionary<string, object> r = Get(path, 5000);
                object d;
                if (r.TryGetValue("delay", out d)) return Convert.ToInt32(d);
            }
            catch { }
            return -1;
        }

        public static long[] GetTraffic()
        {
            try
            {
                Dictionary<string, object> r = Get("/connections", 1800);
                long up = 0, down = 0;
                object o;
                if (r.TryGetValue("uploadTotal", out o)) up = Convert.ToInt64(o);
                if (r.TryGetValue("downloadTotal", out o)) down = Convert.ToInt64(o);
                return new long[] { up, down };
            }
            catch { return null; }
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v)) return null;
            return v as Dictionary<string, object>;
        }

        // 热重载配置文件（不重启内核）；失败返回 false，调用方退回停→启
        public static bool ReloadConfig(string path)
        {
            try
            {
                string body = "{\"path\":" + Quote(path) + "}";
                Request("PUT", "/configs", body, 4000);
                return true;
            }
            catch { return false; }
        }

        private static string Quote(string s)
        {
            return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }
    }

    // ================================================================== 分组同步

    internal static class SelectionSync
    {
        private static List<KeyValuePair<string, string>> ReadSelections(string clashHome)
        {
            List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>();
            try
            {
                string f = Path.Combine(clashHome, "profiles", "list.yml");
                if (!File.Exists(f)) return list;
                bool inSel = false;
                string curName = null;
                foreach (string raw in File.ReadAllLines(f, Encoding.UTF8))
                {
                    string trimmed = raw.Trim();
                    if (trimmed == "selected:") { inSel = true; curName = null; continue; }
                    if (!inSel) continue;
                    if (trimmed.StartsWith("- name:")) curName = trimmed.Substring(7).Trim().Trim('\'', '"');
                    else if (trimmed.StartsWith("now:") && curName != null)
                    {
                        list.Add(new KeyValuePair<string, string>(curName, trimmed.Substring(4).Trim().Trim('\'', '"')));
                        curName = null;
                    }
                    else if (trimmed.Length > 0 && !trimmed.StartsWith("-")) inSel = false;
                }
            }
            catch { }
            return list;
        }

        public static void Apply(string clashHome)
        {
            List<KeyValuePair<string, string>> sel = ReadSelections(clashHome);
            if (sel.Count == 0) { Log.Write("没有需要同步的分组选择"); return; }
            int ok = 0;
            foreach (KeyValuePair<string, string> kv in sel)
            {
                if (ClashApi.Select(kv.Key, kv.Value)) ok++;
            }
            Log.Write("分组选择同步完成：" + ok + "/" + sel.Count);
        }
    }

    // ================================================================== 离线节点

    // 不启动内核时直接从当前订阅读取 proxy-groups / proxies，把分组和节点名称提供给界面预览。
    internal class OfflineCatalog
    {
        public readonly List<string> Groups = new List<string>();
        private readonly Dictionary<string, List<string>> _members = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        // 取某个分组的成员名称；分组不存在时返回空列表。
        public List<string> GetMembers(string group)
        {
            List<string> list;
            if (group != null && _members.TryGetValue(group, out list))
            {
                return new List<string>(list);
            }
            return new List<string>();
        }

        // 读取当前生效的订阅（ClashKit 导入优先，否则回退 CFW）并解析。
        public static OfflineCatalog LoadCurrent()
        {
            string profile = ProfileStore.ActiveProfile();
            if (string.IsNullOrEmpty(profile))
            {
                profile = ConfigBuilder.PickProfile();
            }
            if (string.IsNullOrEmpty(profile) || !File.Exists(profile))
            {
                return null;
            }
            try
            {
                return Parse(File.ReadAllLines(profile, Encoding.UTF8));
            }
            catch
            {
                return null;
            }
        }

        // 解析订阅文本里的 proxy-groups 成员；没有分组时用 proxies 生成一个 GLOBAL 分组。
        public static OfflineCatalog Parse(string[] lines)
        {
            OfflineCatalog result = new OfflineCatalog();
            int groupsStart, groupsEnd, proxiesStart, proxiesEnd;
            bool hasGroups = FindTopLevelBlock(lines, "proxy-groups", out groupsStart, out groupsEnd);
            bool hasProxies = FindTopLevelBlock(lines, "proxies", out proxiesStart, out proxiesEnd);
            if (hasGroups)
            {
                result.ReadGroups(lines, groupsStart, groupsEnd);
            }
            if (result.Groups.Count == 0 && hasProxies)
            {
                List<string> proxyNames = ReadProxyNames(lines, proxiesStart, proxiesEnd);
                if (proxyNames.Count > 0)
                {
                    result.Groups.Add("GLOBAL");
                    result._members["GLOBAL"] = proxyNames;
                }
            }
            return result;
        }

        // 读取一个分组块里的每个列表项，保留列表项下的原始缩进行。
        private void ReadGroups(string[] lines, int start, int end)
        {
            foreach (List<string> item in ReadItems(lines, start, end))
            {
                string first = FirstContent(item);
                string flowName;
                if (first != null && TryGetFlowName(first, out flowName))
                {
                    AddGroup(flowName, ReadFlowProxies(first));
                    continue;
                }

                string name = null;
                List<string> members = new List<string>();
                for (int i = 0; i < item.Count; i++)
                {
                    string t = item[i].Trim();
                    if (t.Length == 0 || t.StartsWith("#", StringComparison.Ordinal)) continue;
                    if (name == null && t.StartsWith("name:", StringComparison.Ordinal))
                    {
                        name = ParseScalar(t.Substring(5));
                        continue;
                    }
                    if (!t.StartsWith("proxies:", StringComparison.Ordinal)) continue;

                    string rest = t.Substring(8).Trim();
                    if (rest.StartsWith("[", StringComparison.Ordinal))
                    {
                        members.AddRange(ParseFlowList(rest));
                    }
                    else if (rest.Length == 0)
                    {
                        for (int j = i + 1; j < item.Count; j++)
                        {
                            string nt = item[j].Trim();
                            if (nt.Length == 0 || nt.StartsWith("#", StringComparison.Ordinal)) continue;
                            if (!nt.StartsWith("- ", StringComparison.Ordinal)) break;
                            string value = ParseScalar(nt.Substring(2));
                            if (value.Length > 0) members.Add(value);
                        }
                    }
                }
                AddGroup(name, members);
            }
        }

        // 读取 proxies 块里的名称（兼容块状映射和订阅常用的单行 JSON 写法）。
        private static List<string> ReadProxyNames(string[] lines, int start, int end)
        {
            List<string> names = new List<string>();
            foreach (List<string> item in ReadItems(lines, start, end))
            {
                string first = FirstContent(item);
                string flowName;
                if (first != null && TryGetFlowName(first, out flowName))
                {
                    names.Add(flowName);
                    continue;
                }
                for (int i = 0; i < item.Count; i++)
                {
                    string t = item[i].Trim();
                    if (t.StartsWith("name:", StringComparison.Ordinal))
                    {
                        string value = ParseScalar(t.Substring(5));
                        if (value.Length > 0) names.Add(value);
                        break;
                    }
                }
            }
            return names;
        }

        // 找到顶层 `key:` 块的起止行；只处理块状写法，行内列表/映射不作为块。
        private static bool FindTopLevelBlock(string[] lines, string key, out int start, out int end)
        {
            start = end = -1;
            string marker = key + ":";
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                if (raw.Length == 0 || char.IsWhiteSpace(raw[0])) continue;
                if (!raw.StartsWith(marker, StringComparison.Ordinal)) continue;
                string rest = raw.Substring(marker.Length).Trim();
                if (rest.Length > 0 && !rest.StartsWith("#", StringComparison.Ordinal)) continue;

                int j = i + 1;
                while (j < lines.Length)
                {
                    string l = lines[j];
                    string t = l.Trim();
                    if (t.Length == 0 || t.StartsWith("#", StringComparison.Ordinal))
                    {
                        j++;
                        continue;
                    }
                    if (!char.IsWhiteSpace(l[0]))
                    {
                        if (t == "---" || t == "...") break;
                        if (!t.StartsWith("-", StringComparison.Ordinal)) break;
                    }
                    j++;
                }
                start = i + 1;
                end = j - 1;
                return true;
            }
            return false;
        }

        // 把块里的 YAML 列表按顶层列表项拆开；每个列表项保留原始后续行。
        private static List<List<string>> ReadItems(string[] lines, int start, int end)
        {
            List<List<string>> items = new List<List<string>>();
            int listIndent = -1;
            List<string> current = null;
            for (int i = start; i <= end; i++)
            {
                string raw = lines[i];
                string trimmed = raw.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                {
                    if (current != null) current.Add(raw);
                    continue;
                }
                int indent = 0;
                while (indent < raw.Length && raw[indent] == ' ') indent++;
                bool isDash = trimmed == "-" || trimmed.StartsWith("- ", StringComparison.Ordinal);
                if (listIndent < 0)
                {
                    if (!isDash) continue;
                    listIndent = indent;
                }
                if (indent == listIndent && isDash)
                {
                    current = new List<string>();
                    items.Add(current);
                    current.Add(trimmed == "-" ? "" : trimmed.Substring(2));
                }
                else if (current != null)
                {
                    current.Add(raw);
                }
            }
            return items;
        }

        // 返回列表项里的第一个有内容的行。
        private static string FirstContent(List<string> item)
        {
            foreach (string raw in item)
            {
                string t = raw.Trim();
                if (t.Length > 0 && !t.StartsWith("#", StringComparison.Ordinal)) return t;
            }
            return null;
        }

        // 把单行/多行折叠映射里的第一个 name 字段取出来。
        private static bool TryGetFlowName(string text, out string name)
        {
            name = null;
            string s = (text ?? "").Trim();
            if (!s.StartsWith("{", StringComparison.Ordinal)) return false;
            string inner = StripOuter(s, '{', '}');
            foreach (string field in SplitFlowFields(inner))
            {
                int colon = FindColon(field);
                if (colon < 0) continue;
                if (!string.Equals(ParseScalar(field.Substring(0, colon)), "name", StringComparison.OrdinalIgnoreCase)) continue;
                name = ParseScalar(field.Substring(colon + 1));
                return name.Length > 0;
            }
            return false;
        }

        // 取折叠映射里 `proxies: [...]` 的值。
        private static List<string> ReadFlowProxies(string text)
        {
            List<string> list = new List<string>();
            string s = (text ?? "").Trim();
            if (!s.StartsWith("{", StringComparison.Ordinal)) return list;
            foreach (string field in SplitFlowFields(StripOuter(s, '{', '}')))
            {
                int colon = FindColon(field);
                if (colon < 0) continue;
                if (!string.Equals(ParseScalar(field.Substring(0, colon)), "proxies", StringComparison.OrdinalIgnoreCase)) continue;
                list.AddRange(ParseFlowList(field.Substring(colon + 1)));
                break;
            }
            return list;
        }

        // 去掉外层括号（只接受成对括号）。
        private static string StripOuter(string s, char left, char right)
        {
            string t = (s ?? "").Trim();
            if (t.Length >= 2 && t[0] == left && t[t.Length - 1] == right)
            {
                return t.Substring(1, t.Length - 2);
            }
            return t;
        }

        // 解析 `[a, b, c]` 这种行内列表。
        private static List<string> ParseFlowList(string input)
        {
            List<string> list = new List<string>();
            string s = (input ?? "").Trim();
            int start = s.IndexOf('[');
            int end = s.LastIndexOf(']');
            if (start < 0 || end <= start) return list;
            foreach (string part in SplitFlowFields(s.Substring(start + 1, end - start - 1)))
            {
                string value = ParseScalar(part.Trim());
                if (value.Length > 0) list.Add(value);
            }
            return list;
        }

        // 按顶层逗号拆折叠集合，保留引号内的逗号与嵌套括号。
        private static List<string> SplitFlowFields(string s)
        {
            List<string> fields = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool inSingle = false;
            bool inDouble = false;
            int depth = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (inSingle)
                {
                    cur.Append(c);
                    if (c == '\'')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '\'')
                        {
                            cur.Append(s[++i]);
                        }
                        else
                        {
                            inSingle = false;
                        }
                    }
                    continue;
                }
                if (inDouble)
                {
                    cur.Append(c);
                    if (c == '\\' && i + 1 < s.Length)
                    {
                        cur.Append(s[++i]);
                    }
                    else if (c == '"')
                    {
                        inDouble = false;
                    }
                    continue;
                }
                if (c == '\'')
                {
                    inSingle = true;
                    cur.Append(c);
                    continue;
                }
                if (c == '"')
                {
                    inDouble = true;
                    cur.Append(c);
                    continue;
                }
                if (c == '[' || c == '{') depth++;
                else if ((c == ']' || c == '}') && depth > 0) depth--;
                if (c == ',' && depth == 0)
                {
                    fields.Add(cur.ToString());
                    cur.Length = 0;
                    continue;
                }
                cur.Append(c);
            }
            if (cur.Length > 0) fields.Add(cur.ToString());
            return fields;
        }

        // 找字段名和值之间的冒号，跳过引号内的冒号。
        private static int FindColon(string s)
        {
            bool inSingle = false;
            bool inDouble = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (inSingle)
                {
                    if (c == '\'')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '\'') i++;
                        else inSingle = false;
                    }
                    continue;
                }
                if (inDouble)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inDouble = false;
                    continue;
                }
                if (c == '\'') inSingle = true;
                else if (c == '"') inDouble = true;
                else if (c == ':') return i;
            }
            return -1;
        }

        // 解析一个 YAML 标量：支持单/双引号、转义以及去掉行尾注释。
        private static string ParseScalar(string input)
        {
            string s = (input ?? "").Trim();
            if (s.Length == 0) return "";
            char q = s[0];
            if (q == '\'' || q == '"')
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 1; i < s.Length; i++)
                {
                    char c = s[i];
                    if (q == '\'')
                    {
                        if (c == '\'')
                        {
                            if (i + 1 < s.Length && s[i + 1] == '\'')
                            {
                                sb.Append('\'');
                                i++;
                                continue;
                            }
                            return sb.ToString();
                        }
                        sb.Append(c);
                        continue;
                    }
                    if (c == '\\' && i + 1 < s.Length)
                    {
                        char n = s[++i];
                        if (n == 'n') sb.Append('\n');
                        else if (n == 'r') sb.Append('\r');
                        else if (n == 't') sb.Append('\t');
                        else if (n == 'u' && i + 4 < s.Length)
                        {
                            int code;
                            if (int.TryParse(s.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber,
                                    System.Globalization.CultureInfo.InvariantCulture, out code))
                            {
                                sb.Append((char)code);
                                i += 4;
                            }
                            else
                            {
                                sb.Append('u');
                            }
                        }
                        else
                        {
                            sb.Append(n);
                        }
                        continue;
                    }
                    if (c == '"') return sb.ToString();
                    sb.Append(c);
                }
                return sb.ToString();
            }
            int hash = s.IndexOf(" #", StringComparison.Ordinal);
            if (hash >= 0) s = s.Substring(0, hash);
            return s.Trim();
        }

        // 加入一个分组；重名时只更新成员，不重复添加下拉项。
        private void AddGroup(string name, List<string> members)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (!_members.ContainsKey(name)) Groups.Add(name);
            _members[name] = members;
        }
    }

    // ================================================================== 内核进程

    // 代理端口被其他程序监听时抛出：界面据此提示占用进程，并允许用户确认后关闭它。
    internal class PortInUseException : Exception
    {
        public readonly int Port;
        public readonly List<int> Pids;

        public PortInUseException(int port, List<int> pids)
            : base("端口 " + port + " 已被占用")
        {
            Port = port;
            Pids = pids ?? new List<int>();
        }
    }

    internal class CoreRunner
    {
        public int ProxyPort;
        public int ApiPort;

        private Process _proc;
        private readonly object _gate = new object();
        private bool _stopping;
        private int _corePid;
        private string _coreExe;

        public Action UnexpectedExit;

        public CoreRunner()
        {
            ProxyPort = Settings.GetInt("ProxyPort", 7890);
            ApiPort = Settings.GetInt("ApiPort", 19090);
            ClashApi.Port = ApiPort;
        }

        public bool Running
        {
            get
            {
                lock (_gate)
                {
                    try { return _proc != null && !_proc.HasExited; }
                    catch { return false; }
                }
            }
        }

        private static bool CanWriteDir(string dir)
        {
            try
            {
                string f = Path.Combine(dir, ".ck_wtest");
                File.WriteAllText(f, "1");
                File.Delete(f);
                return true;
            }
            catch { return false; }
        }

        private static string ExeDirHome()
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                if (string.IsNullOrEmpty(exeDir)) return null;
                string h = Path.Combine(exeDir, "home");
                return Directory.Exists(h) ? h : null;
            }
            catch { return null; }
        }

        // 内核需要一个 -d 目录放 geo 数据：优先用安装目录旁的 home，其次用数据目录下的 home
        public static string CoreHome
        {
            get
            {
                string exeHome = ExeDirHome();
                if (exeHome != null && CanWriteDir(exeHome)) return exeHome;
                return Path.Combine(Paths.BaseDir, "home");
            }
        }

        // 缺什么 geo 文件就从安装目录 / CFW 目录补
        private static void EnsureCoreHome()
        {
            string home = CoreHome;
            try { Directory.CreateDirectory(home); } catch { }

            string[] geoFiles = new string[]
            {
                "Country.mmdb", "country.mmdb", "Country-lite.mmdb",
                "geosite.dat", "GeoSite.dat", "geoip.dat", "GeoIP.dat", "geoip.metadb"
            };
            string exeHome = ExeDirHome();

            foreach (string name in geoFiles)
            {
                try
                {
                    string dst = Path.Combine(home, name);
                    if (File.Exists(dst)) continue;

                    if (exeHome != null)
                    {
                        string a = Path.Combine(exeHome, name);
                        if (!string.Equals(a, dst, StringComparison.OrdinalIgnoreCase) && File.Exists(a))
                        {
                            File.Copy(a, dst, false);
                            continue;
                        }
                    }
                    string src = Path.Combine(Paths.ClashHome, name);
                    if (File.Exists(src)) File.Copy(src, dst, false);
                }
                catch { }
            }
        }

        public static string FindCoreExe()
        {
            string env = Environment.GetEnvironmentVariable("CLASHKIT_CORE");
            if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;

            string configured = Settings.Get("CorePath", null);
            if (!string.IsNullOrEmpty(configured) && File.Exists(configured)) return configured;

            // 程序自身所在目录（安装包可能装到自定义路径）
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                if (!string.IsNullOrEmpty(exeDir))
                {
                    string m = Path.Combine(exeDir, "mihomo.exe");
                    if (File.Exists(m)) return m;
                    string c = Path.Combine(exeDir, "clash-win64.exe");
                    if (File.Exists(c)) return c;
                }
            }
            catch { }

            // ClashKit 自带内核：优先 mihomo（支持新格式订阅），其次老 clash
            string mihomo = Path.Combine(Paths.BaseDir, "mihomo.exe");
            if (File.Exists(mihomo)) return mihomo;

            string local = Path.Combine(Paths.BaseDir, "clash-win64.exe");
            if (File.Exists(local)) return local;

            List<string> candidates = new List<string>(new string[]
            {
                @"D:\Clash.for.Windows",
                @"C:\Program Files\Clash for Windows",
                @"C:\Program Files (x86)\Clash for Windows"
            });
            string[] uninstallKeys = new string[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };
            foreach (string uk in uninstallKeys)
            {
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(uk))
                    {
                        if (k == null) continue;
                        foreach (string sub in k.GetSubKeyNames())
                        {
                            using (RegistryKey s = k.OpenSubKey(sub))
                            {
                                if (s == null) continue;
                                string name = s.GetValue("DisplayName") as string;
                                if (name == null || name.IndexOf("Clash", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                string loc = s.GetValue("InstallLocation") as string;
                                if (!string.IsNullOrEmpty(loc)) candidates.Add(loc);
                            }
                        }
                    }
                }
                catch { }
            }

            foreach (string b in candidates)
            {
                try
                {
                    if (!Directory.Exists(b)) continue;
                    string[] tryPaths = new string[]
                    {
                        Path.Combine(b, "resources", "static", "files", "win", "x64", "clash-win64.exe"),
                        Path.Combine(b, "resources", "static", "files", "win", "clash-win64.exe"),
                        Path.Combine(b, "clash-win64.exe")
                    };
                    foreach (string tp in tryPaths) if (File.Exists(tp)) return tp;
                    string[] found = Directory.GetFiles(b, "clash-win64.exe", SearchOption.AllDirectories);
                    if (found.Length > 0) return found[0];
                }
                catch { }
            }

            foreach (string drive in new string[] { @"D:\", @"C:\", @"E:\" })
            {
                try
                {
                    if (!Directory.Exists(drive)) continue;
                    foreach (string d in Directory.GetDirectories(drive))
                    {
                        string name = Path.GetFileName(d);
                        if (name.IndexOf("clash", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        string[] found = Directory.GetFiles(d, "clash-win64.exe", SearchOption.AllDirectories);
                        if (found.Length > 0) return found[0];
                    }
                }
                catch { }
            }
            return null;
        }

        public void Start()
        {
            if (WaitPort(ProxyPort, 300))
                throw new PortInUseException(ProxyPort, FindPortOwners(ProxyPort));

            // Windows 可能把整段端口留给 Hyper-V / WSL：没人监听，但内核绑定会 AccessDenied。
            // 拉起内核前先验证能否绑定，能避开就自动改用相邻端口，避免界面空等超时。
            string bindError;
            if (!CanBindPort(ProxyPort, out bindError))
            {
                int preferredPort = ProxyPort;
                int fallbackPort = FindBindablePort(preferredPort + 1, 200);
                if (fallbackPort <= 0)
                {
                    throw new Exception("端口 " + preferredPort + " 无法绑定（" + bindError + "），相邻端口也不可用；请在 settings.ini 改 ProxyPort");
                }
                ProxyPort = fallbackPort;
                Log.Write("代理端口 " + preferredPort + " 无法绑定（" + bindError + "），自动改用 " + fallbackPort);
            }

            string exe = FindCoreExe();
            if (exe == null) throw new Exception("找不到 clash-win64.exe，请放到 " + Paths.BaseDir + " 或在 settings.ini 指定 CorePath");

            string cfg = ConfigBuilder.Build(ProxyPort, ApiPort);

            Paths.Ensure();
            EnsureCoreHome();
            string coreHome = CoreHome;
            if (!Directory.Exists(coreHome))
            {
                throw new Exception("无法创建内核工作目录：" + coreHome);
            }
            CoreLogBuffer.Clear();
            try { if (File.Exists(Paths.CoreLog)) File.Delete(Paths.CoreLog); } catch { }

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = "-d \"" + coreHome + "\" -f \"" + cfg + "\"";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            // 工作目录不能依赖 Clash for Windows 的 ~/.config/clash：没装过 CFW 的机器上该目录不存在，
            // Process.Start 会直接报「目录名称无效」。用与 -d 一致的、刚刚确保存在的内核目录。
            psi.WorkingDirectory = coreHome;

            Process p = new Process();
            p.StartInfo = psi;
            p.EnableRaisingEvents = true;
            p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { AppendCoreLog(e.Data); };
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { AppendCoreLog(e.Data); };
            p.Exited += delegate
            {
                Log.Write("clash 内核进程已退出，退出码 " + SafeExitCode(p));
                bool expected;
                lock (_gate) { expected = _stopping; }
                if (!expected)
                {
                    Log.Write("内核是意外退出，立刻清理系统代理");
                    try { SystemProxy.Disable(); } catch { }
                    Action handler = UnexpectedExit;
                    if (handler != null) { try { handler(); } catch { } }
                }
            };

            lock (_gate) { _proc = p; }
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            lock (_gate)
            {
                _corePid = p.Id;
                _coreExe = exe;
            }

            try { File.WriteAllText(Paths.CorePid, p.Id.ToString()); } catch { }
            Log.Write("clash 内核已启动，PID=" + p.Id);

            if (!WaitPort(ProxyPort, 15000))
            {
                Stop();
                throw new Exception("内核启动超时：15 秒内 " + ProxyPort + " 端口没有监听，请看 core.log");
            }
            Log.Write("内核端口 " + ProxyPort + " 已就绪");

            if (!WaitApi(6000))
            {
                Stop();
                throw new Exception("内核 API 未响应，可能配置有误，请看 core.log");
            }
            try { SelectionSync.Apply(Paths.ClashHome); }
            catch (Exception ex) { Log.Write("分组同步异常：" + ex.Message); }
        }

        private static bool WaitApi(int timeoutMs)
        {
            int waited = 0;
            while (waited < timeoutMs)
            {
                if (ClashApi.Ping(800)) return true;
                Thread.Sleep(150);
                waited += 150;
            }
            return false;
        }

        private static int SafeExitCode(Process p)
        {
            try { return p.ExitCode; } catch { return -1; }
        }

        private static void AppendCoreLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            CoreLogBuffer.Add(line);
            try { File.AppendAllText(Paths.CoreLog, line + Environment.NewLine, Encoding.UTF8); } catch { }
        }

        // 解析 netstat 的一个地址列（如 127.0.0.1:7890 / [::]:7890），返回端口号。
        private static int EndpointPort(string endpoint)
        {
            int i = endpoint.LastIndexOf(':');
            int port;
            if (i < 0 || !int.TryParse(endpoint.Substring(i + 1), out port))
            {
                return -1;
            }
            return port;
        }

        // 找出正在监听指定 TCP 端口的进程 PID；对端端口为 0 用于只保留 LISTENING 行。
        public static List<int> FindPortOwners(int port)
        {
            List<int> pids = new List<int>();
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("netstat.exe", "-ano");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                using (Process p = Process.Start(psi))
                {
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    foreach (string raw in output.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] cols = raw.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (cols.Length < 5) continue;
                        if (!string.Equals(cols[0], "TCP", StringComparison.OrdinalIgnoreCase)) continue;
                        if (EndpointPort(cols[1]) != port) continue;
                        if (EndpointPort(cols[2]) != 0) continue;
                        int pid;
                        if (!int.TryParse(cols[cols.Length - 1], out pid)) continue;
                        if (pid > 0 && !pids.Contains(pid)) pids.Add(pid);
                    }
                }
            }
            catch { }
            return pids;
        }

        // 判断本机回环端口当前能否绑定；用于提前发现被系统保留的端口。
        private static bool CanBindPort(int port, out string error)
        {
            error = "";
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (listener != null)
                {
                    try { listener.Stop(); } catch { }
                }
            }
        }

        // 从 startPort 起向后找第一个能绑定的端口；找不到返回 0。
        private static int FindBindablePort(int startPort, int maxTries)
        {
            int end = Math.Min(65535, startPort + maxTries - 1);
            for (int p = startPort; p <= end; p++)
            {
                string ignored;
                if (CanBindPort(p, out ignored))
                {
                    return p;
                }
            }
            return 0;
        }

        // 在 timeoutMs 内等待本机端口开始监听；按真实耗时计时，避免慢连接把超时拖长。
        public static bool WaitPort(int port, int timeoutMs)
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    using (TcpClient c = new TcpClient())
                    {
                        IAsyncResult ar = c.BeginConnect("127.0.0.1", port, null, null);
                        int remaining = timeoutMs - (int)clock.ElapsedMilliseconds;
                        if (remaining < 1)
                        {
                            remaining = 1;
                        }
                        if (remaining > 300)
                        {
                            remaining = 300;
                        }
                        if (ar.AsyncWaitHandle.WaitOne(remaining))
                        {
                            c.EndConnect(ar);
                            return true;
                        }
                    }
                }
                catch { }
                if (clock.ElapsedMilliseconds >= timeoutMs)
                {
                    break;
                }
                Thread.Sleep(120);
            }
            return false;
        }

        public void Stop()
        {
            Process p;
            int trackedPid;
            string trackedExe;
            lock (_gate)
            {
                p = _proc;
                _proc = null;
                _stopping = true;
                trackedPid = _corePid;
                trackedExe = _coreExe;
            }
            try
            {
                if (p != null && !p.HasExited)
                {
                    try { p.Kill(); } catch { }
                    try { p.WaitForExit(3000); } catch { }
                }
            }
            catch { }
            lock (_gate) { _stopping = false; }
            try { if (File.Exists(Paths.CorePid)) File.Delete(Paths.CorePid); } catch { }

            // 停内核后再确认它占用的代理端口真的释放了；杀不掉的遗留内核进程按 PID/路径补刀。
            if (trackedPid > 0)
            {
                int killed = KillOwnedPortOwners(ProxyPort, trackedPid, trackedExe);
                if (WaitPort(ProxyPort, 300))
                {
                    List<int> left = FindPortOwners(ProxyPort);
                    Log.Write("停止内核后端口 " + ProxyPort + " 仍被占用" +
                        (left.Count > 0 ? "（PID=" + JoinPids(left) + "）" : "") +
                        "，占用者不是本次启动的内核，未自动关闭");
                }
                else
                {
                    lock (_gate) { _corePid = 0; }
                    if (killed > 0)
                    {
                        Log.Write("已清理仍占用端口 " + ProxyPort + " 的遗留内核进程 " + killed + " 个");
                    }
                }
            }
            Log.Write("clash 内核已停止");
        }

        // 退出时的兜底：如果代理端口仍被本安装目录的内核占用（包括上次异常退出遗留的），结束它。
        public void ReleasePortOnExit()
        {
            if (!WaitPort(ProxyPort, 300))
            {
                return;
            }
            string exe = _coreExe;
            if (string.IsNullOrEmpty(exe))
            {
                try { exe = FindCoreExe(); } catch { }
            }
            int killed = KillOwnedPortOwners(ProxyPort, 0, exe);
            if (WaitPort(ProxyPort, 300))
            {
                List<int> left = FindPortOwners(ProxyPort);
                Log.Write("退出时端口 " + ProxyPort + " 仍被其他程序占用" +
                    (left.Count > 0 ? "（PID=" + JoinPids(left) + "）" : "") + "，未自动关闭");
            }
            else if (killed > 0)
            {
                Log.Write("退出清理：端口 " + ProxyPort + " 已释放");
            }
        }

        // 只结束本次启动的内核（同 PID 或同一可执行文件）仍占用的端口；其他程序不碰。
        private static int KillOwnedPortOwners(int port, int ownedPid, string ownedExe)
        {
            if (!WaitPort(port, 300))
            {
                return 0;
            }
            int killed = 0;
            int selfPid = Process.GetCurrentProcess().Id;
            foreach (int ownerPid in FindPortOwners(port))
            {
                if (ownerPid <= 4 || ownerPid == selfPid)
                {
                    continue;
                }
                Process owner = null;
                try
                {
                    owner = Process.GetProcessById(ownerPid);
                    bool isOwned = ownerPid == ownedPid;
                    if (!isOwned && !string.IsNullOrEmpty(ownedExe))
                    {
                        try
                        {
                            isOwned = string.Equals(
                                Path.GetFullPath(owner.MainModule.FileName),
                                Path.GetFullPath(ownedExe),
                                StringComparison.OrdinalIgnoreCase);
                        }
                        catch { }
                    }
                    if (!isOwned)
                    {
                        continue;
                    }
                    string ownerName = owner.ProcessName;
                    owner.Kill();
                    if (!owner.WaitForExit(2000))
                    {
                        Log.Write("端口清理：结束进程 " + ownerName + "（PID=" + ownerPid + "）超时");
                        continue;
                    }
                    killed++;
                    Log.Write("端口清理：已结束仍占用端口 " + port + " 的内核进程 " + ownerName + "（PID=" + ownerPid + "）");
                }
                catch (ArgumentException)
                {
                    // 进程已经自行退出，交给后面的端口检查判断。
                }
                catch (Exception ex)
                {
                    Log.Write("端口清理：结束 PID " + ownerPid + " 失败：" + ex.Message);
                }
                finally
                {
                    if (owner != null)
                    {
                        try { owner.Dispose(); } catch { }
                    }
                }
            }
            return killed;
        }

        // 把 PID 列表拼成日志里的逗号分隔字符串。
        private static string JoinPids(List<int> pids)
        {
            StringBuilder sb = new StringBuilder();
            foreach (int pid in pids)
            {
                if (sb.Length > 0)
                {
                    sb.Append(",");
                }
                sb.Append(pid);
            }
            return sb.ToString();
        }
    }

    // ================================================================== 看门狗

    internal static class Watchdog
    {
        public static void Run(int parentPid)
        {
            Log.Write("看门狗启动，监控父进程 PID=" + parentPid);
            try
            {
                Process parent = Process.GetProcessById(parentPid);
                parent.WaitForExit();
            }
            catch { }

            Log.Write("检测到父进程退出，开始即时清理");
            try { SystemProxy.Disable(); } catch (Exception ex) { Log.Write("看门狗关闭代理失败：" + ex.Message); }
            try { KillOrphanCore(); } catch (Exception ex) { Log.Write("看门狗结束内核失败：" + ex.Message); }
            Log.Write("看门狗清理完成，退出");
        }

        // 结束 core.pid 记录的遗留内核；mihomo 也要识别，避免父进程被强杀后端口被占着。
        private static void KillOrphanCore()
        {
            try
            {
                if (!File.Exists(Paths.CorePid)) return;
                int pid;
                if (!int.TryParse(File.ReadAllText(Paths.CorePid).Trim(), out pid)) return;
                Process p;
                try
                {
                    p = Process.GetProcessById(pid);
                }
                catch (ArgumentException)
                {
                    // 进程已不存在，清掉过期的 PID 文件即可。
                    try { File.Delete(Paths.CorePid); } catch { }
                    return;
                }
                try
                {
                    string name = p.ProcessName;
                    if (name.IndexOf("clash", StringComparison.OrdinalIgnoreCase) < 0 &&
                        name.IndexOf("mihomo", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        Log.Write("看门狗：PID=" + pid + " 不是内核进程（" + name + "），跳过");
                        return;
                    }
                    if (!p.HasExited)
                    {
                        p.Kill();
                        p.WaitForExit(3000);
                    }
                    Log.Write("看门狗已结束遗留内核 PID=" + pid);
                    try { File.Delete(Paths.CorePid); } catch { }
                }
                finally
                {
                    try { p.Dispose(); } catch { }
                }
            }
            catch (Exception ex)
            {
                Log.Write("看门狗结束遗留内核失败：" + ex.Message);
            }
        }
    }

    // ================================================================== 主界面

    internal class MainForm : Form
    {
        private readonly KitContext _ctx;

        private readonly Label _lblStatus;
        private readonly Label _lblAddr;
        private readonly Panel _dot;
        private readonly Panel _pill;
        private readonly Button _btnPower;
        private readonly Button _btnProxy;
        private readonly ComboBox _cmbMode;

        private readonly ComboBox _cmbGroup;
        private readonly Panel _nodeList;
        private readonly Button _btnDelay;
        private readonly Label _lblNodeHint;
        private readonly Panel _cardNode;

        private readonly List<string> _nodes = new List<string>();
        private readonly Dictionary<string, int> _delays = new Dictionary<string, int>(StringComparer.Ordinal);
        private string _currentNode;
        private string _selectedNode;

        private readonly Label _lblUp;
        private readonly Label _lblDown;
        private readonly Label _lblTotal;
        private readonly Label _footer;
        private readonly TextBox _txtLog;
        private readonly Panel _logWrap;
        private readonly Panel _cardLog;
        private readonly Button _btnLogToggle;
        private readonly Button _btnClear;
        private bool _logOpen;

        private readonly ToolTip _tip = new ToolTip();
        private readonly System.Windows.Forms.Timer _timer;
        private readonly System.Windows.Forms.Timer _slowTimer;

        private long _lastUp, _lastDown;
        private DateTime _lastSample = DateTime.MinValue;
        private bool _refreshingNodes;
        private bool _groupsFromApi;
        private bool _offlineLoaded;
        private OfflineCatalog _offlineCatalog;
        private bool _updatingMode;
        private bool _testing;
        private int _lastLogLines = -1;

        private static readonly Color Bg = Color.FromArgb(243, 245, 248);
        private static readonly Color Card = Color.White;
        private static readonly Color Accent = Color.FromArgb(46, 160, 67);
        private static readonly Color Danger = Color.FromArgb(203, 68, 74);
        private static readonly Color TextMain = Color.FromArgb(33, 37, 41);
        private static readonly Color TextSub = Color.FromArgb(110, 118, 129);
        private static readonly Color Line = Color.FromArgb(226, 230, 235);

        public MainForm(KitContext ctx)
        {
            _ctx = ctx;

            Text = "ClashKit";
            ClientSize = new Size(780, 700);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Bg;
            Font = new Font("Microsoft YaHei UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            DoubleBuffered = true;
            Icon = KitContext.MakeIcon();

            // ---------- 顶部标题区 ----------
            Panel header = new Panel();
            header.Location = new Point(0, 0);
            header.Size = new Size(780, 84);
            header.BackColor = Color.White;
            header.Paint += delegate(object s, PaintEventArgs e)
            {
                using (SolidBrush bar = new SolidBrush(Accent)) e.Graphics.FillRectangle(bar, 0, 0, 780, 3);
                using (Pen pen = new Pen(Line)) e.Graphics.DrawLine(pen, 0, 83, 780, 83);
            };
            Controls.Add(header);

            Label logo = MakeLabel("ClashKit", 20, 14, 240, 30, new Font("Microsoft YaHei UI", 17f, FontStyle.Bold), TextMain);
            header.Controls.Add(logo);

            _pill = new Panel();
            _pill.Location = new Point(20, 47);
            _pill.Size = new Size(268, 28);
            _pill.BackColor = Color.FromArgb(243, 244, 246);
            _pill.Region = new Region(RoundPath(new Rectangle(0, 0, 268, 28), 14));
            header.Controls.Add(_pill);

            _dot = new Panel();
            _dot.Location = new Point(12, 10);
            _dot.Size = new Size(8, 8);
            _dot.BackColor = Color.Gray;
            _dot.Region = new Region(RoundPath(new Rectangle(0, 0, 8, 8), 4));
            _pill.Controls.Add(_dot);

            _lblStatus = MakeLabel("已停止", 26, 4, 230, 20, new Font("Microsoft YaHei UI", 9f), TextSub);
            _pill.Controls.Add(_lblStatus);

            _lblAddr = MakeLabel("", 370, 50, 160, 22, new Font("Consolas", 9f), TextSub);
            _lblAddr.TextAlign = ContentAlignment.MiddleRight;
            header.Controls.Add(_lblAddr);

            Button btnAbout = MakeButton("关于", 544, 24, 56, 32, Color.FromArgb(244, 246, 249), TextSub, delegate
            {
                _ctx.ShowAbout();
            });
            btnAbout.FlatAppearance.BorderSize = 1;
            btnAbout.FlatAppearance.BorderColor = Line;
            header.Controls.Add(btnAbout);

            Button btnMin = MakeButton("最小化到托盘", 612, 24, 148, 32, Color.FromArgb(244, 246, 249), TextSub, delegate
            {
                _ctx.HideToTray();
            });
            btnMin.FlatAppearance.BorderSize = 1;
            btnMin.FlatAppearance.BorderColor = Line;
            header.Controls.Add(btnMin);

            // ---------- 左侧控制卡 ----------
            Panel cardCtl = MakeCard(20, 100, 330, 268);
            cardCtl.Controls.Add(MakeLabel("控制", 18, 12, 100, 24, new Font("Microsoft YaHei UI", 11f, FontStyle.Bold), TextMain));

            _btnPower = MakeButton("启动代理", 18, 46, 294, 50, Accent, Color.White, delegate { _ctx.ToggleProxy(); });
            _btnPower.Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold);
            cardCtl.Controls.Add(_btnPower);

            _btnProxy = MakeButton("系统代理：已关闭", 18, 106, 294, 38, Color.FromArgb(246, 248, 250), TextMain, delegate
            {
                _ctx.ToggleSystemProxy();
            });
            _btnProxy.FlatAppearance.BorderSize = 1;
            _btnProxy.FlatAppearance.BorderColor = Line;
            cardCtl.Controls.Add(_btnProxy);

            cardCtl.Controls.Add(MakeLabel("模式", 18, 158, 52, 24, new Font("Microsoft YaHei UI", 9f), TextSub));
            _cmbMode = new ComboBox();
            _cmbMode.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbMode.FlatStyle = FlatStyle.Flat;
            _cmbMode.BackColor = Color.White;
            _cmbMode.Location = new Point(76, 154);
            _cmbMode.Size = new Size(144, 26);
            _cmbMode.Items.AddRange(new object[] { "规则 (rule)", "全局 (global)", "直连 (direct)" });
            _cmbMode.SelectedIndex = 0;
            _cmbMode.SelectedIndexChanged += delegate { ApplyMode(); };
            cardCtl.Controls.Add(_cmbMode);
            _cmbMode.BringToFront();

            Button btnFolder = MakeButton("目录", 236, 153, 76, 28, Color.FromArgb(244, 246, 249), TextSub, delegate { OpenFolder(); });
            btnFolder.FlatAppearance.BorderSize = 1;
            btnFolder.FlatAppearance.BorderColor = Line;
            cardCtl.Controls.Add(btnFolder);

            Button btnImport = MakeButton("导入订阅地址…", 18, 190, 178, 28, Color.FromArgb(244, 246, 249), TextMain, delegate { OpenImport(); });
            btnImport.FlatAppearance.BorderSize = 1;
            btnImport.FlatAppearance.BorderColor = Line;
            cardCtl.Controls.Add(btnImport);

            Button btnUpdate = MakeButton("立即更新", 202, 190, 110, 28, Color.FromArgb(244, 246, 249), TextMain, delegate { _ctx.UpdateActiveNow(); });
            btnUpdate.FlatAppearance.BorderSize = 1;
            btnUpdate.FlatAppearance.BorderColor = Line;
            cardCtl.Controls.Add(btnUpdate);

            Button btnDirect = MakeButton("不走代理的域名…", 18, 226, 294, 30, Color.FromArgb(244, 246, 249), TextMain, delegate { OpenDirectDomains(); });
            btnDirect.FlatAppearance.BorderSize = 1;
            btnDirect.FlatAppearance.BorderColor = Line;
            cardCtl.Controls.Add(btnDirect);
            Controls.Add(cardCtl);

            // ---------- 右侧节点卡 ----------
            _cardNode = MakeCard(362, 100, 398, 268);
            _cardNode.Controls.Add(MakeLabel("节点", 18, 12, 100, 24, new Font("Microsoft YaHei UI", 11f, FontStyle.Bold), TextMain));

            _cardNode.Controls.Add(MakeLabel("分组", 18, 50, 44, 24, new Font("Microsoft YaHei UI", 9f), TextSub));
            _cmbGroup = new ComboBox();
            _cmbGroup.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbGroup.FlatStyle = FlatStyle.Flat;
            _cmbGroup.BackColor = Color.White;
            _cmbGroup.Location = new Point(66, 46);
            _cmbGroup.Size = new Size(196, 26);
            _cmbGroup.SelectedIndexChanged += delegate { LoadNodes(); };
            _cardNode.Controls.Add(_cmbGroup);
            _cmbGroup.BringToFront();

            _btnDelay = MakeButton("全部测速", 270, 46, 108, 28, Color.FromArgb(244, 246, 249), TextMain, delegate { TestAllDelays(); });
            _btnDelay.FlatAppearance.BorderSize = 1;
            _btnDelay.FlatAppearance.BorderColor = Line;
            _cardNode.Controls.Add(_btnDelay);

            _nodeList = new Panel();
            _nodeList.Location = new Point(18, 86);
            _nodeList.Size = new Size(362, 156);
            _nodeList.BackColor = Color.White;
            _nodeList.AutoScroll = true;
            _cardNode.Controls.Add(_nodeList);

            _lblNodeHint = MakeLabel("当前：-", 18, 244, 362, 18, new Font("Microsoft YaHei UI", 8.5f), TextSub);
            _cardNode.Controls.Add(_lblNodeHint);
            Controls.Add(_cardNode);

            // ---------- 流量卡 ----------
            Panel cardFlow = MakeCard(20, 380, 740, 88);
            cardFlow.Controls.Add(MakeLabel("流量", 18, 10, 100, 22, new Font("Microsoft YaHei UI", 10f, FontStyle.Bold), TextMain));
            _lblUp = MakeLabel("↑ 0 B/s", 18, 38, 160, 30, new Font("Consolas", 14f, FontStyle.Bold), Accent);
            _lblDown = MakeLabel("↓ 0 B/s", 190, 38, 170, 30, new Font("Consolas", 14f, FontStyle.Bold), Color.FromArgb(48, 120, 210));
            _lblTotal = MakeLabel("", 380, 46, 340, 22, new Font("Consolas", 9f), TextSub);
            _lblTotal.TextAlign = ContentAlignment.MiddleRight;
            cardFlow.Controls.Add(_lblUp);
            cardFlow.Controls.Add(_lblDown);
            cardFlow.Controls.Add(_lblTotal);
            Controls.Add(cardFlow);

            // ---------- 日志卡（默认折叠）----------
            _cardLog = MakeCard(20, 480, 740, 168);

            Label lblLogTitle = MakeLabel("日志", 18, 12, 100, 24, new Font("Microsoft YaHei UI", 10f, FontStyle.Bold), TextMain);
            _cardLog.Controls.Add(lblLogTitle);

            _btnLogToggle = MakeButton("展开 ▾", 572, 10, 84, 28, Color.FromArgb(244, 246, 249), TextSub, delegate { ToggleLog(); });
            _btnLogToggle.FlatAppearance.BorderSize = 1;
            _btnLogToggle.FlatAppearance.BorderColor = Line;
            _cardLog.Controls.Add(_btnLogToggle);

            _btnClear = MakeButton("清空", 664, 10, 58, 28, Color.FromArgb(244, 246, 249), TextSub, delegate { _txtLog.Clear(); });
            _btnClear.FlatAppearance.BorderSize = 1;
            _btnClear.FlatAppearance.BorderColor = Line;
            _cardLog.Controls.Add(_btnClear);

            _logWrap = new Panel();
            _logWrap.Location = new Point(18, 44);
            _logWrap.Size = new Size(704, 108);
            _logWrap.BackColor = Color.FromArgb(23, 25, 29);
            _logWrap.Region = new Region(RoundPath(new Rectangle(0, 0, 704, 108), 8));
            _cardLog.Controls.Add(_logWrap);

            _txtLog = new TextBox();
            _txtLog.Location = new Point(10, 8);
            _txtLog.Size = new Size(684, 92);
            _txtLog.Multiline = true;
            _txtLog.ReadOnly = true;
            _txtLog.ScrollBars = ScrollBars.Vertical;
            _txtLog.WordWrap = false;
            _txtLog.Font = new Font("Consolas", 8.5f);
            _txtLog.BackColor = Color.FromArgb(23, 25, 29);
            _txtLog.ForeColor = Color.FromArgb(214, 222, 232);
            _txtLog.BorderStyle = BorderStyle.None;
            _logWrap.Controls.Add(_txtLog);
            Controls.Add(_cardLog);

            // ---------- 底部提示 ----------
            _footer = MakeLabel("关闭窗口会询问：最小化到托盘继续运行，或退出并立即清理代理。", 22, 660, 720, 22,
                new Font("Microsoft YaHei UI", 8.5f), TextSub);
            Controls.Add(_footer);

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 1000;
            _timer.Tick += delegate { Tick(); };
            _timer.Start();

            _slowTimer = new System.Windows.Forms.Timer();
            _slowTimer.Interval = 4000;
            _slowTimer.Tick += delegate { RefreshGroupsIfNeeded(); };
            _slowTimer.Start();

            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (e.CloseReason == CloseReason.UserClosing && !_ctx.IsExiting)
                {
                    // 关闭窗口时先问一句：放后台还是退出
                    e.Cancel = true;
                    _ctx.HandleCloseRequest();
                }
            };

            _logOpen = Settings.GetInt("LogExpanded", 0) == 1;
            ApplyLogLayout();

            RefreshNow();
        }

        // ---------------------------------------------------------- 日志面板展开/折叠

        private void ToggleLog()
        {
            _logOpen = !_logOpen;
            Settings.Set("LogExpanded", _logOpen ? "1" : "0");
            ApplyLogLayout();
        }

        // 折叠时把日志卡压成一条标题栏，省下的高度给节点列表，窗口同步变矮
        private void ApplyLogLayout()
        {
            int nodeH = _logOpen ? 268 : 368;
            _cardNode.Height = nodeH;
            _nodeList.Height = nodeH - 112;
            _lblNodeHint.Top = nodeH - 24;

            _cardLog.Height = _logOpen ? 168 : 48;
            _logWrap.Visible = _logOpen;
            _btnClear.Visible = _logOpen;
            _btnLogToggle.Text = _logOpen ? "收起 ▴" : "展开 ▾";

            int formH = _logOpen ? 700 : 580;
            if (ClientSize.Height != formH) ClientSize = new Size(780, formH);
            _footer.Top = _logOpen ? 660 : 540;

            RebuildNodeList();   // 空态占位要跟着新高度重新居中
            if (IsHandleCreated) { Update(); Refresh(); }
        }

        // ---------------------------------------------------------- 小工具

        internal static GraphicsPath RoundPath(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = Math.Max(1, radius * 2);
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        private static Panel MakeCard(int x, int y, int w, int h)
        {
            Panel p = new Panel();
            p.Location = new Point(x, y);
            p.Size = new Size(w, h);
            p.BackColor = Card;
            p.Region = new Region(RoundPath(new Rectangle(0, 0, w, h), 10));
            p.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath path = RoundPath(new Rectangle(0, 0, p.Width - 1, p.Height - 1), 10))
                using (Pen pen = new Pen(Line)) e.Graphics.DrawPath(pen, path);
            };
            p.Resize += delegate
            {
                p.Region = new Region(RoundPath(new Rectangle(0, 0, p.Width, p.Height), 10));
                p.Invalidate();
            };
            return p;
        }

        private static Label MakeLabel(string text, int x, int y, int w, int h, Font f, Color c)
        {
            Label l = new Label();
            l.Text = text;
            l.Location = new Point(x, y);
            l.Size = new Size(w, h);
            l.Font = f;
            l.ForeColor = c;
            l.BackColor = Color.Transparent;
            l.AutoEllipsis = true;
            return l;
        }

        private static Button MakeButton(string text, int x, int y, int w, int h, Color bg, Color fg, EventHandler onClick)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = bg;
            b.ForeColor = fg;
            b.Cursor = Cursors.Hand;
            b.UseVisualStyleBackColor = false;
            b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(bg, 0.18f);
            b.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(bg, 0.06f);
            b.Region = new Region(RoundPath(new Rectangle(0, 0, w, h), Math.Min(9, h / 2)));
            if (onClick != null) b.Click += onClick;
            return b;
        }

        private static void OpenFolder()
        {
            try { Process.Start("explorer.exe", Paths.BaseDir); } catch { }
        }

        private void OpenImport()
        {
            using (ImportForm f = new ImportForm(_ctx))
            {
                f.ShowDialog(this);
            }
        }
        private void OpenDirectDomains()
        {
            using (DirectDomainsForm f = new DirectDomainsForm(_ctx))
            {
                f.ShowDialog(this);
            }
        }

        public void ResetGroups()
        {
            _groupsFromApi = false;
            _offlineLoaded = false;
            _offlineCatalog = null;
            _cmbGroup.Items.Clear();
            _nodes.Clear();
            _delays.Clear();
            _currentNode = null;
            _selectedNode = null;
            _lblNodeHint.Text = "当前：-";
            RebuildNodeList();
            RefreshGroupsIfNeeded();
        }

        // ---------------------------------------------------------- 定时刷新

        private void Tick()
        {
            RefreshUi();
            RefreshTraffic();
            RefreshLog();
        }

        private void RefreshUi()
        {
            bool running = _ctx.Core.Running;
            bool proxy = SystemProxy.On;

            _dot.BackColor = running ? Accent : Color.FromArgb(170, 176, 186);
            _pill.BackColor = running ? Color.FromArgb(234, 247, 240) : Color.FromArgb(243, 244, 246);
            _lblStatus.ForeColor = running ? Color.FromArgb(24, 100, 55) : TextSub;
            _lblStatus.Text = running
                ? (proxy ? "运行中 · 系统代理已开启" : "运行中 · 系统代理已关闭")
                : "已停止";

            // 胶囊按文字自适应宽度
            int pillW = Math.Max(104, Math.Min(268, _lblStatus.PreferredWidth + 44));
            if (_pill.Width != pillW)
            {
                _pill.Width = pillW;
                _lblStatus.Width = pillW - 32;
                _pill.Region = new Region(RoundPath(new Rectangle(0, 0, pillW, _pill.Height), _pill.Height / 2));
            }
            _lblAddr.Text = running ? "127.0.0.1:" + _ctx.Core.ProxyPort : "";

            _btnPower.Text = running ? "停止代理" : "启动代理";
            _btnPower.BackColor = running ? Danger : Accent;

            _btnProxy.Text = proxy ? "系统代理：已开启" : "系统代理：已关闭";
            _btnProxy.ForeColor = proxy ? Accent : TextMain;
            _btnProxy.Enabled = running;

            _cmbMode.Enabled = running;

            _cmbGroup.Enabled = running || _cmbGroup.Items.Count > 0;
            _nodeList.Enabled = running || _nodes.Count > 0;
            _btnDelay.Enabled = running && !_testing;

            // 从运行态停止后丢掉 API 的实时数据，随后重新从当前订阅读取离线节点
            if (!running && _groupsFromApi)
            {
                _groupsFromApi = false;
                _offlineLoaded = false;
                _offlineCatalog = null;
                _cmbGroup.Items.Clear();
                _nodes.Clear();
                _delays.Clear();
                _currentNode = null;
                _selectedNode = null;
                _lblNodeHint.Text = "当前：-";
                RebuildNodeList();
            }
        }


        private void RefreshTraffic()
        {
            if (!_ctx.Core.Running)
            {
                _lblUp.Text = "↑ 0 B/s";
                _lblDown.Text = "↓ 0 B/s";
                _lblTotal.Text = "";
                _lastSample = DateTime.MinValue;
                return;
            }

            long[] t = ClashApi.GetTraffic();
            if (t == null) return;

            DateTime now = DateTime.Now;
            if (_lastSample != DateTime.MinValue)
            {
                double sec = Math.Max(0.2, (now - _lastSample).TotalSeconds);
                long dUp = Math.Max(0, t[0] - _lastUp);
                long dDown = Math.Max(0, t[1] - _lastDown);
                _lblUp.Text = "↑ " + FormatSpeed(dUp / sec);
                _lblDown.Text = "↓ " + FormatSpeed(dDown / sec);
            }
            _lastUp = t[0];
            _lastDown = t[1];
            _lastSample = now;
            _lblTotal.Text = "累计  ↑ " + FormatBytes(t[0]) + "   ↓ " + FormatBytes(t[1]);
        }

        private void RefreshLog()
        {
            string[] appLines = Log.Snapshot();
            string[] coreLines = CoreLogBuffer.Snapshot();
            int total = appLines.Length + coreLines.Length;
            if (total == _lastLogLines) return;
            _lastLogLines = total;

            StringBuilder sb = new StringBuilder();
            int start = Math.Max(0, appLines.Length - 40);
            for (int i = start; i < appLines.Length; i++) sb.AppendLine("[kit] " + appLines[i]);
            int cstart = Math.Max(0, coreLines.Length - 40);
            for (int i = cstart; i < coreLines.Length; i++) sb.AppendLine("[core] " + coreLines[i]);

            _txtLog.Text = sb.ToString();
            _txtLog.SelectionStart = _txtLog.TextLength;
            _txtLog.ScrollToCaret();
        }

        private static string FormatBytes(long b)
        {
            if (b < 1024) return b + " B";
            if (b < 1024 * 1024) return (b / 1024.0).ToString("0.0") + " KB";
            if (b < 1024L * 1024 * 1024) return (b / 1024.0 / 1024).ToString("0.00") + " MB";
            return (b / 1024.0 / 1024 / 1024).ToString("0.00") + " GB";
        }

        private static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec < 1024) return bytesPerSec.ToString("0") + " B/s";
            if (bytesPerSec < 1024 * 1024) return (bytesPerSec / 1024).ToString("0.0") + " KB/s";
            return (bytesPerSec / 1024 / 1024).ToString("0.00") + " MB/s";
        }

        // ---------------------------------------------------------- 节点

        // 确保分组列表就绪：运行时从内核 API 取，停止时从当前订阅离线解析。
        private void RefreshGroupsIfNeeded()
        {
            RefreshMode();
            if (_refreshingNodes) return;

            if (_ctx.Core.Running)
            {
                if (_groupsFromApi) return;
                _refreshingNodes = true;
                try
                {
                    List<string> groups = ClashApi.GetGroups();
                    if (groups.Count == 0) return;
                    string current = _cmbGroup.SelectedItem as string;
                    _cmbGroup.Items.Clear();
                    foreach (string g in groups) _cmbGroup.Items.Add(g);
                    _groupsFromApi = true;
                    _cmbGroup.SelectedIndex = PickGroupIndex(current);
                }
                catch { }
                finally { _refreshingNodes = false; }
                return;
            }

            if (_offlineLoaded) return;
            _refreshingNodes = true;
            try
            {
                _offlineLoaded = true;
                _offlineCatalog = OfflineCatalog.LoadCurrent();
                if (_offlineCatalog == null || _offlineCatalog.Groups.Count == 0)
                {
                    _cmbGroup.Items.Clear();
                    RebuildNodeList();
                    return;
                }
                string current = _cmbGroup.SelectedItem as string;
                _cmbGroup.Items.Clear();
                foreach (string g in _offlineCatalog.Groups) _cmbGroup.Items.Add(g);
                _cmbGroup.Enabled = true;
                _cmbGroup.SelectedIndex = PickGroupIndex(current);
            }
            catch { }
            finally { _refreshingNodes = false; }
        }

        // 分组默认选择：保持上次选择，其次 Proxy / GLOBAL，最后取第一个。
        private int PickGroupIndex(string current)
        {
            int idx;
            if (current != null && (idx = _cmbGroup.Items.IndexOf(current)) >= 0)
            {
                return idx;
            }
            idx = _cmbGroup.Items.IndexOf("Proxy");
            if (idx < 0) idx = _cmbGroup.Items.IndexOf("GLOBAL");
            if (idx < 0) idx = 0;
            return idx;
        }

        // 刷新当前分组的节点：运行时取实时数据，停止时用当前订阅离线预览。
        private void LoadNodes()
        {
            string group = _cmbGroup.SelectedItem as string;
            if (string.IsNullOrEmpty(group)) return;

            if (_ctx.Core.Running)
            {
                try
                {
                    _currentNode = ClashApi.GetNow(group);
                    List<string> nodes = ClashApi.GetNodes(group);
                    _nodes.Clear();
                    _nodes.AddRange(nodes);
                    _delays.Clear();
                    _selectedNode = _currentNode;
                    _lblNodeHint.Text = "当前：" + (_currentNode ?? "-") + "　·　双击节点可直接启用";
                    RebuildNodeList();
                }
                catch { }
                return;
            }

            List<string> offline = _offlineCatalog == null ? new List<string>() : _offlineCatalog.GetMembers(group);
            _nodes.Clear();
            _nodes.AddRange(offline);
            _delays.Clear();
            _currentNode = null;
            _selectedNode = null;
            _lblNodeHint.Text = _nodes.Count > 0
                ? "未启动代理　·　显示配置中的 " + _nodes.Count + " 个节点（启动后可启用/测速）"
                : "未启动代理　·　该分组没有可显示的节点";
            _nodeList.Enabled = _nodes.Count > 0;
            RebuildNodeList();
        }

        // 节点列表：每行 = 名称 + 延迟 + 「启用」按钮
        private void RebuildNodeList()
        {
            if (_nodeList == null) return;
            _nodeList.SuspendLayout();
            for (int i = _nodeList.Controls.Count - 1; i >= 0; i--)
            {
                Control c = _nodeList.Controls[i];
                _nodeList.Controls.RemoveAt(i);
                c.Dispose();
            }

            const int rowH = 30;
            int y = 0;
            int rowW = Math.Max(140, _nodeList.ClientSize.Width - 1);

            // 空态占位，避免一大片空白
            if (_nodes.Count == 0)
            {
                Label empty = new Label();
                empty.Text = (_ctx.Core.Running || _cmbGroup.Items.Count > 0)
                    ? "这个分组暂无节点"
                    : "导入订阅后这里会显示节点";
                empty.Font = new Font("Microsoft YaHei UI", 9.5f);
                empty.ForeColor = Color.FromArgb(185, 192, 201);
                empty.TextAlign = ContentAlignment.MiddleCenter;
                empty.Size = new Size(rowW, 40);
                empty.Location = new Point(0, Math.Max(8, _nodeList.ClientSize.Height / 2 - 20));
                _nodeList.Controls.Add(empty);
            }

            foreach (string node in _nodes)
            {
                string n = node;
                bool isCurrent = (n == _currentNode);
                bool isSelected = (n == _selectedNode) && !isCurrent;

                Panel row = new Panel();
                row.Location = new Point(0, y);
                row.Size = new Size(rowW, rowH);
                row.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                row.BackColor = isCurrent
                    ? Color.FromArgb(234, 247, 240)
                    : (isSelected ? Color.FromArgb(238, 244, 252) : Color.White);
                row.Cursor = Cursors.Hand;
                row.Tag = n;
                row.Paint += delegate(object s2, PaintEventArgs e2)
                {
                    using (Pen pen = new Pen(Color.FromArgb(242, 244, 247)))
                        e2.Graphics.DrawLine(pen, 12, rowH - 1, row.Width - 12, rowH - 1);
                };

                Label name = new Label();
                name.Text = n;
                name.Location = new Point(14, 6);
                name.Size = new Size(rowW - 220, 20);
                name.AutoEllipsis = true;
                name.Font = new Font("Microsoft YaHei UI", 9f, isCurrent ? FontStyle.Bold : FontStyle.Regular);
                name.ForeColor = isCurrent ? Accent : TextMain;
                name.Cursor = Cursors.Hand;

                int d;
                bool has = _delays.TryGetValue(n, out d);
                Label delay = new Label();
                delay.Text = !has ? "—" : (d == -2 ? "测速中" : (d > 0 ? d + " ms" : "超时"));
                delay.ForeColor = !has ? TextSub : (d == -2 ? TextSub : DelayColor(d));
                delay.Location = new Point(rowW - 168, 6);
                delay.Size = new Size(66, 20);
                delay.Font = new Font("Microsoft YaHei UI", 8.5f);
                delay.TextAlign = ContentAlignment.MiddleRight;

                Button act = new Button();
                act.Text = isCurrent ? "使用中" : "启用";
                act.Location = new Point(rowW - 96, 4);
                act.Size = new Size(84, 22);
                act.FlatStyle = FlatStyle.Flat;
                act.FlatAppearance.BorderSize = isCurrent ? 0 : 1;
                act.FlatAppearance.BorderColor = Line;
                act.BackColor = isCurrent ? Color.FromArgb(234, 247, 240) : Color.FromArgb(245, 247, 250);
                act.ForeColor = isCurrent ? Accent : TextMain;
                act.Cursor = Cursors.Hand;
                act.Enabled = !isCurrent;
                act.Font = new Font("Microsoft YaHei UI", 8.5f);
                act.Region = new Region(RoundPath(new Rectangle(0, 0, 84, 22), 6));
                act.UseVisualStyleBackColor = false;
                act.Click += delegate { SelectNode(n); };

                EventHandler pick = delegate { SetSelectedNode(n); };
                row.Click += pick;
                name.Click += pick;
                delay.Click += pick;

                // 双击直接启用这个节点（重建列表后再也收不到双击，所以单击不能重建）
                EventHandler dbl = delegate { SelectNode(n); };
                row.DoubleClick += dbl;
                name.DoubleClick += dbl;
                delay.DoubleClick += dbl;
                _tip.SetToolTip(row, "双击启用这个节点");

                row.Controls.Add(name);
                row.Controls.Add(delay);
                row.Controls.Add(act);
                _nodeList.Controls.Add(row);
                y += rowH;
            }

            _nodeList.ResumeLayout();
        }

        // 单击只更新选中高亮，不重建列表（重建会让第二次点击落空，双击就失效）
        private void SetSelectedNode(string node)
        {
            _selectedNode = node;
            foreach (Control c in _nodeList.Controls)
            {
                Panel row = c as Panel;
                if (row == null) continue;
                string tag = row.Tag as string;
                if (tag == null) continue;
                bool isCurrent = string.Equals(tag, _currentNode, StringComparison.Ordinal);
                bool isSel = string.Equals(tag, _selectedNode, StringComparison.Ordinal) && !isCurrent;
                row.BackColor = isCurrent
                    ? Color.FromArgb(234, 247, 240)
                    : (isSel ? Color.FromArgb(238, 244, 252) : Color.White);
            }
        }
        private static Color DelayColor(int d)
        {
            if (d <= 0) return Danger;
            if (d < 300) return Accent;
            if (d < 800) return Color.FromArgb(200, 140, 0);
            return Danger;
        }

        private void UpdateRowDelay(string node, int delay)
        {
            foreach (Control c in _nodeList.Controls)
            {
                if (!string.Equals(c.Tag as string, node, StringComparison.Ordinal)) continue;
                if (c.Controls.Count >= 2)
                {
                    Label dl = c.Controls[1] as Label;
                    if (dl != null)
                    {
                        dl.Text = delay > 0 ? delay + " ms" : "超时";
                        dl.ForeColor = DelayColor(delay);
                    }
                }
                break;
            }
        }

        private void SelectNode(string node)
        {
            if (!_ctx.Core.Running)
            {
                MessageBox.Show("内核没有运行，先点「启动代理」。", "ClashKit",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string group = _cmbGroup.SelectedItem as string;
            if (string.IsNullOrEmpty(group)) return;
            if (ClashApi.Select(group, node))
            {
                _currentNode = node;
                _selectedNode = node;
                _lblNodeHint.Text = "当前：" + node;
                RebuildNodeList();
            }
        }

        // 测速完成后按延迟升序排序，超时的排到最后
        private void SortNodesByDelay()
        {
            _nodes.Sort(delegate(string a, string b)
            {
                int da, db;
                bool ha = _delays.TryGetValue(a, out da) && da > 0;
                bool hb = _delays.TryGetValue(b, out db) && db > 0;
                if (ha && hb) return da.CompareTo(db);
                if (ha) return -1;
                if (hb) return 1;
                return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            });
        }

        private void ApplyMode()
        {
            if (_updatingMode) return;
            if (!_ctx.Core.Running) return;
            string mode = "rule";
            if (_cmbMode.SelectedIndex == 1) mode = "global";
            if (_cmbMode.SelectedIndex == 2) mode = "direct";
            ClashApi.SetMode(mode);
        }

        private void RefreshMode()
        {
            if (!_ctx.Core.Running) return;
            string mode = ClashApi.GetMode();
            if (mode == null) return;
            int want = 0;
            if (mode.Equals("global", StringComparison.OrdinalIgnoreCase)) want = 1;
            else if (mode.Equals("direct", StringComparison.OrdinalIgnoreCase)) want = 2;
            if (_cmbMode.SelectedIndex == want) return;
            _updatingMode = true;
            try { _cmbMode.SelectedIndex = want; }
            finally { _updatingMode = false; }
        }

        private void TestAllDelays()
        {
            if (!_ctx.Core.Running) return;
            string group = _cmbGroup.SelectedItem as string;
            if (string.IsNullOrEmpty(group)) return;
            if (_nodes.Count == 0) return;

            _testing = true;
            _btnDelay.Enabled = false;
            _btnDelay.Text = "测速中…";

            List<string> nodes = new List<string>(_nodes);
            _delays.Clear();
            foreach (string n in _nodes) _delays[n] = -2;   // -2 = 测速中
            RebuildNodeList();

            ThreadPool.QueueUserWorkItem(delegate
            {
                int index = 0;
                object gate = new object();
                List<Thread> workers = new List<Thread>();
                for (int w = 0; w < 4; w++)
                {
                    Thread t = new Thread(delegate()
                    {
                        while (true)
                        {
                            string node;
                            lock (gate)
                            {
                                if (index >= nodes.Count) return;
                                node = nodes[index++];
                            }
                            int delay = ClashApi.TestDelay(node);
                            string captured = node;
                            SafeUi(delegate
                            {
                                _delays[captured] = delay;
                                UpdateRowDelay(captured, delay);
                            });
                        }
                    });
                    t.IsBackground = true;
                    t.Start();
                    workers.Add(t);
                }
                foreach (Thread t in workers) t.Join();
                SafeUi(delegate
                {
                    SortNodesByDelay();
                    RebuildNodeList();
                    _testing = false;
                    _btnDelay.Enabled = true;
                    _btnDelay.Text = "全部测速";
                    Log.Write("测速完成，已按延迟排序");
                });
            });
        }

        private void SafeUi(Action a)
        {
            try
            {
                if (IsDisposed) return;
                if (InvokeRequired) BeginInvoke(a);
                else a();
            }
            catch { }
        }

        public void RefreshNow()
        {
            RefreshUi();
            RefreshGroupsIfNeeded();
            LoadNodes();
        }

        // 供自动化验证用：触发一次全部测速
        public void StartDelayTest()
        {
            TestAllDelays();
        }

        public bool IsTesting { get { return _testing; } }
        public int DelayCount { get { return _delays.Count; } }
        public int NodeCount { get { return _nodes.Count; } }
    }

    // ================================================================== 订阅导入

    internal class ImportForm : Form
    {
        private sealed class SubItem
        {
            public string File;
            public string Name;
            public DateTime When;
            public bool Active;

            public override string ToString()
            {
                return (Active ? "● " : "   ") + Name + "    " + When.ToString("yyyy-MM-dd HH:mm");
            }
        }

        private static readonly Color Accent = Color.FromArgb(46, 160, 67);
        private static readonly Color TextMain = Color.FromArgb(33, 37, 41);
        private static readonly Color TextSub = Color.FromArgb(110, 118, 129);
        private static readonly Color Line = Color.FromArgb(226, 230, 235);
        private static readonly Color Danger = Color.FromArgb(203, 68, 74);

        private readonly KitContext _ctx;
        private readonly TextBox _txtUrl;
        private readonly TextBox _txtName;
        private readonly Label _lblStatus;
        private readonly Button _btnImport;
        private readonly ListBox _lst;
        private readonly CheckBox _chkAuto;

        public ImportForm(KitContext ctx)
        {
            _ctx = ctx;
            Text = "导入订阅";
            ClientSize = new Size(620, 604);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            BackColor = Color.FromArgb(246, 247, 249);
            Font = new Font("Microsoft YaHei UI", 9f);
            Icon = KitContext.MakeIcon();

            // ---------- 顶部标题 ----------
            Panel header = new Panel();
            header.Location = new Point(0, 0);
            header.Size = new Size(620, 76);
            header.BackColor = Color.White;
            header.Paint += delegate(object s, PaintEventArgs e)
            {
                using (SolidBrush b = new SolidBrush(Accent)) e.Graphics.FillRectangle(b, 0, 0, 620, 3);
                using (Pen p = new Pen(Line)) e.Graphics.DrawLine(p, 0, 75, 620, 75);
            };
            Controls.Add(header);

            Label title = new Label();
            title.Text = "导入订阅";
            title.Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold);
            title.ForeColor = TextMain;
            title.BackColor = Color.Transparent;
            title.Location = new Point(22, 14);
            title.Size = new Size(300, 30);
            header.Controls.Add(title);

            Label subtitle = new Label();
            subtitle.Text = "粘贴订阅地址，或导入浏览器下载好的配置文件";
            subtitle.Font = new Font("Microsoft YaHei UI", 8.5f);
            subtitle.ForeColor = TextSub;
            subtitle.BackColor = Color.Transparent;
            subtitle.Location = new Point(24, 46);
            subtitle.Size = new Size(560, 20);
            header.Controls.Add(subtitle);

            // ---------- 订阅地址 ----------
            Controls.Add(Lbl("订阅地址（Clash 格式，http / https）", 22, 92, 576, 20, TextSub));
            _txtUrl = new TextBox();
            _txtUrl.Location = new Point(22, 114);
            _txtUrl.Size = new Size(576, 30);
            _txtUrl.Font = new Font("Consolas", 10f);
            _txtUrl.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(_txtUrl);

            Controls.Add(Lbl("备注名（可选，留空自动取域名）", 22, 154, 300, 20, TextSub));
            _txtName = new TextBox();
            _txtName.Location = new Point(22, 176);
            _txtName.Size = new Size(300, 28);
            _txtName.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(_txtName);

            _btnImport = Btn("导入并启用", 340, 174, 258, 34, Accent, Color.White, 0, true);
            _btnImport.Click += delegate { DoImport(); };
            Controls.Add(_btnImport);

            // ---------- 其它导入方式 ----------
            Button btnFile = Btn("从文件导入…", 22, 224, 186, 32, Color.White, TextMain, 1, false);
            btnFile.Click += delegate { PickFile(); };
            Controls.Add(btnFile);

            Button btnBrowser = Btn("用浏览器打开", 214, 224, 186, 32, Color.White, TextMain, 1, false);
            btnBrowser.Click += delegate { OpenInBrowser(); };
            Controls.Add(btnBrowser);

            Button btnLatest = Btn("导入最新下载", 406, 224, 192, 32, Color.White, TextMain, 1, false);
            btnLatest.Click += delegate { ImportLatestDownload(); };
            Controls.Add(btnLatest);

            // ---------- 已导入的订阅 ----------
            Panel listHead = new Panel();
            listHead.Location = new Point(22, 274);
            listHead.Size = new Size(576, 24);
            listHead.BackColor = Color.Transparent;
            Controls.Add(listHead);

            Label listTitle = new Label();
            listTitle.Text = "已导入的订阅";
            listTitle.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
            listTitle.ForeColor = TextMain;
            listTitle.BackColor = Color.Transparent;
            listTitle.Location = new Point(0, 2);
            listTitle.Size = new Size(200, 22);
            listHead.Controls.Add(listTitle);

            Label listHint = new Label();
            listHint.Text = "双击可直接使用";
            listHint.Font = new Font("Microsoft YaHei UI", 8.5f);
            listHint.ForeColor = TextSub;
            listHint.TextAlign = ContentAlignment.MiddleRight;
            listHint.BackColor = Color.Transparent;
            listHint.Location = new Point(376, 3);
            listHint.Size = new Size(200, 20);
            listHead.Controls.Add(listHint);

            Panel listWrap = new Panel();
            listWrap.Location = new Point(22, 300);
            listWrap.Size = new Size(576, 150);
            listWrap.BackColor = Color.White;
            listWrap.Region = new Region(MainForm.RoundPath(new Rectangle(0, 0, 576, 150), 10));
            listWrap.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath path = MainForm.RoundPath(new Rectangle(0, 0, 575, 149), 10))
                using (Pen p = new Pen(Line)) e.Graphics.DrawPath(p, path);
            };
            Controls.Add(listWrap);

            _lst = new ListBox();
            _lst.Location = new Point(10, 10);
            _lst.Size = new Size(556, 130);
            _lst.Font = new Font("Microsoft YaHei UI", 9f);
            _lst.BorderStyle = BorderStyle.None;
            _lst.BackColor = Color.White;
            _lst.DrawMode = DrawMode.OwnerDrawFixed;
            _lst.ItemHeight = 32;
            _lst.IntegralHeight = false;
            _lst.DrawItem += delegate(object s, DrawItemEventArgs e)
            {
                DrawSubItem(e);
            };
            _lst.DoubleClick += delegate { UseSelected(); };
            listWrap.Controls.Add(_lst);

            // ---------- 底部操作 ----------
            Button btnUse = Btn("使用选中", 22, 464, 150, 38, Accent, Color.White, 0, true);
            btnUse.Click += delegate { UseSelected(); };
            Controls.Add(btnUse);

            Button btnUpd = Btn("更新选中", 182, 464, 130, 38, Color.White, TextMain, 1, false);
            btnUpd.Click += delegate { UpdateSelected(); };
            Controls.Add(btnUpd);

            Button btnDel = Btn("删除选中", 322, 464, 130, 38, Color.White, Danger, 1, false);
            btnDel.Click += delegate { DeleteSelected(); };
            Controls.Add(btnDel);

            Button btnClose = Btn("关闭", 468, 464, 130, 38, Color.FromArgb(240, 242, 245), TextSub, 0, false);
            btnClose.Click += delegate { Close(); };
            Controls.Add(btnClose);

                        _chkAuto = new CheckBox();
            _chkAuto.Text = "启动时检查订阅更新（默认关闭）";
            _chkAuto.Location = new Point(22, 512);
            _chkAuto.Size = new Size(400, 22);
            _chkAuto.ForeColor = TextSub;
            _chkAuto.FlatStyle = FlatStyle.System;
            _chkAuto.Checked = Settings.GetInt("CheckUpdateOnStart", 0) == 1;
            _chkAuto.CheckedChanged += delegate { ToggleAutoUpdate(); };
            Controls.Add(_chkAuto);
            _lblStatus = Lbl("", 22, 544, 576, 50, TextSub);
            _lblStatus.Font = new Font("Microsoft YaHei UI", 8.5f);
            Controls.Add(_lblStatus);

            RefreshList();
        }

        // 列表项：左边名称（使用中的加圆点和加粗），右边时间
        private void DrawSubItem(DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            SubItem it = _lst.Items[e.Index] as SubItem;
            if (it == null) return;

            bool sel = (e.State & DrawItemState.Selected) != 0;
            Color bg = sel ? Color.FromArgb(238, 244, 252) : (it.Active ? Color.FromArgb(241, 250, 244) : Color.White);
            using (SolidBrush b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, e.Bounds);

            int left = e.Bounds.X + 14;
            if (it.Active)
            {
                using (SolidBrush dot = new SolidBrush(Accent))
                    e.Graphics.FillEllipse(dot, e.Bounds.X + 8, e.Bounds.Y + 12, 7, 7);
                left = e.Bounds.X + 24;
            }

            using (Font f = new Font("Microsoft YaHei UI", 9f, it.Active ? FontStyle.Bold : FontStyle.Regular))
            using (SolidBrush t = new SolidBrush(it.Active ? Color.FromArgb(24, 100, 55) : TextMain))
                e.Graphics.DrawString(it.Name, f, t, left, e.Bounds.Y + 7);

            string right = it.When.ToString("MM-dd HH:mm") + (it.Active ? "  ·  使用中" : "");
            using (Font f2 = new Font("Microsoft YaHei UI", 8f))
            using (SolidBrush t2 = new SolidBrush(TextSub))
            {
                SizeF sz = e.Graphics.MeasureString(right, f2);
                e.Graphics.DrawString(right, f2, t2, e.Bounds.Right - sz.Width - 12, e.Bounds.Y + 9);
            }

            if (e.Index < _lst.Items.Count - 1)
            {
                using (Pen p = new Pen(Color.FromArgb(242, 244, 247)))
                    e.Graphics.DrawLine(p, e.Bounds.X + 10, e.Bounds.Bottom - 1, e.Bounds.Right - 10, e.Bounds.Bottom - 1);
            }
        }

        // 统一风格的圆角按钮
        private static Button Btn(string text, int x, int y, int w, int h, Color bg, Color fg, int border, bool bold)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = border;
            b.FlatAppearance.BorderColor = (bg == Color.White && fg == Danger) ? Color.FromArgb(232, 190, 192) : Line;
            b.BackColor = bg;
            b.ForeColor = fg;
            b.Font = new Font("Microsoft YaHei UI", bold ? 9.5f : 9f, bold ? FontStyle.Bold : FontStyle.Regular);
            b.Cursor = Cursors.Hand;
            b.UseVisualStyleBackColor = false;
            b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(bg, 0.16f);
            b.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(bg, 0.05f);
            b.Region = new Region(MainForm.RoundPath(new Rectangle(0, 0, w, h), Math.Min(9, h / 2)));
            return b;
        }

        private static Label Lbl(string text, int x, int y, int w, int h, Color c)
        {
            Label l = new Label();
            l.Text = text;
            l.Location = new Point(x, y);
            l.Size = new Size(w, h);
            l.ForeColor = c;
            l.BackColor = Color.Transparent;
            return l;
        }


        internal void SetStatusForShot(string text, bool ok) { ShowStatus(text, ok); }

        private void ShowStatus(string text, bool ok)
        {
            _lblStatus.ForeColor = ok ? Accent : Danger;
            _lblStatus.Text = text;
        }

        // 用系统默认浏览器打开订阅链接（浏览器里有登录态，服务端会放行）
        private void OpenInBrowser()
        {
            string url = _txtUrl.Text == null ? "" : _txtUrl.Text.Trim();
            if (url.Length == 0) { ShowStatus("先在上面粘贴订阅地址，再点「用浏览器打开」。", false); return; }
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                ShowStatus("地址要以 http:// 或 https:// 开头。", false);
                return;
            }
            try
            {
                Process.Start(url);
                ShowStatus("已用浏览器打开。登录后浏览器会下载配置文件，\r\n下载完点「导入最新下载」，或从下载目录手动选文件。", true);
            }
            catch (Exception ex)
            {
                ShowStatus("打不开浏览器：" + ex.Message, false);
            }
        }

        // 从「下载」/「桌面」里找最新的一份 .yml，直接导入
        private void ImportLatestDownload()
        {
            try
            {
                List<string> dirs = new List<string>();
                string dl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (Directory.Exists(dl)) dirs.Add(dl);
                string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (Directory.Exists(desk)) dirs.Add(desk);

                string best = null;
                DateTime bestTime = DateTime.MinValue;
                foreach (string d in dirs)
                {
                    try
                    {
                        foreach (string f in Directory.GetFiles(d))
                        {
                            string ext = Path.GetExtension(f).ToLowerInvariant();
                            if (ext != ".yml" && ext != ".yaml" && ext != ".txt") continue;
                            DateTime t = File.GetLastWriteTime(f);
                            if (t > bestTime) { bestTime = t; best = f; }
                        }
                    }
                    catch { }
                }

                if (best == null)
                {
                    ShowStatus("下载和桌面目录里没找到 .yml / .yaml 配置文件。\r\n先点「用浏览器打开」，等浏览器下载完再试。", false);
                    return;
                }

                string message;
                string note = _txtName.Text == null ? "" : _txtName.Text.Trim();
                string saved = SubscriptionImporter.ImportFile(best, note, out message);
                if (saved != null)
                {
                    ShowStatus(message + "\r\n（文件：" + Path.GetFileName(best) + "）", true);
                    RefreshList();
                    if (_ctx != null) _ctx.ReloadProfile();
                }
                else
                {
                    ShowStatus(message, false);
                }
            }
            catch (Exception ex)
            {
                ShowStatus("读取下载目录失败：" + ex.Message, false);
            }
        }

        private void ToggleAutoUpdate()
        {
            if (_chkAuto.Checked)
            {
                Settings.Set("CheckUpdateOnStart", "1");
                if (Settings.GetInt("UpdateHours", 24) <= 0) Settings.Set("UpdateHours", "24");
                Log.Write("已开启：启动时检查订阅更新");
            }
            else
            {
                Settings.Set("CheckUpdateOnStart", "0");
                Log.Write("已关闭：启动时不再检查订阅更新");
            }
        }

        private void RefreshList()        {
            _lst.Items.Clear();
            string active = ProfileStore.ActiveName();
            foreach (KeyValuePair<string, DateTime> kv in ProfileStore.List())
            {
                SubItem it = new SubItem();
                it.File = kv.Key;
                it.Name = SubscriptionImporter.DisplayName(kv.Key);
                it.When = kv.Value;
                it.Active = string.Equals(active, kv.Key, StringComparison.OrdinalIgnoreCase);
                _lst.Items.Add(it);
            }
        }

        private void DoImport()
        {
            string url = _txtUrl.Text == null ? "" : _txtUrl.Text.Trim();
            string note = _txtName.Text == null ? "" : _txtName.Text.Trim();
            if (url.Length == 0)
            {
                _lblStatus.ForeColor = Danger;
                _lblStatus.Text = "请先粘贴订阅地址";
                return;
            }

            _btnImport.Enabled = false;
            _btnImport.Text = "下载中…";
            _lblStatus.ForeColor = TextSub;
            _lblStatus.Text = "正在下载订阅，请稍等（最长 20 秒）…";

            ThreadPool.QueueUserWorkItem(delegate
            {
                string message;
                string saved = SubscriptionImporter.Import(url, note, out message);
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        _btnImport.Enabled = true;
                        _btnImport.Text = "导入并启用";
                        _lblStatus.ForeColor = saved != null ? Accent : Danger;
                        _lblStatus.Text = message;
                        if (saved != null)
                        {
                            RefreshList();
                            _ctx.ReloadProfile();
                        }
                    });
                }
                catch { }
            });
        }

        private void PickFile()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "选择 Clash / Mihomo 配置文件";
                dlg.Filter = "配置文件 (*.yml;*.yaml;*.txt)|*.yml;*.yaml;*.txt|所有文件 (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                string message;
                string saved = SubscriptionImporter.ImportFile(dlg.FileName, _txtName.Text, out message);
                _lblStatus.ForeColor = saved != null ? Accent : Danger;
                _lblStatus.Text = message;
                if (saved != null)
                {
                    RefreshList();
                    _ctx.ReloadProfile();
                }
            }
        }

        private void UseSelected()
        {
            SubItem it = _lst.SelectedItem as SubItem;
            if (it == null) return;
            ProfileStore.SetActive(it.File);
            RefreshList();
            _lblStatus.ForeColor = Accent;
            _lblStatus.Text = "已切换到：" + it.Name;
            _ctx.ReloadProfile();
        }

        private void DeleteSelected()
        {
            SubItem it = _lst.SelectedItem as SubItem;
            if (it == null) return;
            ProfileStore.Delete(it.File);
            RefreshList();
            _lblStatus.ForeColor = TextSub;
            _lblStatus.Text = "已删除：" + it.Name;
            _ctx.ReloadProfile();
        }

        private void UpdateSelected()
        {
            SubItem it = _lst.SelectedItem as SubItem;
            if (it == null) return;
            if (string.IsNullOrEmpty(SubscriptionImporter.GetUrl(it.File)))
            {
                _lblStatus.ForeColor = TextSub;
                _lblStatus.Text = "这条订阅是本地文件导入的，没有来源地址。重新导入一次带地址的订阅就能在线更新。";
                return;
            }

            _btnImport.Enabled = false;
            _lblStatus.ForeColor = TextSub;
            _lblStatus.Text = "正在更新订阅…";

            string file = it.File;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string message;
                bool ok = SubscriptionImporter.Update(file, out message);
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        _btnImport.Enabled = true;
                        _lblStatus.ForeColor = ok ? Accent : Danger;
                        _lblStatus.Text = message;
                        if (ok)
                        {
                            RefreshList();
                            _ctx.ReloadProfile();
                        }
                    });
                }
                catch { }
            });
        }
    }

    // ================================================================== 不走代理的域名

    internal class DirectDomainsForm : Form
    {
        private static readonly Color Accent = Color.FromArgb(46, 160, 67);
        private static readonly Color TextMain = Color.FromArgb(33, 37, 41);
        private static readonly Color TextSub = Color.FromArgb(110, 118, 129);
        private static readonly Color Line = Color.FromArgb(226, 230, 235);
        private static readonly Color Danger = Color.FromArgb(203, 68, 74);

        private readonly KitContext _ctx;
        private readonly TextBox _txt;
        private readonly Label _lblStatus;

        public DirectDomainsForm(KitContext ctx)
        {
            _ctx = ctx;
            Text = "不走代理的域名";
            ClientSize = new Size(560, 656);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            BackColor = Color.FromArgb(246, 247, 249);
            Font = new Font("Microsoft YaHei UI", 9f);
            Icon = KitContext.MakeIcon();

            Panel header = new Panel();
            header.Location = new Point(0, 0);
            header.Size = new Size(560, 76);
            header.BackColor = Color.White;
            header.Paint += delegate(object s, PaintEventArgs e)
            {
                using (SolidBrush b = new SolidBrush(Accent)) e.Graphics.FillRectangle(b, 0, 0, 560, 3);
                using (Pen p = new Pen(Line)) e.Graphics.DrawLine(p, 0, 75, 560, 75);
            };
            Controls.Add(header);

            Label title = new Label();
            title.Text = "不走代理的域名";
            title.Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold);
            title.ForeColor = TextMain;
            title.BackColor = Color.Transparent;
            title.Location = new Point(22, 14);
            title.Size = new Size(320, 30);
            header.Controls.Add(title);

            Label sub = new Label();
            sub.Text = "这些域名直接连接，不经过代理节点 · 只在「规则」模式生效";
            sub.Font = new Font("Microsoft YaHei UI", 8.5f);
            sub.ForeColor = TextSub;
            sub.BackColor = Color.Transparent;
            sub.Location = new Point(24, 46);
            sub.Size = new Size(520, 20);
            header.Controls.Add(sub);

            Label hint = new Label();
            hint.Text = "每行一条规则（自动去掉首尾空格和空行）：\r\n" +
                        "  example.com       含子域的域名 → DOMAIN-SUFFIX\r\n" +
                        "  =a.com            精确匹配 → DOMAIN\r\n" +
                        "  *.a.com           通配写法 → DOMAIN-SUFFIX\r\n" +
                        "  keyword           按关键字匹配 → DOMAIN-KEYWORD\r\n" +
                        "  1.2.3.4/24        IP 段直连 → IP-CIDR\r\n" +
                        "# 开头是注释；保存后立即重新生成配置并热重载内核";
            hint.Font = new Font("Microsoft YaHei UI", 8.5f);
            hint.ForeColor = TextSub;
            hint.Location = new Point(22, 86);
            hint.Size = new Size(516, 140);
            Controls.Add(hint);

            _txt = new TextBox();
            _txt.Location = new Point(22, 232);
            _txt.Size = new Size(516, 300);
            _txt.Multiline = true;
            _txt.ScrollBars = ScrollBars.Vertical;
            _txt.AcceptsReturn = true;
            _txt.Font = new Font("Consolas", 9.5f);
            _txt.BorderStyle = BorderStyle.FixedSingle;
            try
            {
                if (File.Exists(DirectRules.FilePath))
                    _txt.Text = DirectRules.NormalizeText(File.ReadAllText(DirectRules.FilePath, Encoding.UTF8));
            }
            catch { }
            _txt.Leave += delegate { NormalizeInput(); };
            Controls.Add(_txt);

            _lblStatus = new Label();
            _lblStatus.Location = new Point(22, 538);
            _lblStatus.Size = new Size(516, 52);
            _lblStatus.Font = new Font("Microsoft YaHei UI", 8.5f);
            _lblStatus.ForeColor = TextSub;
            Controls.Add(_lblStatus);

            Button btnSave = new Button();
            btnSave.Text = "保存并应用";
            btnSave.Location = new Point(22, 600);
            btnSave.Size = new Size(200, 38);
            btnSave.FlatStyle = FlatStyle.Flat;
            btnSave.FlatAppearance.BorderSize = 0;
            btnSave.BackColor = Accent;
            btnSave.ForeColor = Color.White;
            btnSave.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            btnSave.Cursor = Cursors.Hand;
            btnSave.UseVisualStyleBackColor = false;
            btnSave.FlatAppearance.MouseOverBackColor = ControlPaint.Light(Accent, 0.16f);
            btnSave.Region = new Region(MainForm.RoundPath(new Rectangle(0, 0, 200, 38), 9));
            btnSave.Click += delegate { Save(); };
            Controls.Add(btnSave);

            Button btnCancel = new Button();
            btnCancel.Text = "取消";
            btnCancel.Location = new Point(338, 600);
            btnCancel.Size = new Size(200, 38);
            btnCancel.FlatStyle = FlatStyle.Flat;
            btnCancel.FlatAppearance.BorderSize = 1;
            btnCancel.FlatAppearance.BorderColor = Line;
            btnCancel.BackColor = Color.White;
            btnCancel.ForeColor = TextMain;
            btnCancel.Cursor = Cursors.Hand;
            btnCancel.UseVisualStyleBackColor = false;
            btnCancel.FlatAppearance.MouseOverBackColor = ControlPaint.Light(Color.White, 0.5f);
            btnCancel.Region = new Region(MainForm.RoundPath(new Rectangle(0, 0, 200, 38), 9));
            btnCancel.Click += delegate { Close(); };
            Controls.Add(btnCancel);
        }

        // 打开时不让文本框自动全选（否则用户一进来按键盘就覆盖了原列表）
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ActiveControl = null;
        }

        internal void SetTextForShot(string s) { _txt.Text = DirectRules.NormalizeText(s); }
        internal void SetStatusForShot(string s, bool ok)
        {
            _lblStatus.ForeColor = ok ? Accent : Danger;
            _lblStatus.Text = s;
        }

        // 整理输入框：每行去掉首尾空白，自动删除空行。
        private void NormalizeInput()
        {
            string normalized = DirectRules.NormalizeText(_txt.Text);
            if (_txt.Text != normalized)
            {
                _txt.Text = normalized;
            }
        }

        // 校验并保存直连域名；应用成功后关闭窗口，失败时留在窗口内显示原因。
        private void Save()
        {
            NormalizeInput();
            string err = DirectRules.Save(_txt.Text);
            if (err != null)
            {
                _lblStatus.ForeColor = Danger;
                _lblStatus.Text = err;
                return;
            }

            try { ConfigBuilder.Build(_ctx.Core.ProxyPort, _ctx.Core.ApiPort); }
            catch (Exception ex)
            {
                _lblStatus.ForeColor = Danger;
                _lblStatus.Text = "生成配置失败：" + ex.Message;
                return;
            }

            if (_ctx.Core.Running)
            {
                if (ClashApi.ReloadConfig(Paths.RuntimeConfig))
                {
                    Log.Write("直连域名已应用（热重载）");
                    _lblStatus.ForeColor = Accent;
                    _lblStatus.Text = "已保存并应用，连接不会中断。";
                }
                else
                {
                    _ctx.ReloadProfile();
                    _lblStatus.ForeColor = Accent;
                    _lblStatus.Text = "已保存并应用（内核已重启）。";
                }
            }
            else
            {
                _lblStatus.ForeColor = Accent;
                _lblStatus.Text = "已保存，下次启动代理时生效。";
            }

            // 保存并应用成功后自动关闭窗口；校验失败/生成配置失败的分支已在上面直接 return。
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    // ================================================================== 关闭确认

    internal enum CloseChoice { Tray, Exit }

    internal class CloseConfirmForm : Form
    {
        private static readonly Color Accent = Color.FromArgb(46, 160, 67);
        private static readonly Color TextMain = Color.FromArgb(33, 37, 41);
        private static readonly Color TextSub = Color.FromArgb(110, 118, 129);
        private static readonly Color Line = Color.FromArgb(226, 230, 235);

        public bool Remember { get; private set; }
        public CloseChoice Chosen { get; private set; }

        private readonly CheckBox _chkRemember;

        public CloseConfirmForm()
        {
            Chosen = CloseChoice.Tray;
            Text = "关闭 ClashKit";
            ClientSize = new Size(430, 208);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9f);
            try { Icon = KitContext.MakeIcon(); } catch { }

            Label title = new Label();
            title.Text = "要关闭窗口，还是让它留在后台？";
            title.Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
            title.Location = new Point(22, 18);
            title.Size = new Size(390, 28);
            Controls.Add(title);

            Label msg = new Label();
            msg.Text = "「最小化到托盘」继续运行，代理保持开启；\r\n「退出程序」会立刻关闭系统代理并结束进程。";
            msg.ForeColor = TextSub;
            msg.Location = new Point(24, 54);
            msg.Size = new Size(386, 44);
            Controls.Add(msg);

            _chkRemember = new CheckBox();
            _chkRemember.Text = "记住我的选择，下次不再询问";
            _chkRemember.Location = new Point(24, 106);
            _chkRemember.Size = new Size(300, 22);
            _chkRemember.ForeColor = TextSub;
            _chkRemember.FlatStyle = FlatStyle.System;
            Controls.Add(_chkRemember);

            Button btnTray = MakeFlat("最小化到托盘", 24, 146, 150, 38, Accent, Color.White, true);
            btnTray.Click += delegate { Finish(CloseChoice.Tray); };
            Controls.Add(btnTray);

            Button btnExit = MakeFlat("退出程序", 186, 146, 110, 38, Color.FromArgb(203, 68, 74), Color.White, true);
            btnExit.Click += delegate { Finish(CloseChoice.Exit); };
            Controls.Add(btnExit);

            Button btnCancel = MakeFlat("取消", 308, 146, 96, 38, Color.FromArgb(244, 246, 249), TextMain, false);
            btnCancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(btnCancel);

            AcceptButton = btnTray;
            CancelButton = btnCancel;
        }

        private static Button MakeFlat(string text, int x, int y, int w, int h, Color bg, Color fg, bool solid)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = solid ? 0 : 1;
            b.FlatAppearance.BorderColor = Line;
            b.BackColor = bg;
            b.ForeColor = fg;
            if (solid) b.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            b.Cursor = Cursors.Hand;
            b.UseVisualStyleBackColor = false;
            return b;
        }

        private void Finish(CloseChoice choice)
        {
            Chosen = choice;
            Remember = _chkRemember.Checked;
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    // ================================================================== 端口占用

    // 端口被其他程序监听时的提示框：说明是谁占着，并让用户确认是否关闭它后重试。
    internal class PortConflictForm : Form
    {
        private static readonly Color TextMain = Color.FromArgb(33, 37, 41);
        private static readonly Color TextSub = Color.FromArgb(110, 118, 129);
        private static readonly Color Line = Color.FromArgb(226, 230, 235);
        private static readonly Color Danger = Color.FromArgb(203, 68, 74);

        public PortConflictForm(int port, List<int> pids)
        {
            if (pids == null) pids = new List<int>();

            Text = "端口被占用";
            ClientSize = new Size(470, 236);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9f);
            try { Icon = KitContext.MakeIcon(); } catch { }

            Label title = new Label();
            title.Text = "端口 " + port + " 已被占用";
            title.Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
            title.ForeColor = TextMain;
            title.Location = new Point(22, 18);
            title.Size = new Size(426, 28);
            Controls.Add(title);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("启动代理需要使用本机端口 " + port + "，但它目前被下面的程序监听：");
            sb.AppendLine();
            if (pids.Count == 0)
            {
                sb.AppendLine("    未能识别占用程序（可能以管理员身份运行）");
                sb.AppendLine();
                sb.AppendLine("请先在任务管理器或资源监视器中关闭它，再重新启动代理。");
            }
            else
            {
                int shown = Math.Min(pids.Count, 3);
                for (int i = 0; i < shown; i++)
                {
                    sb.AppendLine("    " + DescribePid(pids[i]));
                }
                if (pids.Count > shown)
                {
                    sb.AppendLine("    … 另有 " + (pids.Count - shown) + " 个进程");
                }
                sb.AppendLine();
                sb.AppendLine("关闭它会中断该程序当前的网络连接。");
                sb.AppendLine("是否关闭占用端口的程序并重新启动代理？");
            }

            Label msg = new Label();
            msg.Text = sb.ToString().TrimEnd();
            msg.ForeColor = TextSub;
            msg.Location = new Point(24, 52);
            msg.Size = new Size(422, 122);
            Controls.Add(msg);

            Button btnClose = MakeFlat("关闭占用程序并启动", 24, 180, 214, 38, Danger, Color.White, true);
            btnClose.Enabled = pids.Count > 0;
            btnClose.Click += delegate { DialogResult = DialogResult.OK; Close(); };
            Controls.Add(btnClose);

            Button btnCancel = MakeFlat("取消", 344, 180, 102, 38, Color.FromArgb(244, 246, 249), TextMain, false);
            btnCancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(btnCancel);

            // 默认按钮放在“取消”上，避免回车误杀其他程序。
            AcceptButton = btnCancel;
            CancelButton = btnCancel;
        }

        // 把 PID 显示成“进程名（PID n）”，进程已退出或无权读取时退回只显示 PID。
        private static string DescribePid(int pid)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    return p.ProcessName + "（PID " + pid + "）";
                }
            }
            catch
            {
                return "PID " + pid;
            }
        }

        private static Button MakeFlat(string text, int x, int y, int w, int h, Color bg, Color fg, bool solid)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = solid ? 0 : 1;
            b.FlatAppearance.BorderColor = Line;
            b.BackColor = bg;
            b.ForeColor = fg;
            if (solid) b.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            b.Cursor = Cursors.Hand;
            b.UseVisualStyleBackColor = false;
            return b;
        }
    }

    // ================================================================== 关于

    // 「关于 ClashKit」窗口：展示软件名称、版本、更新时间、来源地址和数据目录。
    internal class AboutForm : Form
    {
        private static readonly Color TextMain = Color.FromArgb(33, 37, 41);
        private static readonly Color TextSub = Color.FromArgb(110, 118, 129);
        private static readonly Color Line = Color.FromArgb(226, 230, 235);
        private static readonly Color Accent = Color.FromArgb(46, 160, 67);
        private static readonly Color LinkBlue = Color.FromArgb(48, 120, 210);

        private readonly Label _lblStatus;

        public AboutForm()
        {
            Text = "关于 ClashKit";
            ClientSize = new Size(560, 420);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9f);
            try { Icon = KitContext.MakeIcon(); } catch { }

            Label title = new Label();
            title.Text = AppInfo.Name;
            title.Font = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold);
            title.ForeColor = TextMain;
            title.Location = new Point(24, 18);
            title.Size = new Size(300, 34);
            Controls.Add(title);

            Label versionTag = new Label();
            versionTag.Text = "v" + AppInfo.Version;
            versionTag.Font = new Font("Consolas", 11f, FontStyle.Bold);
            versionTag.ForeColor = TextSub;
            versionTag.TextAlign = ContentAlignment.MiddleRight;
            versionTag.Location = new Point(390, 22);
            versionTag.Size = new Size(146, 26);
            Controls.Add(versionTag);

            Label sub = new Label();
            sub.Text = "Clash / Mihomo 客户端 · 系统代理生命周期管理";
            sub.ForeColor = TextSub;
            sub.Location = new Point(26, 53);
            sub.Size = new Size(510, 22);
            Controls.Add(sub);

            Panel line = new Panel();
            line.Location = new Point(24, 84);
            line.Size = new Size(512, 1);
            line.BackColor = Line;
            Controls.Add(line);

            int y = 102;
            AddRow("软件名称", AppInfo.Name, ref y);
            AddRow("当前版本", "v" + AppInfo.Version, ref y);
            AddRow("更新时间", AppInfo.UpdateTime, ref y);
            AddRow("维护者", AppInfo.Author, ref y);
            AddLink("软件来源", AppInfo.SourceUrl, ref y);
            AddLink("发布页面", AppInfo.ReleasesUrl, ref y);
            AddRow("数据目录", Paths.BaseDir, ref y);

            _lblStatus = new Label();
            _lblStatus.Text = "「更新时间」为当前程序包的构建时间。";
            _lblStatus.ForeColor = TextSub;
            _lblStatus.Font = new Font("Microsoft YaHei UI", 8.5f);
            _lblStatus.Location = new Point(26, 312);
            _lblStatus.Size = new Size(510, 22);
            Controls.Add(_lblStatus);

            Button btnFolder = MakeFlat("打开数据目录", 24, 360, 136, 38, Color.FromArgb(244, 246, 249), TextMain, false);
            btnFolder.Click += delegate
            {
                try { Process.Start("explorer.exe", Paths.BaseDir); } catch { }
            };
            Controls.Add(btnFolder);

            Button btnCopy = MakeFlat("复制版本信息", 170, 360, 130, 38, Color.FromArgb(244, 246, 249), TextMain, false);
            btnCopy.Click += delegate
            {
                try
                {
                    Clipboard.SetText(BuildInfoText());
                    _lblStatus.ForeColor = Accent;
                    _lblStatus.Text = "已复制版本信息到剪贴板。";
                }
                catch (Exception ex)
                {
                    _lblStatus.ForeColor = TextSub;
                    _lblStatus.Text = "复制失败：" + ex.Message;
                }
            };
            Controls.Add(btnCopy);

            Button btnClose = MakeFlat("关闭", 434, 360, 102, 38, Accent, Color.White, true);
            btnClose.Click += delegate { DialogResult = DialogResult.OK; Close(); };
            Controls.Add(btnClose);
            AcceptButton = btnClose;
            CancelButton = btnClose;
        }

        // 添加一行“字段名 + 字段值”的只读信息。
        private void AddRow(string name, string value, ref int y)
        {
            Label key = new Label();
            key.Text = name;
            key.ForeColor = TextSub;
            key.Location = new Point(26, y);
            key.Size = new Size(88, 22);
            Controls.Add(key);

            Label val = new Label();
            val.Text = value;
            val.ForeColor = TextMain;
            val.Location = new Point(122, y);
            val.Size = new Size(410, 22);
            val.AutoEllipsis = true;
            Controls.Add(val);
            y += 30;
        }

        // 添加一行可点击的地址。
        private void AddLink(string name, string url, ref int y)
        {
            Label key = new Label();
            key.Text = name;
            key.ForeColor = TextSub;
            key.Location = new Point(26, y);
            key.Size = new Size(88, 22);
            Controls.Add(key);

            LinkLabel link = new LinkLabel();
            link.Text = url;
            link.Location = new Point(122, y);
            link.Size = new Size(410, 22);
            link.LinkColor = LinkBlue;
            link.ActiveLinkColor = Color.FromArgb(24, 85, 170);
            link.VisitedLinkColor = LinkBlue;
            link.LinkBehavior = LinkBehavior.HoverUnderline;
            link.LinkArea = new LinkArea(0, url.Length);
            link.LinkClicked += delegate
            {
                try { Process.Start(url); }
                catch (Exception ex)
                {
                    MessageBox.Show("无法打开链接：\r\n" + ex.Message, "ClashKit",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            Controls.Add(link);
            y += 30;
        }

        // 拼出供剪贴板复制的版本与来源信息。
        private static string BuildInfoText()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("软件名称：" + AppInfo.Name);
            sb.AppendLine("当前版本：v" + AppInfo.Version);
            sb.AppendLine("更新时间：" + AppInfo.UpdateTime);
            sb.AppendLine("维护者：" + AppInfo.Author);
            sb.AppendLine("软件来源：" + AppInfo.SourceUrl);
            sb.AppendLine("发布页面：" + AppInfo.ReleasesUrl);
            sb.AppendLine("数据目录：" + Paths.BaseDir);
            return sb.ToString();
        }

        // 生成与对话框现有按钮风格一致的扁平按钮。
        private static Button MakeFlat(string text, int x, int y, int w, int h, Color bg, Color fg, bool solid)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = solid ? 0 : 1;
            b.FlatAppearance.BorderColor = Line;
            b.BackColor = bg;
            b.ForeColor = fg;
            if (solid) b.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            b.Cursor = Cursors.Hand;
            b.UseVisualStyleBackColor = false;
            return b;
        }
    }

    // ================================================================== 上下文

    internal class KitContext : ApplicationContext
    {
        public readonly CoreRunner Core = new CoreRunner();

        private readonly NotifyIcon _tray;
        private MainForm _form;
        private bool _exiting;
        private readonly Icon _iconOn;
        private readonly Icon _iconOff;
        private readonly ToolStripMenuItem _miAuto;
        private readonly ToolStripMenuItem _miStartOnLaunch;

        public bool IsExiting { get { return _exiting; } }
        public MainForm Form { get { return _form; } }

        private readonly bool _skipSystemProxy;

        public KitContext(bool startMinimized, bool skipSystemProxy, bool autoStart)
        {
            _skipSystemProxy = skipSystemProxy;
            _form = new MainForm(this);

            Core.UnexpectedExit = delegate { Refresh(); };

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add(new ToolStripMenuItem("显示主界面", null, delegate { ShowMain(); }));
            menu.Items.Add(new ToolStripMenuItem("启动 / 停止代理", null, delegate { ToggleProxy(); }));
            menu.Items.Add(new ToolStripMenuItem("导入订阅…", null, delegate
            {
                using (ImportForm f = new ImportForm(this)) f.ShowDialog();
            }));            menu.Items.Add(new ToolStripMenuItem("不走代理的域名…", null, delegate
            {
                using (DirectDomainsForm f = new DirectDomainsForm(this)) f.ShowDialog();
            }));
            menu.Items.Add(new ToolStripMenuItem("打开日志目录", null, delegate
            {
                try { Process.Start("explorer.exe", Paths.BaseDir); } catch { }
            }));
            menu.Items.Add(new ToolStripSeparator());
            _miAuto = new ToolStripMenuItem("开机启动 ClashKit", null, delegate { ToggleAutoStart(); });
            _miAuto.Checked = IsAutoStart();
            menu.Items.Add(_miAuto);

            _miStartOnLaunch = new ToolStripMenuItem("启动时自动开启代理", null, delegate { ToggleStartOnLaunch(); });
            _miStartOnLaunch.Checked = Settings.GetInt("StartProxyOnLaunch", 0) == 1;
            menu.Items.Add(_miStartOnLaunch);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("关于 ClashKit", null, delegate { ShowAbout(); }));
            menu.Items.Add(new ToolStripMenuItem("退出", null, delegate { ExitApp(); }));
            menu.Opening += delegate
            {
                _miAuto.Checked = IsAutoStart();
                _miStartOnLaunch.Checked = Settings.GetInt("StartProxyOnLaunch", 0) == 1;
            };

            _iconOn = MakeStateIcon(true);
            _iconOff = MakeStateIcon(false);

            _tray = new NotifyIcon();
            _tray.Icon = _iconOff;
            _tray.Text = "ClashKit";
            _tray.ContextMenuStrip = menu;
            _tray.Visible = true;
            _tray.DoubleClick += delegate { ShowMain(); };

            SystemEvents.SessionEnding += delegate { Cleanup(); };
            AppDomain.CurrentDomain.ProcessExit += delegate { Cleanup(); };

            if (!startMinimized) _form.Show();

            // 默认启动后是“已停止”状态，由用户点「启动代理」才开始
            if (autoStart) StartProxy();
            else Log.Write("启动时默认不开启代理（点「启动代理」开始）");
            UpdateTray();

            // 默认不在启动时检查订阅更新；只有用户显式打开开关才检查
            if (Settings.GetInt("CheckUpdateOnStart", 0) == 1) ScheduleAutoUpdate();
            else Log.Write("启动时不检查订阅更新（默认）");
        }

        // 托盘图标按运行状态变色
        private static readonly List<Bitmap> _iconKeepAlive = new List<Bitmap>();

        private static Icon MakeStateIcon(bool running)
        {
            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                g.Clear(Color.Transparent);

                Color top = running ? Color.FromArgb(62, 208, 102) : Color.FromArgb(178, 184, 194);
                Color bottom = running ? Color.FromArgb(22, 120, 58) : Color.FromArgb(126, 134, 146);
                Rectangle rect = new Rectangle(0, 0, 32, 32);
                using (System.Drawing.Drawing2D.LinearGradientBrush brush =
                       new System.Drawing.Drawing2D.LinearGradientBrush(rect, top, bottom, 60f))
                using (System.Drawing.Drawing2D.GraphicsPath path = RoundedRect(rect, 7))
                {
                    g.FillPath(brush, path);
                }
                using (Font f = new Font("Segoe UI", 18f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (SolidBrush w = new SolidBrush(Color.White))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString("C", f, w, new RectangleF(0, -1, 32, 32), sf);
                }
            }
            _iconKeepAlive.Add(bmp);
            return Icon.FromHandle(bmp.GetHicon());
        }

        private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            System.Drawing.Drawing2D.GraphicsPath p = new System.Drawing.Drawing2D.GraphicsPath();
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public void UpdateTray()
        {
            try
            {
                bool running = Core.Running;
                _tray.Icon = running ? _iconOn : _iconOff;
                string text = running
                    ? "ClashKit 运行中 :" + Core.ProxyPort + (SystemProxy.On ? " 代理已开" : " 代理已关")
                    : "ClashKit 已停止";
                if (text.Length > 63) text = text.Substring(0, 63);
                _tray.Text = text;
            }
            catch { }
        }

        private static string RunKeyPath { get { return @"Software\Microsoft\Windows\CurrentVersion\Run"; } }

        private static bool IsAutoStart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                {
                    return k != null && k.GetValue("ClashKit") != null;
                }
            }
            catch { return false; }
        }

        private void ToggleStartOnLaunch()
        {
            try
            {
                bool cur = Settings.GetInt("StartProxyOnLaunch", 0) == 1;
                Settings.Set("StartProxyOnLaunch", cur ? "0" : "1");
                Log.Write("启动时自动开启代理 = " + (!cur));
            }
            catch (Exception ex) { Log.Write("设置启动行为失败：" + ex.Message); }
        }

        private void ToggleAutoStart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (k == null) return;
                    if (IsAutoStart()) k.DeleteValue("ClashKit", false);
                    else k.SetValue("ClashKit", "\"" + Application.ExecutablePath + "\" --minimized");
                }
                Log.Write("开机启动 ClashKit = " + IsAutoStart());
            }
            catch (Exception ex) { Log.Write("设置开机启动失败：" + ex.Message); }
        }

        private static Bitmap _iconBmp;

        public static Icon MakeIcon()
        {
            // 优先用 exe 里嵌入的图标
            try
            {
                Icon embedded = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (embedded != null) return embedded;
            }
            catch { }

            _iconBmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(_iconBmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(46, 160, 67)))
                    g.FillEllipse(b, 1, 1, 30, 30);
                using (Font f = new Font("Segoe UI", 17f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (SolidBrush w = new SolidBrush(Color.White))
                {
                    SizeF sz = g.MeasureString("C", f);
                    g.DrawString("C", f, w, (32 - sz.Width) / 2, (32 - sz.Height) / 2);
                }
            }
            return Icon.FromHandle(_iconBmp.GetHicon());
        }

        public void ShowMain()
        {
            if (_form == null || _form.IsDisposed) _form = new MainForm(this);
            _form.Show();
            if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
            _form.Activate();
            _form.RefreshNow();
        }

        // 打开「关于」窗口，显示软件名称、版本、更新时间、来源地址与数据目录。
        public void ShowAbout()
        {
            using (AboutForm dlg = new AboutForm())
            {
                dlg.ShowDialog(_form);
            }
        }

        // 关闭窗口：按设置放后台 / 退出，或弹框询问
        public void HandleCloseRequest()
        {
            string action = Settings.Get("CloseAction", "ask");
            if (string.Equals(action, "tray", StringComparison.OrdinalIgnoreCase)) { HideToTray(); return; }
            if (string.Equals(action, "exit", StringComparison.OrdinalIgnoreCase)) { ExitApp(); return; }

            using (CloseConfirmForm dlg = new CloseConfirmForm())
            {
                if (dlg.ShowDialog(_form) != DialogResult.OK) return;

                bool toTray = dlg.Chosen == CloseChoice.Tray;
                if (dlg.Remember) Settings.Set("CloseAction", toTray ? "tray" : "exit");

                if (toTray) HideToTray();
                else ExitApp();
            }
        }

        public void HideToTray()
        {            _form.Hide();
            _tray.ShowBalloonTip(1500, "ClashKit", "已最小化到托盘，代理继续运行。", ToolTipIcon.Info);
        }

        public void StartProxy()
        {
            if (Core.Running) return;
            while (true)
            {
                try
                {
                    Core.Start();
                    if (!_skipSystemProxy) SystemProxy.Enable(Core.ProxyPort);
                    break;
                }
                catch (PortInUseException pex)
                {
                    Log.Write("启动失败：" + pex.Message);
                    Core.Stop();
                    if (!_skipSystemProxy) SystemProxy.Disable();
                    if (Program.BatchMode) break;

                    bool closeOwners;
                    using (PortConflictForm dlg = new PortConflictForm(pex.Port, pex.Pids))
                    {
                        closeOwners = dlg.ShowDialog(_form) == DialogResult.OK;
                    }
                    if (!closeOwners)
                    {
                        Log.Write("用户取消关闭占用端口 " + pex.Port + " 的程序");
                        break;
                    }

                    string closeError;
                    if (!ClosePortOwners(pex.Port, pex.Pids, out closeError))
                    {
                        Log.Write("关闭占用端口失败：" + closeError);
                        MessageBox.Show("没能关闭占用端口的程序：\r\n\r\n" + closeError, "ClashKit",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        break;
                    }
                    // 占用进程已关闭且端口已释放，回到循环重新启动代理。
                }
                catch (Exception ex)
                {
                    Log.Write("启动失败：" + ex.Message);
                    Core.Stop();
                    if (!_skipSystemProxy) SystemProxy.Disable();
                    if (!Program.BatchMode)
                    {
                        MessageBox.Show("ClashKit 启动时出错了：\r\n\r\n" + ex.Message, "ClashKit",
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    break;
                }
            }
            Refresh();
        }

        // 结束占用端口的监听进程，并确认端口已经不再监听；失败时返回可展示的原因。
        private static bool ClosePortOwners(int port, List<int> pids, out string error)
        {
            error = "";
            if (pids == null || pids.Count == 0)
            {
                error = "没有识别到占用端口的进程，请在任务管理器里手动关闭后重试。";
                return false;
            }

            int selfPid = Process.GetCurrentProcess().Id;
            foreach (int pid in pids)
            {
                if (pid <= 4 || pid == selfPid)
                {
                    error = "PID " + pid + " 是系统进程或 ClashKit 自身，不能自动关闭。";
                    return false;
                }
                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        string name = p.ProcessName;
                        Log.Write("结束占用端口的进程：" + name + "（PID=" + pid + "）");
                        p.Kill();
                        if (!p.WaitForExit(3000))
                        {
                            error = "结束进程 " + name + "（PID=" + pid + "）超时，请手动关闭后重试。";
                            return false;
                        }
                        Log.Write("已结束占用端口的进程：" + name + "（PID=" + pid + "）");
                    }
                }
                catch (ArgumentException)
                {
                    // 弹窗期间进程可能已自行退出，继续确认端口是否已释放。
                }
                catch (Exception ex)
                {
                    error = "结束 PID " + pid + " 失败：" + ex.Message;
                    return false;
                }
            }

            if (CoreRunner.WaitPort(port, 2000))
            {
                error = "占用程序已结束，但端口 " + port + " 仍在监听，请手动确认后重试。";
                return false;
            }
            return true;
        }

        public void StopProxy()
        {
            Core.Stop();
            SystemProxy.Disable();
            Refresh();
        }

        public void ToggleProxy()
        {
            if (Core.Running) StopProxy(); else StartProxy();
        }

        public void ToggleSystemProxy()
        {
            if (!Core.Running)
            {
                MessageBox.Show("内核没有运行，先点「启动代理」。", "ClashKit",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (SystemProxy.On) SystemProxy.Disable();
            else SystemProxy.Enable(Core.ProxyPort);
            Refresh();
        }

        private void Refresh()
        {
            try { if (_form != null && !_form.IsDisposed) _form.RefreshNow(); } catch { }
            UpdateTray();
        }

        // 后台线程触发订阅切换时，切回 UI 线程执行
        public void PostReloadProfile()
        {
            try
            {
                if (_form != null && !_form.IsDisposed) _form.BeginInvoke((Action)ReloadProfile);
                else ReloadProfile();
            }
            catch { ReloadProfile(); }
        }

        // 手动更新当前订阅（用户点按钮才走这里）
        public void UpdateActiveNow()
        {
            string active = ProfileStore.ActiveName();
            if (string.IsNullOrEmpty(active))
            {
                MessageBox.Show("现在还没有通过 ClashKit 导入的订阅。\r\n先点「导入订阅地址…」或「从文件导入…」，导入后就能在线更新了。",
                    "ClashKit", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (string.IsNullOrEmpty(SubscriptionImporter.GetUrl(active)))
            {
                MessageBox.Show("这条订阅是从本地文件导入的，没有来源地址。\r\n重新导入一次带地址的订阅，就能在线更新了。",
                    "ClashKit", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Log.Write("手动触发订阅更新：" + active);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string message;
                bool ok = SubscriptionImporter.Update(active, out message);
                Log.Write("手动更新结果：" + message);
                try
                {
                    if (_form != null && !_form.IsDisposed)
                    {
                        _form.BeginInvoke((Action)delegate
                        {
                            if (ok) PostReloadProfile();
                            MessageBox.Show(message, "ClashKit",
                                MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                        });
                    }
                }
                catch { }
            });
        }

        // ---------------- 订阅自动更新 ----------------

        private void ScheduleAutoUpdate()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Thread.Sleep(5000); } catch { }
                try { AutoUpdateCheck(); }
                catch (Exception ex) { Log.Write("自动更新异常：" + ex.Message); }
            });
        }

        private void AutoUpdateCheck()
        {
            string active = ProfileStore.ActiveName();
            if (string.IsNullOrEmpty(active)) { Log.Write("未使用导入的订阅，跳过自动更新"); return; }

            string url = SubscriptionImporter.GetUrl(active);
            if (string.IsNullOrEmpty(url)) { Log.Write("当前订阅没有记录地址，跳过自动更新"); return; }

            int hours = Settings.GetInt("UpdateHours", 24);
            if (hours <= 0) { Log.Write("自动更新已关闭（UpdateHours=0）"); return; }

            string path = Path.Combine(ProfileStore.Dir, active);
            if (!File.Exists(path)) return;

            double ageHours = (DateTime.Now - File.GetLastWriteTime(path)).TotalHours;
            if (ageHours < hours)
            {
                Log.Write(string.Format("订阅 {0:0.0} 小时前更新过（阈值 {1} 小时），跳过", ageHours, hours));
                return;
            }

            Log.Write("订阅已超过 " + hours + " 小时未更新，开始自动更新");
            string message;
            if (SubscriptionImporter.Update(active, out message))
            {
                Log.Write("自动更新成功：" + message);
                PostReloadProfile();
            }
            else
            {
                Log.Write("自动更新失败：" + message);
            }
        }

        // 导入或切换订阅后：重启内核并刷新界面
        public void ReloadProfile()
        {
            bool wasRunning = Core.Running;
            if (wasRunning) StopProxy();
            try { if (_form != null && !_form.IsDisposed) _form.ResetGroups(); } catch { }
            if (wasRunning) StartProxy();
            Refresh();
            Log.Write("订阅已切换，内核已按新配置重启=" + wasRunning);
        }

        public void Cleanup()
        {
            if (_exiting) return;
            _exiting = true;
            try { Core.Stop(); } catch { }
            try { Core.ReleasePortOnExit(); } catch { }
            // 截图/批处理模式（_skipSystemProxy）不碰系统代理，避免误关正在运行的实例
            if (!_skipSystemProxy) { try { SystemProxy.Disable(); } catch { } }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            Log.Write("ClashKit 已退出，代理已清理");
        }

        public void ExitApp()
        {
            Cleanup();
            try { if (_form != null && !_form.IsDisposed) _form.Dispose(); } catch { }
            ExitThread();
        }
    }

    // ================================================================== 自检

    internal static class SelfTest
    {
        public static void Run()
        {
            Paths.Ensure();
            StringBuilder r = new StringBuilder();
            r.AppendLine("ClashKit selftest @ " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            int ok = 0, fail = 0;
            Action<string, bool> check = delegate(string name, bool pass)
            {
                r.AppendLine((pass ? "[PASS] " : "[FAIL] ") + name);
                if (pass) ok++; else fail++;
            };

            CoreRunner core = new CoreRunner();
            try
            {
                string exe = CoreRunner.FindCoreExe();
                check("找到内核: " + (exe ?? "null"), exe != null);

                string cfg = ConfigBuilder.Build(core.ProxyPort, core.ApiPort);
                check("生成运行配置", File.Exists(cfg));
                check("运行配置含 mixed-port", File.ReadAllText(cfg).Contains("mixed-port: " + core.ProxyPort));

                try
                {
                    SystemProxy.Disable();
                    check("初始代理已关闭", SystemProxy.ProxyEnable == 0 && !SystemProxy.PerConnOn());
                }
                catch (Exception ex) { check("初始代理已关闭 (" + ex.Message + ")", false); }

                core.Start();
                check("内核启动且端口监听", CoreRunner.WaitPort(core.ProxyPort, 3000));
                check("内核进程存活", core.Running);
                check("控制 API 可访问", ClashApi.Ping(3000));

                List<string> groups = ClashApi.GetGroups();
                check("读到分组 (" + groups.Count + " 个)", groups.Count > 0);
                if (groups.Count > 0)
                {
                    List<string> nodes = ClashApi.GetNodes(groups[0]);
                    check("读到节点 (" + nodes.Count + " 个)", nodes.Count > 0);
                }

                long[] t = ClashApi.GetTraffic();
                check("流量接口可访问", t != null);

                try
                {
                    SystemProxy.Enable(core.ProxyPort);
                    check("开启后 ProxyEnable=1", SystemProxy.ProxyEnable == 1);
                    check("开启后 perConn=1", SystemProxy.PerConnOn());
                }
                catch (Exception ex) { check("开启系统代理 (" + ex.Message + ")", false); }

                try
                {
                    SystemProxy.Disable();
                    check("关闭后 ProxyEnable=0", SystemProxy.ProxyEnable == 0);
                    check("关闭后 perConn=0", !SystemProxy.PerConnOn());
                }
                catch (Exception ex) { check("关闭系统代理 (" + ex.Message + ")", false); }
            }
            catch (Exception ex)
            {
                r.AppendLine("[FAIL] 异常: " + ex.Message);
                fail++;
            }
            finally
            {
                try { core.Stop(); } catch { }
                try { SystemProxy.Disable(); } catch { }
                check("内核已停止", !core.Running);
                check("端口已释放", !CoreRunner.WaitPort(core.ProxyPort, 800));
            }

            // ---- 直连域名 ----
            check("直连域名解析：后缀/关键字/精确",
                DirectRules.ToRule("example.com") == "DOMAIN-SUFFIX,example.com,DIRECT" &&
                DirectRules.ToRule("foo") == "DOMAIN-KEYWORD,foo,DIRECT" &&
                DirectRules.ToRule("=api.example.com") == "DOMAIN,api.example.com,DIRECT");
            check("直连域名解析：拒绝非法输入", DirectRules.ToRule("bad,hack") == null);
            bool directInjOk;
            List<string> fakeRules = new List<string>();
            fakeRules.Add("rules:");
            fakeRules.Add("- MATCH,DIRECT");
            List<string> directInjected = ConfigBuilder.InjectDirectRules(fakeRules, new List<string> { "DOMAIN-SUFFIX,example.com,DIRECT" }, out directInjOk);
            check("直连规则注入 rules 最前", directInjOk && directInjected.Count == 3 && directInjected[1] == "- DOMAIN-SUFFIX,example.com,DIRECT");
            r.AppendLine("结果: " + ok + " passed, " + fail + " failed");
            File.WriteAllText(Paths.SelfTestLog, r.ToString(), Encoding.UTF8);
            Environment.Exit(fail == 0 ? 0 : 1);
        }
    }

    // ================================================================== 入口

    internal static class Program
    {
        public static bool BatchMode;

        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                Run(args);
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "clashkit-crash.txt"),
                        DateTime.Now + Environment.NewLine + ex, Encoding.UTF8);
                }
                catch { }
                throw;
            }
        }

        // 检查并更新一次（--checkupdate 用，逻辑与启动时一致）
        // 截图：默认抓屏；设 CLASHKIT_SHOT_MODE=bitmap 时改为离屏渲染（窗口被遮挡也能出图）
        private static void SaveShot(Form f, string path)
        {
            Rectangle r = new Rectangle(f.Left, f.Top, f.Width, f.Height);
            using (Bitmap b = new Bitmap(r.Width, r.Height))
            {
                if (string.Equals(Environment.GetEnvironmentVariable("CLASHKIT_SHOT_MODE"), "bitmap", StringComparison.OrdinalIgnoreCase))
                {
                    f.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height));
                }
                else
                {
                    using (Graphics g = Graphics.FromImage(b)) g.CopyFromScreen(r.Left, r.Top, 0, 0, r.Size);
                }
                b.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        private static bool CheckUpdateOnce(out string output)
        {
            output = "";
            if (Settings.GetInt("CheckUpdateOnStart", 0) != 1)
            {
                output = "启动时检查更新未开启（CheckUpdateOnStart=0），不做任何请求";
                return false;
            }
            string active = ProfileStore.ActiveName();
            if (string.IsNullOrEmpty(active)) { output = "当前没有使用导入的订阅"; return false; }
            string url = SubscriptionImporter.GetUrl(active);
            if (string.IsNullOrEmpty(url)) { output = "当前订阅没有记录地址"; return false; }

            int hours = Settings.GetInt("UpdateHours", 24);
            if (hours <= 0) { output = "更新间隔为 0，已关闭"; return false; }

            string path = Path.Combine(ProfileStore.Dir, active);
            if (!File.Exists(path)) { output = "订阅文件不存在"; return false; }

            double age = (DateTime.Now - File.GetLastWriteTime(path)).TotalHours;
            if (age < hours)
            {
                output = string.Format("订阅 {0:0.0} 小时前更新过（阈值 {1} 小时），跳过", age, hours);
                return false;
            }

            string message;
            bool ok = SubscriptionImporter.Update(active, out message);
            output = message;
            return ok;
        }

        private static void Run(string[] args)
        {
            BatchMode = args.Length >= 1 &&
                        (args[0] == "--selftest" || args[0] == "--screenshot" || args[0] == "--watch" ||
                         args[0] == "--import" || args[0] == "--update" || args[0] == "--import-file" ||
                         args[0] == "--checkupdate");

            if (args.Length >= 2 && args[0] == "--watch")
            {
                int pid;
                if (int.TryParse(args[1], out pid)) Watchdog.Run(pid);
                return;
            }
            if (args.Length >= 1 && args[0] == "--selftest")
            {
                SelfTest.Run();
                return;
            }

            // 命令行导入订阅：ClashKit.exe --import <url> [备注名]
            if (args.Length >= 2 && args[0] == "--import")
            {
                string msg;
                string saved = SubscriptionImporter.Import(args[1], args.Length >= 3 ? args[2] : "", out msg);
                Log.Write("命令行导入：" + msg);
                Console.WriteLine(msg);
                Environment.Exit(saved != null ? 0 : 1);
                return;
            }

            // 命令行从文件导入：ClashKit.exe --import-file <路径> [备注名]
            if (args.Length >= 2 && args[0] == "--import-file")
            {
                string msg;
                string saved = SubscriptionImporter.ImportFile(args[1], args.Length >= 3 ? args[2] : "", out msg);
                Log.Write("命令行从文件导入：" + msg);
                Console.WriteLine(msg);
                Environment.Exit(saved != null ? 0 : 1);
                return;
            }

            // 命令行检查一次订阅更新：ClashKit.exe --checkupdate
            if (args.Length >= 1 && args[0] == "--checkupdate")
            {
                string output;
                bool changed = CheckUpdateOnce(out output);
                Console.WriteLine(output);
                Log.Write("命令行检查更新：" + output + "（changed=" + changed + "）");
                Environment.Exit(changed ? 0 : 2);
                return;
            }

            // 命令行更新某条订阅：ClashKit.exe --update <文件名>
            if (args.Length >= 2 && args[0] == "--update")
            {
                string msg;
                bool ok = SubscriptionImporter.Update(args[1], out msg);
                Log.Write("命令行更新：" + msg);
                Console.WriteLine(msg);
                Environment.Exit(ok ? 0 : 1);
                return;
            }

            bool startMinimized = args.Length >= 1 && args[0] == "--minimized";

            bool created;
            string mutexName = BatchMode ? "ClashKit.SingleInstance.Batch" : "ClashKit.SingleInstance";
            using (Mutex mtx = new Mutex(true, mutexName, out created))
            {
                if (!created)
                {
                    if (!BatchMode)
                    {
                        MessageBox.Show("ClashKit 已经在运行了（看右下角托盘）。", "ClashKit",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return;
                }

                Paths.Ensure();
                Log.Write("ClashKit 启动");

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                // 截图模式：起内核、渲染界面、存图、退出（不碰系统代理）
                if (args.Length >= 2 && args[0] == "--screenshot")
                {
                    // 只渲染「关闭确认框」：--screenshot <png> close
                    if (args.Length >= 3 && args[2] == "close")
                    {
                        string shotPath = args[1];
                        CloseConfirmForm dlg = new CloseConfirmForm();
                        dlg.Shown += delegate
                        {
                            DateTime t0 = DateTime.Now;
                            System.Windows.Forms.Timer tm = new System.Windows.Forms.Timer();
                            tm.Interval = 700;
                            tm.Tick += delegate
                            {
                                if ((DateTime.Now - t0).TotalMilliseconds < 1100) return;
                                tm.Stop();
                                try
                                {
                                    dlg.TopMost = true;
                                    dlg.Activate();
                                    Application.DoEvents();
                                    Thread.Sleep(300);
                                    SaveShot(dlg, shotPath);

                                    Log.Write("截图已保存 " + shotPath);
                                }
                                catch (Exception ex)
                                {
                                    try { File.WriteAllText(shotPath + ".err.txt", ex.ToString()); } catch { }
                                }
                                dlg.Close();
                            };
                            tm.Start();
                        };
                        Application.Run(dlg);
                        Environment.Exit(0);
                        return;
                    }

                    // 只渲染「不走代理的域名」对话框：--screenshot <png> direct
                    if (args.Length >= 3 && args[2] == "direct")
                    {
                        string shotPath = args[1];
                        DirectDomainsForm dlg = new DirectDomainsForm(null);
                        dlg.SetTextForShot("# 我的直连域名\r\nexample.com\r\n*.cdn.example.com\r\n=hq.example.com\r\nkeyword\r\n1.2.3.4/24\r\n");
                        dlg.SetStatusForShot("已保存并应用，连接不会中断。", true);
                        dlg.Shown += delegate
                        {
                            DateTime t0 = DateTime.Now;
                            System.Windows.Forms.Timer tm = new System.Windows.Forms.Timer();
                            tm.Interval = 700;
                            tm.Tick += delegate
                            {
                                if ((DateTime.Now - t0).TotalMilliseconds < 1100) return;
                                tm.Stop();
                                try
                                {
                                    dlg.TopMost = true;
                                    dlg.Activate();
                                    dlg.ActiveControl = null;   // 截图时不要全选文本
                                    Application.DoEvents();
                                    Thread.Sleep(300);
                                    SaveShot(dlg, shotPath);
                                    Log.Write("截图已保存 " + shotPath);
                                }
                                catch (Exception ex)
                                {
                                    try { File.WriteAllText(shotPath + ".err.txt", ex.ToString()); } catch { }
                                }
                                dlg.Close();
                            };
                            tm.Start();
                        };
                        Application.Run(dlg);
                        Environment.Exit(0);
                        return;
                    }
                    // 只渲染「关于」对话框：--screenshot <png> about
                    if (args.Length >= 3 && args[2] == "about")
                    {
                        string shotPath = args[1];
                        AboutForm dlg = new AboutForm();
                        dlg.Shown += delegate
                        {
                            DateTime t0 = DateTime.Now;
                            System.Windows.Forms.Timer tm = new System.Windows.Forms.Timer();
                            tm.Interval = 700;
                            tm.Tick += delegate
                            {
                                if ((DateTime.Now - t0).TotalMilliseconds < 1100) return;
                                tm.Stop();
                                try
                                {
                                    dlg.TopMost = true;
                                    dlg.Activate();
                                    dlg.ActiveControl = null;
                                    Application.DoEvents();
                                    Thread.Sleep(300);
                                    SaveShot(dlg, shotPath);
                                    Log.Write("截图已保存 " + shotPath);
                                }
                                catch (Exception ex)
                                {
                                    try { File.WriteAllText(shotPath + ".err.txt", ex.ToString()); } catch { }
                                }
                                dlg.Close();
                            };
                            tm.Start();
                        };
                        Application.Run(dlg);
                        Environment.Exit(0);
                        return;
                    }

                    // 只渲染「导入订阅」对话框：--screenshot <png> import
                    if (args.Length >= 3 && args[2] == "import")
                    {
                        string shotPath = args[1];
                        ImportForm dlg = new ImportForm(null);
                        dlg.SetStatusForShot(
                            "服务商拒绝了这次请求（HTTP 403），通常是没登录或本机 IP 不在白名单。\r\n" +
                            "先点「启动代理」再导入；如果还没法启动（比如全新订阅），\r\n" +
                            "用上面的「用浏览器打开」下载后点「导入最新下载」。", false);
                        dlg.Shown += delegate
                        {
                            DateTime t0 = DateTime.Now;
                            System.Windows.Forms.Timer tm = new System.Windows.Forms.Timer();
                            tm.Interval = 700;
                            tm.Tick += delegate
                            {
                                if ((DateTime.Now - t0).TotalMilliseconds < 1100) return;
                                tm.Stop();
                                try
                                {
                                    dlg.TopMost = true;
                                    dlg.Activate();
                                    Application.DoEvents();
                                    Thread.Sleep(300);
                                    SaveShot(dlg, shotPath);

                                    Log.Write("截图已保存 " + shotPath);
                                }
                                catch (Exception ex)
                                {
                                    try { File.WriteAllText(shotPath + ".err.txt", ex.ToString()); } catch { }
                                }
                                dlg.Close();
                            };
                            tm.Start();
                        };
                        Application.Run(dlg);
                        Environment.Exit(0);
                        return;
                    }

                    string outPath = args[1];
                    bool withDelayTest = args.Length >= 3 && args[2] == "test";
                    bool stoppedOnly = args.Length >= 3 && args[2] == "stopped";
                    KitContext shot = new KitContext(false, true, !stoppedOnly);
                    shot.Form.Shown += delegate
                    {
                        DateTime started = DateTime.Now;

                        if (withDelayTest)
                        {
                            System.Windows.Forms.Timer t0 = new System.Windows.Forms.Timer();
                            t0.Interval = 2500;
                            t0.Tick += delegate
                            {
                                t0.Stop();
                                try { shot.Form.StartDelayTest(); } catch { }
                            };
                            t0.Start();
                        }

                        System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                        t.Interval = 1500;
                        t.Tick += delegate
                        {
                            double elapsed = (DateTime.Now - started).TotalSeconds;
                            if (elapsed < 4) return;
                            if (withDelayTest && elapsed < 75)
                            {
                                if (shot.Form.IsTesting) return;
                                if (shot.Form.DelayCount == 0 && shot.Form.NodeCount > 0) return;
                            }
                            t.Stop();
                            try
                            {
                                shot.Form.TopMost = true;
                                shot.Form.Activate();
                                Application.DoEvents();
                                Thread.Sleep(500);
                                SaveShot(shot.Form, outPath);

                                Log.Write("截图已保存 " + outPath);
                            }
                            catch (Exception ex)
                            {
                                try { File.WriteAllText(outPath + ".err.txt", ex.ToString()); } catch { }
                            }
                            shot.ExitApp();
                        };
                        t.Start();
                    };
                    Application.Run(shot);
                    return;
                }

                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = Application.ExecutablePath,
                        Arguments = "--watch " + Process.GetCurrentProcess().Id,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                }
                catch (Exception ex) { Log.Write("看门狗启动失败：" + ex.Message); }

                Application.Run(new KitContext(startMinimized, false, Settings.GetInt("StartProxyOnLaunch", 0) == 1));
            }
        }
    }
}