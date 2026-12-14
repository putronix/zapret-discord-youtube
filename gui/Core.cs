// Логика работы с zapret: стратегии, служба, фильтры, тесты, диагностика.
// Совместима с service.bat: использует те же файлы, ту же службу и тот же ключ реестра.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ZapretGui
{
    public class ZapretException : Exception
    {
        public ZapretException(string message) : base(message) { }
    }

    public class ZapretState
    {
        public bool Running;            // winws2.exe запущен
        public bool ServiceInstalled;   // установлена служба zapret
        public string ServiceStrategy;  // стратегия, с которой установлена служба
    }

    public class GameFilter
    {
        public string Mode, Tcp, Udp;   // Mode: disabled, all, tcp, udp
    }

    public class ServiceSettings
    {
        public GameFilter Game;
        public List<string> YoutubeModes;
        public string YoutubeMode;
    }

    public class TestTarget
    {
        public string Name;
        public string Url;
    }

    public class TestResult
    {
        public string Name { get; set; }
        public bool IsBaseline { get; set; }
        public string Discord { get; set; }
        public string YouTube { get; set; }
        public string Other { get; set; }
        public string Total { get; set; }
        public int Ok { get; set; }
        public int Count { get; set; }
        public double AvgTime { get; set; }
        public bool CanSelect { get { return !IsBaseline && Ok > 0; } }
    }

    public enum CheckLevel { Ok, Warning, Error }

    public class CheckItem
    {
        public CheckLevel Level { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
    }

    public class Zapret
    {
        public const string ServiceName = "zapret";
        const string StrategyValue = "zapret-discord-youtube";
        const string Placeholder = "domain.example.abc";
        const string NoneIp = "203.0.113.113/32";
        const string RepoRaw = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/.service/";
        public const string ReleaseUrl = "https://github.com/Flowseal/zapret-discord-youtube/releases/latest";
        static readonly string[] ConflictNames = { "GoodbyeDPI", "discordfix_zapret", "winws1", "winws2" };
        static readonly Encoding Utf8 = new UTF8Encoding(false);

        public readonly string Root, Bin, Lists, Utils;
        readonly object gate = new object();
        Process own;

        public Zapret(string root)
        {
            Root = root.TrimEnd('\\') + "\\";
            Bin = Root + "bin\\";
            Lists = Root + "lists\\";
            Utils = Root + "utils\\";
        }

        public bool IsValid { get { return File.Exists(WinwsPath) && File.Exists(Root + "service.bat") && Directory.Exists(Lists); } }
        string WinwsPath { get { return Bin + "winws2.exe"; } }

        /// Обход запущен как обычный процесс именно этим приложением.
        public bool OwnsProcess
        {
            get
            {
                Process p = own;
                try { return p != null && !p.HasExited; }
                catch (InvalidOperationException) { return false; }
            }
        }

        // ---------- Стратегии ----------

        public List<string> Strategies()
        {
            return Directory.GetFiles(Root, "*.bat")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(n => !n.StartsWith("service", StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => Regex.Replace(n, @"\d+", m => m.Value.PadLeft(8, '0')), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// Достаёт аргументы winws2.exe из .bat стратегии и подставляет переменные.
        public string BuildArgs(string strategy)
        {
            string path = Root + strategy + ".bat";
            if (!File.Exists(path)) throw new ZapretException("Стратегия «" + strategy + "» не найдена.");

            var sb = new StringBuilder();
            bool capture = false;
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (!capture)
                {
                    const string marker = "winws2.exe\"";
                    int i = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (i < 0 || !line.StartsWith("start ", StringComparison.OrdinalIgnoreCase)) continue;
                    capture = true;
                    line = line.Substring(i + marker.Length);
                }
                // Пустые строки внутри команды только разделяют профили
                else if (line.Length == 0) continue;
                bool more = line.EndsWith("^");
                if (more) line = line.Substring(0, line.Length - 1);
                sb.Append(line.Trim()).Append(' ');
                if (!more) break;
            }
            if (!capture) throw new ZapretException("В «" + strategy + ".bat» нет запуска winws2.exe.");

            var vars = ServiceVars();
            vars["BIN"] = Bin;
            vars["LISTS"] = Lists;
            vars["LUA"] = Root + "lua\\";
            string args = Unescape(sb.ToString().Trim()).Replace("%~dp0", Root);
            return Regex.Replace(args, @"%(\w+)%", m =>
            {
                string v;
                return vars.TryGetValue(m.Groups[1].Value, out v) ? v : "";   // как в cmd: нет переменной, нет текста
            }).Trim();
        }

        /// Переменные, которые service.bat готовит для стратегий: порты игр, профиль YouTube WS и другие.
        Dictionary<string, string> ServiceVars()
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/d /c \"call .\\service.bat load_game_filter & call .\\service.bat load_youtube_ws & set\"")
            { WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                foreach (string line in o.Split('\n'))
                {
                    int i = line.IndexOf('=');
                    if (i > 0) vars[line.Substring(0, i)] = line.Substring(i + 1).TrimEnd('\r');
                }
            }
            if (!vars.ContainsKey("GameFilterTCP")) throw new ZapretException("Не удалось прочитать настройки из service.bat.");
            return vars;
        }

        // cmd убирает ^ вне кавычек: ^! превращается в !
        static string Unescape(string s)
        {
            var sb = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '"') quoted = !quoted;
                if (s[i] == '^' && !quoted && i + 1 < s.Length) i++;
                sb.Append(s[i]);
            }
            return sb.ToString();
        }

        string SettingsFile { get { return Utils + "gui.strategy"; } }

        public string SelectedStrategy
        {
            get
            {
                var all = Strategies();
                string s = State().ServiceStrategy;
                if (s != null && all.Contains(s)) return s;
                if (File.Exists(SettingsFile))
                {
                    s = File.ReadAllText(SettingsFile).Trim();
                    if (all.Contains(s)) return s;
                }
                return all.Contains("general") ? "general" : all.FirstOrDefault();
            }
            set { File.WriteAllText(SettingsFile, value, Utf8); }
        }

        // ---------- Запуск и остановка ----------

        // winws.exe остаётся от версий до 2.0.0
        static List<Process> WinwsProcesses()
        {
            return Process.GetProcessesByName("winws2").Concat(Process.GetProcessesByName("winws")).ToList();
        }

        static bool WinwsAlive()
        {
            List<Process> list = WinwsProcesses();
            foreach (var p in list) p.Dispose();
            return list.Count > 0;
        }

        static bool ServiceExists(string name)
        {
            try
            {
                using (var sc = new ServiceController(name)) { var s = sc.Status; }
                return true;
            }
            catch (InvalidOperationException) { return false; }
        }

        public ZapretState State()
        {
            var st = new ZapretState { Running = WinwsAlive(), ServiceInstalled = ServiceExists(ServiceName) };
            if (st.ServiceInstalled)
                using (var k = Registry.LocalMachine.OpenSubKey(@"System\CurrentControlSet\Services\" + ServiceName))
                    if (k != null) st.ServiceStrategy = k.GetValue(StrategyValue) as string;
            return st;
        }

        public void Start(string strategy)
        {
            lock (gate)
            {
                if (ServiceExists(ServiceName)) InstallService(strategy, true);
                else StartProcess(strategy);
            }
        }

        public void Stop()
        {
            lock (gate)
            {
                StopService(ServiceName);
                foreach (var p in WinwsProcesses())
                    using (p)
                    {
                        try { p.Kill(); p.WaitForExit(5000); }
                        catch (InvalidOperationException) { }
                        catch (Win32Exception e) { throw new ZapretException("Не удалось остановить winws2.exe: " + e.Message); }
                    }
                own = null;
            }
        }

        /// Полностью выключает обход: останавливает winws и выгружает драйвер, чтобы папку можно было удалить или обновить.
        public void TurnOff()
        {
            lock (gate)
            {
                Stop();
                foreach (string s in new[] { "WinDivert", "WinDivert14" })
                {
                    string image;
                    using (var k = Registry.LocalMachine.OpenSubKey(@"System\CurrentControlSet\Services\" + s))
                        image = k == null ? null : k.GetValue("ImagePath") as string;
                    // Чужой драйвер (другого обхода или VPN) не трогаем
                    if (image == null || image.IndexOf(Bin, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    StopService(s);
                    DeleteService(s);
                }
            }
        }

        /// Применяет новую стратегию или настройки, не меняя того, включён ли обход.
        public void Apply(string strategy)
        {
            lock (gate)
            {
                ZapretState st = State();
                if (st.ServiceInstalled) InstallService(strategy, st.Running);
                else if (st.Running) StartProcess(strategy);
            }
        }

        public void SetAutostart(bool enabled, string strategy)
        {
            lock (gate)
            {
                bool running = WinwsAlive();
                if (enabled) InstallService(strategy, running);
                else
                {
                    RemoveService();
                    if (running) StartProcess(strategy);
                }
            }
        }

        // Изредка Windows не успевает инициализировать cygwin1.dll, и winws2 падает до начала работы.
        // Повторный запуск в таком случае помогает.
        const int DllInitFailed = unchecked((int)0xC0000142);
        const int StartAttempts = 3;

        void StartProcess(string strategy, int attempt = 1)
        {
            string args = BuildArgs(strategy);
            Stop();
            EnsureUserLists();
            EnableTcpTimestamps();

            var output = new StringBuilder();
            var p = new Process();
            p.StartInfo = new ProcessStartInfo(WinwsPath, args)
            {
                WorkingDirectory = Bin,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            DataReceivedEventHandler collect = (s, e) =>
            {
                if (e.Data == null) return;
                lock (output) { if (output.Length < 20000) output.AppendLine(e.Data); }
            };
            p.OutputDataReceived += collect;
            p.ErrorDataReceived += collect;
            try { p.Start(); }
            catch (Win32Exception e)
            {
                throw new ZapretException("Не удалось запустить winws2.exe: " + e.Message + ". Проверьте, не удалил ли его антивирус.");
            }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (p.WaitForExit(1000))
            {
                p.WaitForExit();
                if (p.ExitCode == DllInitFailed && attempt < StartAttempts)
                {
                    StartProcess(strategy, attempt + 1);
                    return;
                }
                string text;
                lock (output) text = LastLines(output.ToString(), 3);
                throw new ZapretException("winws2.exe сразу завершился (код " + p.ExitCode + "). " + text);
            }
            own = p;
        }

        static string LastLines(string s, int n)
        {
            var lines = s.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            return string.Join(" ", lines.Skip(Math.Max(0, lines.Count - n)));
        }

        // ---------- Служба Windows ----------

        void InstallService(string strategy, bool startNow)
        {
            string image = "\"" + WinwsPath + "\" --chdir " + BuildArgs(strategy);
            Stop();
            DeleteService(ServiceName);
            EnsureUserLists();
            EnableTcpTimestamps();

            IntPtr scm = Native.OpenSCManager(null, null, Native.SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) throw new ZapretException("Нет доступа к службам Windows: " + LastError());
            try
            {
                IntPtr svc = IntPtr.Zero;
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    svc = Native.CreateService(scm, ServiceName, ServiceName, Native.SERVICE_ALL_ACCESS,
                        Native.SERVICE_WIN32_OWN_PROCESS, Native.SERVICE_AUTO_START, Native.SERVICE_ERROR_NORMAL,
                        image, null, IntPtr.Zero, null, null, null);
                    if (svc != IntPtr.Zero || Marshal.GetLastWin32Error() != Native.ERROR_SERVICE_MARKED_FOR_DELETE) break;
                    Thread.Sleep(300);
                }
                if (svc == IntPtr.Zero)
                    throw new ZapretException("Не удалось создать службу: " + LastError() + ". Закройте окно «Службы», если оно открыто.");
                try
                {
                    var d = new Native.SERVICE_DESCRIPTION { lpDescription = "Zapret DPI bypass software" };
                    Native.ChangeServiceConfig2(svc, 1, ref d);
                }
                finally { Native.CloseServiceHandle(svc); }
            }
            finally { Native.CloseServiceHandle(scm); }

            using (var k = Registry.LocalMachine.OpenSubKey(@"System\CurrentControlSet\Services\" + ServiceName, true))
                if (k != null) k.SetValue(StrategyValue, strategy);

            if (startNow) StartInstalledService();
        }

        void StartInstalledService()
        {
            for (int attempt = 1; ; attempt++)
            {
                try { TryStartService(); return; }
                catch (ZapretException)
                {
                    if (attempt == StartAttempts) throw;
                    StopService(ServiceName);
                    Thread.Sleep(500);
                }
            }
        }

        void TryStartService()
        {
            try
            {
                using (var sc = new ServiceController(ServiceName))
                {
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                }
            }
            catch (InvalidOperationException e)
            {
                throw new ZapretException("Служба не запустилась: " + (e.InnerException ?? e).Message);
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                throw new ZapretException("Служба не запустилась за 10 секунд.");
            }
            Thread.Sleep(700);
            if (!WinwsAlive()) throw new ZapretException("Служба запустилась, но winws2.exe сразу завершился. Попробуйте другую стратегию.");
        }

        void RemoveService()
        {
            Stop();
            DeleteService(ServiceName);
            foreach (string s in new[] { "WinDivert", "WinDivert14" }) { StopService(s); DeleteService(s); }
        }

        static void StopService(string name)
        {
            try
            {
                using (var sc = new ServiceController(name))
                {
                    if (sc.Status == ServiceControllerStatus.Stopped) return;
                    if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(8));
                }
            }
            catch (InvalidOperationException) { }                  // нет службы или она уже остановлена
            catch (System.ServiceProcess.TimeoutException) { }     // процесс будет завершён принудительно
        }

        static void DeleteService(string name)
        {
            IntPtr scm = Native.OpenSCManager(null, null, Native.SC_MANAGER_ALL_ACCESS);
            if (scm == IntPtr.Zero) return;
            IntPtr svc = Native.OpenService(scm, name, Native.SERVICE_ALL_ACCESS);
            if (svc != IntPtr.Zero)
            {
                Native.DeleteService(svc);
                Native.CloseServiceHandle(svc);
            }
            Native.CloseServiceHandle(scm);
        }

        static string LastError() { return new Win32Exception(Marshal.GetLastWin32Error()).Message; }

        // ---------- Фильтры и настройки ----------

        string GameFile { get { return Utils + "game_filter.enabled"; } }

        /// Настройки, которые хранит service.bat. Читаются за один его запуск.
        public ServiceSettings Settings()
        {
            var v = ServiceVars();
            string n;
            int count = v.TryGetValue("YoutubeWSModeCount", out n) ? int.Parse(n) : 0;
            return new ServiceSettings
            {
                Game = new GameFilter { Mode = v["GameFilterMode"].ToLowerInvariant(), Tcp = v["GameFilterTCPRange"], Udp = v["GameFilterUDPRange"] },
                YoutubeModes = Enumerable.Range(1, count).Select(i => v["YoutubeWSMode" + i]).ToList(),
                YoutubeMode = count > 0 ? v["YoutubeWSMode"] : null
            };
        }

        public GameFilter Game
        {
            set
            {
                File.WriteAllText(GameFile, "mode=" + value.Mode + "\r\ntcp=" + CheckPorts(value.Tcp) + "\r\nudp=" + CheckPorts(value.Udp) + "\r\n", Utf8);
            }
        }

        static string CheckPorts(string text)
        {
            string s = (text ?? "").Replace(" ", "");
            foreach (string part in s.Split(','))
            {
                Match m = Regex.Match(part, @"^([1-9]\d{0,4})(-([1-9]\d{0,4}))?$");
                int a = m.Success ? int.Parse(m.Groups[1].Value) : 0;
                int b = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : a;
                if (!m.Success || a > b || b > 65535)
                    throw new ZapretException("Неверные порты: «" + text + "». Пример: 1024-1934,1936-65535.");
            }
            return s;
        }

        public string YoutubeMode { set { File.WriteAllText(Utils + "youtube_ws.enabled", "mode=" + value + "\r\n", Utf8); } }

        string IpsetFile { get { return Lists + "ipset-all.txt"; } }
        string IpsetBackup { get { return IpsetFile + ".backup"; } }

        /// none, loaded, any
        public string IpsetMode
        {
            get
            {
                if (!File.Exists(IpsetFile)) return "any";
                string text = File.ReadAllText(IpsetFile);
                if (string.IsNullOrWhiteSpace(text)) return "any";
                return text.Contains(NoneIp) ? "none" : "loaded";
            }
            set
            {
                string current = IpsetMode;
                if (value == current) return;
                if (value == "loaded")
                {
                    if (!File.Exists(IpsetBackup)) UpdateIpset();
                    File.Copy(IpsetBackup, IpsetFile, true);
                    return;
                }
                if (current == "loaded") File.Copy(IpsetFile, IpsetBackup, true);
                File.WriteAllText(IpsetFile, value == "none" ? NoneIp + "\r\n" : "", Utf8);
            }
        }

        /// Скачивает свежий список IP. Режим фильтра не меняется. Возвращает число записей.
        public int UpdateIpset()
        {
            string text = Download(RepoRaw + "ipset-service.txt");
            var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            if (lines.Count < 10 || !lines.Take(50).All(l => Regex.IsMatch(l, @"^[0-9a-fA-F:.]+(/\d+)?$")))
                throw new ZapretException("Скачанный список IP повреждён, старый оставлен без изменений.");
            string body = string.Join("\r\n", lines) + "\r\n";
            bool loaded = IpsetMode == "loaded";
            File.WriteAllText(IpsetBackup, body, Utf8);
            if (loaded) File.WriteAllText(IpsetFile, body, Utf8);
            return lines.Count;
        }

        string UpdatesFile { get { return Utils + "check_updates.enabled"; } }

        public bool CheckUpdates
        {
            get { return File.Exists(UpdatesFile); }
            set
            {
                if (value) File.WriteAllText(UpdatesFile, "ENABLED\r\n", Utf8);
                else File.Delete(UpdatesFile);
            }
        }

        public string LocalVersion
        {
            get
            {
                string f = Root + "service.bat";
                if (!File.Exists(f)) return "?";
                Match m = Regex.Match(File.ReadAllText(f), "LOCAL_VERSION=([^\"\\r\\n]+)");
                return m.Success ? m.Groups[1].Value : "?";
            }
        }

        public string LatestVersion()
        {
            string v = Download(RepoRaw + "version.txt").Trim();
            if (!Regex.IsMatch(v, @"^[\w.\-]{1,20}$")) throw new ZapretException("Не удалось определить последнюю версию.");
            return v;
        }

        static string Download(string url)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 10000;
                req.ReadWriteTimeout = 15000;
                req.UserAgent = "zapret-gui";
                req.Headers["Cache-Control"] = "no-cache";
                using (var resp = req.GetResponse())
                using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return r.ReadToEnd();
            }
            catch (WebException e) { throw new ZapretException("Нет связи с GitHub: " + e.Message); }
            catch (IOException e) { throw new ZapretException("Загрузка с GitHub прервалась: " + e.Message); }
        }

        /// Возвращает null, если hosts актуален, иначе путь к файлу со свежими записями.
        public string CheckHosts()
        {
            string fresh = Download(RepoRaw + "hosts");
            var lines = fresh.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            if (lines.Count == 0) throw new ZapretException("Скачанный файл hosts пуст.");
            string current = File.Exists(HostsFile) ? File.ReadAllText(HostsFile) : "";
            if (current.Contains(lines[0]) && current.Contains(lines[lines.Count - 1])) return null;
            string temp = Path.Combine(Path.GetTempPath(), "zapret_hosts.txt");
            File.WriteAllText(temp, string.Join("\r\n", lines) + "\r\n", Utf8);
            return temp;
        }

        public static string HostsFile
        {
            get { return Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts"); }
        }

        // ---------- Фейки ----------

        public List<string> Fakes()
        {
            return Directory.GetFiles(Bin, "*.bin").Select(Path.GetFileNameWithoutExtension)
                .Where(n => !n.StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n).ToList();
        }

        /// kind: DISCORD или GAME
        public string ActiveFake(string kind)
        {
            string f = Bin + "ACTIVE_" + kind + "_UDP.bin";
            if (!File.Exists(f)) return null;
            string h = Hash(f);
            return Fakes().FirstOrDefault(n => Hash(Bin + n + ".bin") == h);
        }

        public void SetActiveFake(string kind, string name)
        {
            File.Copy(Bin + name + ".bin", Bin + "ACTIVE_" + kind + "_UDP.bin", true);
        }

        static string Hash(string file)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(file)));
        }

        // ---------- Пользовательские списки ----------

        static readonly Dictionary<string, string> UserListDefaults = new Dictionary<string, string>
        {
            { "list-general-user.txt", "# Never leave this file empty\r\ndomain.example.abc\r\n" },
            { "list-exclude-user.txt", "domain.example.abc\r\n" },
            { "ipset-exclude-user.txt", NoneIp + "\r\n" }
        };

        public void EnsureUserLists()
        {
            foreach (var p in UserListDefaults)
                if (!File.Exists(Lists + p.Key)) File.WriteAllText(Lists + p.Key, p.Value, Utf8);
        }

        public string ReadUserList(string file)
        {
            EnsureUserLists();
            return File.ReadAllText(Lists + file, Encoding.UTF8).TrimEnd();
        }

        /// Записи списка без комментариев и служебной заглушки.
        public static List<string> Entries(string text)
        {
            return text.Split('\n').Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith("#") && l != Placeholder && l != NoneIp).ToList();
        }

        /// Приводит ссылку к домену или проверяет IP-адрес, в зависимости от списка.
        public static string Normalize(string file, string raw)
        {
            string l = raw.Trim();
            if (file.StartsWith("list-"))
            {
                l = Regex.Replace(l, @"^[a-z][a-z0-9+.\-]*://", "", RegexOptions.IgnoreCase);
                l = Regex.Replace(l, @"[/?#:].*$", "").ToLowerInvariant();
                if (l.StartsWith("www.")) l = l.Substring(4);
                if (l.StartsWith("*.")) l = l.Substring(2);
                if (!Regex.IsMatch(l, @"^\^?[\w\-]+(\.[\w\-]+)*\.?$"))
                    throw new ZapretException("Не похоже на адрес сайта: «" + raw.Trim() + "».");
                return l;
            }
            string[] parts = l.Split('/');
            IPAddress ip;
            int bits = 0;
            bool ok = parts.Length <= 2 && IPAddress.TryParse(parts[0], out ip)
                && (ip.ToString().Contains(":") || parts[0].Split('.').Length == 4)
                && (parts.Length == 1 || (int.TryParse(parts[1], out bits) && bits >= 0 && bits <= (parts[0].Contains(":") ? 128 : 32)));
            if (!ok) throw new ZapretException("Не похоже на IP-адрес или подсеть: «" + raw.Trim() + "».");
            return l;
        }

        /// Сохраняет список: одна запись в строке, без повторов. Возвращает сохранённый текст.
        public string SaveUserList(string file, string text)
        {
            var result = new List<string>();
            var seen = new HashSet<string>();
            foreach (string raw in text.Split('\n'))
            {
                string l = raw.Trim();
                if (l.Length == 0) continue;
                if (!l.StartsWith("#"))
                {
                    l = Normalize(file, l);
                    if (!seen.Add(l)) continue;
                }
                result.Add(l);
            }
            // Пустой список winws понимает как «все адреса», поэтому пишем заглушку.
            if (seen.Count == 0) result.Add(file.StartsWith("list-") ? Placeholder : NoneIp);
            string body = string.Join("\r\n", result);
            File.WriteAllText(Lists + file, body + "\r\n", Utf8);
            return body;
        }

        // ---------- Подбор стратегии ----------

        public List<TestTarget> Targets()
        {
            var list = new List<TestTarget>();
            string f = Utils + "targets.txt";
            if (File.Exists(f))
                foreach (string line in File.ReadAllLines(f))
                {
                    Match m = Regex.Match(line, "^\\s*(\\w+)\\s*=\\s*\"(https?://[^\"\\s]+)\"");
                    if (m.Success) list.Add(new TestTarget { Name = m.Groups[1].Value, Url = m.Groups[2].Value });
                }
            if (list.Count == 0)
            {
                list.Add(new TestTarget { Name = "DiscordMain", Url = "https://discord.com" });
                list.Add(new TestTarget { Name = "YouTubeWeb", Url = "https://www.youtube.com" });
            }
            return list;
        }

        /// Прогоняет все стратегии. По завершении возвращает обход в исходное состояние.
        public void RunTests(CancellationToken ct, Action<int, int, string> progress, Action<TestResult> done)
        {
            if (!File.Exists(CurlPath)) throw new ZapretException("Для проверки нужен curl.exe, он есть в Windows 10 версии 1803 и новее.");
            lock (gate)
            {
                ZapretState before = State();
                string selected = SelectedStrategy;
                var targets = Targets();
                var names = Strategies();
                try
                {
                    Stop();
                    progress(0, names.Count + 1, "без обхода");
                    done(Measure("Без обхода", true, targets, ct));
                    for (int i = 0; i < names.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        progress(i + 1, names.Count + 1, names[i]);
                        TestResult r;
                        try
                        {
                            StartProcess(names[i]);
                            r = Measure(names[i], false, targets, ct);
                        }
                        catch (ZapretException)
                        {
                            r = new TestResult { Name = names[i], Total = "не запустилась", Discord = "–", YouTube = "–", Other = "–" };
                        }
                        done(r);
                    }
                }
                finally
                {
                    Stop();
                    if (before.Running)
                    {
                        if (before.ServiceInstalled) StartInstalledService();
                        else StartProcess(selected);
                    }
                }
            }
        }

        static string CurlPath { get { return Path.Combine(Environment.SystemDirectory, "curl.exe"); } }

        TestResult Measure(string name, bool baseline, List<TestTarget> targets, CancellationToken ct)
        {
            string[] tls = { "--tlsv1.2 --tls-max 1.2", "--tlsv1.3" };
            var jobs = targets.SelectMany(t => tls.Select(v => new { t, v })).Select(x => new
            {
                x.t.Name,
                Task = Task.Factory.StartNew(() => Curl(x.t.Url, x.v, ct), TaskCreationOptions.LongRunning)
            }).ToList();
            Task.WaitAll(jobs.Select(j => (Task)j.Task).ToArray());
            ct.ThrowIfCancellationRequested();

            Func<Func<string, bool>, string> part = filter =>
            {
                var g = jobs.Where(j => filter(j.Name)).ToList();
                return g.Count == 0 ? "–" : g.Count(j => j.Task.Result >= 0) + "/" + g.Count;
            };
            Func<string, bool> dis = n => n.StartsWith("Discord", StringComparison.OrdinalIgnoreCase);
            Func<string, bool> yt = n => n.StartsWith("YouTube", StringComparison.OrdinalIgnoreCase);
            var good = jobs.Where(j => j.Task.Result >= 0).Select(j => j.Task.Result).ToList();
            return new TestResult
            {
                Name = name, IsBaseline = baseline,
                Discord = part(dis), YouTube = part(yt), Other = part(n => !dis(n) && !yt(n)),
                Ok = good.Count, Count = jobs.Count, Total = good.Count + "/" + jobs.Count,
                AvgTime = good.Count > 0 ? good.Average() : 99
            };
        }

        // Время ответа в секундах или -1, если сайт не открылся
        static double Curl(string url, string tls, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return -1;
            var psi = new ProcessStartInfo(CurlPath,
                "-q -I -s -o NUL -m 4 --connect-timeout 4 --ssl-no-revoke --noproxy * -w \"%{time_total}\" " + tls + " \"" + url + "\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                double t;
                if (p.ExitCode != 0) return -1;
                return double.TryParse(o.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out t) ? t : 0;
            }
        }

        // ---------- Диагностика ----------

        static string RunCmd(string command)
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c chcp 437 >nul & " + command)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return o;
            }
        }

        static bool TcpTimestampsEnabled()
        {
            return Regex.IsMatch(RunCmd("netsh interface tcp show global"), @"timestamps[^\r\n]*enabled", RegexOptions.IgnoreCase);
        }

        static void EnableTcpTimestamps()
        {
            if (!TcpTimestampsEnabled()) RunCmd("netsh interface tcp set global timestamps=enabled");
        }

        public List<string> ConflictingServices() { return ConflictNames.Where(ServiceExists).ToList(); }

        public void RemoveConflicts()
        {
            foreach (string s in ConflictingServices()) { StopService(s); DeleteService(s); }
            if (!WinwsAlive())
                foreach (string s in new[] { "WinDivert", "WinDivert14" }) { StopService(s); DeleteService(s); }
        }

        public List<CheckItem> Diagnose()
        {
            var r = new List<CheckItem>();
            Action<CheckLevel, string, string> add = (l, t, d) => r.Add(new CheckItem { Level = l, Title = t, Detail = d });

            var running = new List<string>();
            foreach (var s in ServiceController.GetServices())
                using (s)
                    if (s.Status == ServiceControllerStatus.Running) running.Add(s.ServiceName + " " + s.DisplayName);
            Func<string, bool> has = rx => running.Any(s => Regex.IsMatch(s, rx, RegexOptions.IgnoreCase));

            if (has("^BFE ")) add(CheckLevel.Ok, "Служба базовой фильтрации", "Работает");
            else add(CheckLevel.Error, "Служба базовой фильтрации", "Служба BFE не запущена, без неё обход не работает");

            if (File.Exists(Bin + "WinDivert64.sys")) add(CheckLevel.Ok, "Драйвер WinDivert", "Файл на месте");
            else add(CheckLevel.Error, "Драйвер WinDivert", "Нет WinDivert64.sys, возможно, его удалил антивирус");

            var conflicts = ConflictingServices();
            if (conflicts.Count == 0) add(CheckLevel.Ok, "Другие обходы", "Не найдены");
            else add(CheckLevel.Error, "Другие обходы", "Конфликтуют с zapret: " + string.Join(", ", conflicts));

            Process[] adguard = Process.GetProcessesByName("AdguardSvc");
            foreach (var p in adguard) p.Dispose();
            var bad = new List<string>();
            if (adguard.Length > 0) bad.Add("AdGuard");
            if (has("Killer")) bad.Add("Killer");
            if (has("Intel.*Connectivity.*Network")) bad.Add("Intel Connectivity Network Service");
            if (has("TracSrvWrapper|EPWD")) bad.Add("Check Point");
            if (has("SmartByte")) bad.Add("SmartByte");
            if (bad.Count == 0) add(CheckLevel.Ok, "Несовместимые программы", "Не найдены");
            else add(CheckLevel.Error, "Несовместимые программы", "Мешают работе: " + string.Join(", ", bad));

            var vpn = running.Where(s => Regex.IsMatch(s, "VPN|HappService", RegexOptions.IgnoreCase)).Select(s => s.Split(' ')[0]).ToList();
            if (vpn.Count == 0) add(CheckLevel.Ok, "VPN", "Активных служб нет");
            else add(CheckLevel.Warning, "VPN", "Выключите VPN, если обход не работает: " + string.Join(", ", vpn));

            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
            {
                object on = k == null ? null : k.GetValue("ProxyEnable");
                if (on is int && (int)on != 0) add(CheckLevel.Warning, "Системный прокси", "Включён: " + k.GetValue("ProxyServer"));
                else add(CheckLevel.Ok, "Системный прокси", "Выключен");
            }

            if (DohConfigured()) add(CheckLevel.Ok, "Защищённый DNS", "Настроен в Windows");
            else add(CheckLevel.Warning, "Защищённый DNS", "В Windows не настроен. Включите его в параметрах сети или в браузере");

            if (TcpTimestampsEnabled()) add(CheckLevel.Ok, "Метки времени TCP", "Включены");
            else add(CheckLevel.Warning, "Метки времени TCP", "Выключены, включатся при запуске обхода");

            string oneDrive = Environment.GetEnvironmentVariable("OneDrive");
            if (!string.IsNullOrEmpty(oneDrive) && Root.StartsWith(oneDrive.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                add(CheckLevel.Error, "Папка программы", "Лежит в OneDrive, перенесите её, например, в C:\\zapret");
            else if (Regex.IsMatch(Root, "[а-яА-ЯёЁ]"))
                add(CheckLevel.Warning, "Папка программы", "В пути есть кириллица. Если обход не работает, перенесите в C:\\zapret");
            else add(CheckLevel.Ok, "Папка программы", Root);

            try
            {
                string hosts = File.Exists(HostsFile) ? File.ReadAllText(HostsFile) : "";
                if (Regex.IsMatch(hosts, @"youtube\.com|youtu\.be", RegexOptions.IgnoreCase))
                    add(CheckLevel.Warning, "Файл hosts", "Есть записи для YouTube, они могут мешать");
                else add(CheckLevel.Ok, "Файл hosts", "Записей для YouTube нет");
            }
            catch (Exception e) { add(CheckLevel.Warning, "Файл hosts", "Не удалось прочитать: " + e.Message); }

            return r.OrderByDescending(x => x.Level).ToList();
        }

        static bool DohConfigured()
        {
            using (var k = Registry.LocalMachine.OpenSubKey(@"System\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters"))
                return k != null && HasDoh(k);
        }

        static bool HasDoh(RegistryKey key)
        {
            object v = key.GetValue("DohFlags");
            if (v != null && Convert.ToInt64(v) > 0) return true;
            foreach (string n in key.GetSubKeyNames())
                using (var sub = key.OpenSubKey(n))
                    if (sub != null && HasDoh(sub)) return true;
            return false;
        }

        /// Закрывает Discord и удаляет его кэш. Возвращает число очищенных папок.
        public int ClearDiscordCache()
        {
            string[,] apps = { { "Discord", "discord" }, { "DiscordPTB", "discordptb" }, { "DiscordCanary", "discordcanary" }, { "DiscordDevelopment", "discorddevelopment" } };
            string data = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            int cleared = 0;
            bool found = false;
            for (int i = 0; i < apps.GetLength(0); i++)
            {
                string dir = Path.Combine(data, apps[i, 1]);
                if (!Directory.Exists(dir)) continue;
                found = true;
                foreach (var p in Process.GetProcessesByName(apps[i, 0]))
                    using (p)
                    {
                        try { p.Kill(); p.WaitForExit(5000); }
                        catch (InvalidOperationException) { }
                        catch (Win32Exception) { }
                    }
                foreach (string c in new[] { "Cache", "Code Cache", "GPUCache" })
                {
                    string path = Path.Combine(dir, c);
                    if (!Directory.Exists(path)) continue;
                    try { Directory.Delete(path, true); cleared++; }
                    catch (Exception e) { throw new ZapretException("Не удалось удалить " + path + ": " + e.Message); }
                }
            }
            if (!found) throw new ZapretException("Discord не найден на этом компьютере.");
            return cleared;
        }
    }

    static class Native
    {
        public const uint SC_MANAGER_ALL_ACCESS = 0xF003F, SERVICE_ALL_ACCESS = 0xF01FF;
        public const uint SERVICE_WIN32_OWN_PROCESS = 0x10, SERVICE_AUTO_START = 2, SERVICE_ERROR_NORMAL = 1;
        public const int ERROR_SERVICE_MARKED_FOR_DELETE = 1072;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SERVICE_DESCRIPTION { public string lpDescription; }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenSCManager(string machine, string db, uint access);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateService(IntPtr scm, string name, string display, uint access, uint type, uint start,
            uint error, string path, string group, IntPtr tag, string deps, string user, string password);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenService(IntPtr scm, string name, uint access);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool DeleteService(IntPtr svc);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool ChangeServiceConfig2(IntPtr svc, int level, ref SERVICE_DESCRIPTION info);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool CloseServiceHandle(IntPtr h);
        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    }
}
