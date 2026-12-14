// Иконки сайтов. Загружаются с самих сайтов, без сторонних сервисов, и хранятся в utils\icons.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ZapretGui
{
    /// Строка визуального списка
    public class SiteItem : INotifyPropertyChanged
    {
        static readonly string[] Palette = { "#5B7FBF", "#8A68B8", "#B8658A", "#B87A4B", "#6F8F4E", "#3F8F96" };
        ImageSource icon;

        public SiteItem(string name)
        {
            Name = name;
            string shown = name.TrimStart('^');
            Letter = shown.Length > 0 ? shown.Substring(0, 1).ToUpperInvariant() : "?";
            int sum = IconCache.BaseDomain(name).Sum(c => (int)c);
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Palette[sum % Palette.Length]));
            b.Freeze();
            Tile = b;
        }

        public string Name { get; private set; }
        public string Letter { get; private set; }
        public Brush Tile { get; private set; }
        public string DeleteLabel { get { return "Удалить " + Name; } }
        public bool HasIcon { get { return icon != null; } }
        public ImageSource Icon
        {
            get { return icon; }
            set
            {
                icon = value;
                DarkIcon = IsDark(value as BitmapSource);
                var h = PropertyChanged;
                if (h == null) return;
                h(this, new PropertyChangedEventArgs("Icon"));
                h(this, new PropertyChangedEventArgs("HasIcon"));
                h(this, new PropertyChangedEventArgs("DarkIcon"));
            }
        }
        /// Почти чёрный значок, например у GitHub: на тёмном фоне ему нужна светлая подложка.
        public bool DarkIcon { get; private set; }

        static bool IsDark(BitmapSource img)
        {
            if (img == null || img.Format != PixelFormats.Bgra32 && img.Format != PixelFormats.Bgr32) return false;
            var px = new byte[img.PixelWidth * img.PixelHeight * 4];
            img.CopyPixels(px, img.PixelWidth * 4, 0);
            double light = 0, weight = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                light += px[i + 3] * (0.11 * px[i] + 0.59 * px[i + 1] + 0.3 * px[i + 2]);
                weight += px[i + 3];
            }
            return weight > 0 && light / weight < 60;
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    public class IconCache
    {
        const int MaxBytes = 512 * 1024, Size = 48;
        static readonly string[] SecondLevel = { "co", "com", "net", "org", "gov", "edu", "ac" };
        readonly string folder;
        readonly Dictionary<string, Task<ImageSource>> tasks = new Dictionary<string, Task<ImageSource>>();
        readonly SemaphoreSlim slots = new SemaphoreSlim(16);

        public IconCache(string folder) { this.folder = folder; }

        /// api.roblox.com → roblox.com: у поддоменов общая иконка, незачем опрашивать каждый.
        public static string BaseDomain(string site)
        {
            string[] p = site.TrimStart('^').TrimEnd('.').Split('.');
            int take = p.Length > 2 && p[p.Length - 1].Length == 2 && SecondLevel.Contains(p[p.Length - 2]) ? 3 : 2;
            return string.Join(".", p.Skip(Math.Max(0, p.Length - take)));
        }

        /// Вызывать из потока интерфейса. Результат null, если иконки нет. urgent: загрузить без очереди.
        public Task<ImageSource> Get(string site, bool urgent = false)
        {
            string domain = BaseDomain(site);
            Task<ImageSource> t;
            if (!tasks.TryGetValue(domain, out t)) tasks[domain] = t = Task.Run(() => Load(domain, urgent));
            return t;
        }

        /// Позволяет повторить неудачные загрузки: сайт мог не открываться без обхода.
        public void ForgetFailures()
        {
            foreach (string d in tasks.Where(p => p.Value.IsCompleted && p.Value.Result == null).Select(p => p.Key).ToList())
                tasks.Remove(d);
        }

        async Task<ImageSource> Load(string domain, bool urgent)
        {
            string host;
            try { host = new IdnMapping().GetAscii(domain); }
            catch (ArgumentException) { return null; }
            if (!Regex.IsMatch(host, @"^[a-z0-9\-]+(\.[a-z0-9\-]+)+$", RegexOptions.IgnoreCase)) return null;

            string file = Path.Combine(folder, host + ".png");
            if (File.Exists(file))
            {
                ImageSource saved = Decode(File.ReadAllBytes(file));
                if (saved != null) return saved;
            }

            if (!urgent) await slots.WaitAsync();
            try
            {
                // Отдельный поток: ожидание сети не должно занимать общий пул
                BitmapSource img = await Task.Factory.StartNew(() => Fetch(host), TaskCreationOptions.LongRunning);
                if (img == null) return null;
                try
                {
                    Directory.CreateDirectory(folder);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(img));
                    using (var s = File.Create(file)) png.Save(s);
                }
                catch (IOException) { }                   // без кэша иконка просто загрузится ещё раз
                catch (UnauthorizedAccessException) { }
                return img;
            }
            finally { if (!urgent) slots.Release(); }
        }

        static BitmapSource Fetch(string host)
        {
            foreach (string h in new[] { host, "www." + host })
            {
                Uri final;
                bool alive;
                BitmapSource img = Decode(Download(new Uri("https://" + h + "/favicon.ico"), out final, out alive));
                if (img != null) return img;
                if (!alive) continue;                     // сервер не ответил, страницу не ждём

                byte[] html = Download(new Uri("https://" + h + "/"), out final, out alive);
                if (html == null) continue;
                foreach (Match m in Regex.Matches(Encoding.UTF8.GetString(html), @"<link\b[^>]*>", RegexOptions.IgnoreCase).Cast<Match>().Take(60))
                {
                    if (!Regex.IsMatch(m.Value, @"\brel\s*=\s*[""']?[^""'>]*icon", RegexOptions.IgnoreCase)) continue;
                    Match href = Regex.Match(m.Value, @"\bhref\s*=\s*(?:""([^""]+)""|'([^']+)'|([^\s>]+))", RegexOptions.IgnoreCase);
                    Uri u;
                    string link = WebUtility.HtmlDecode(href.Groups[1].Value + href.Groups[2].Value + href.Groups[3].Value);
                    if (!href.Success || !Uri.TryCreate(final, link, out u) || u.Scheme != "https" || u.AbsolutePath.EndsWith(".svg")) continue;
                    Uri ignored;
                    img = Decode(Download(u, out ignored, out alive));
                    if (img != null) return img;
                }
            }
            return null;
        }

        static byte[] Download(Uri url, out Uri final, out bool alive)
        {
            final = url;
            alive = true;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 4000;
                req.ReadWriteTimeout = 4000;
                req.MaximumAutomaticRedirections = 5;
                req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var s = resp.GetResponseStream())
                using (var ms = new MemoryStream())
                {
                    final = resp.ResponseUri;
                    var buf = new byte[16384];
                    int n;
                    while (ms.Length < MaxBytes && (n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                    return ms.ToArray();
                }
            }
            catch (WebException e) { alive = e.Response != null; if (alive) e.Response.Close(); return null; }
            catch (IOException) { return null; }
            catch (ProtocolViolationException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        static BitmapSource Decode(byte[] data)
        {
            if (data == null || data.Length < 16) return null;
            try
            {
                using (var ms = new MemoryStream(data))
                {
                    var frames = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames
                        .Where(f => f.PixelWidth <= 1024 && f.PixelHeight <= 1024).OrderBy(f => f.PixelWidth).ToList();
                    if (frames.Count == 0) return null;
                    BitmapSource best = frames.FirstOrDefault(f => f.PixelWidth >= Size) ?? frames.Last();
                    if (best.PixelWidth > Size * 2)
                        best = new TransformedBitmap(best, new ScaleTransform((double)Size / best.PixelWidth, (double)Size / best.PixelWidth));
                    // Копия пикселей: результат не зависит от исходного файла и потока
                    var copy = new WriteableBitmap(new FormatConvertedBitmap(best, PixelFormats.Bgra32, null, 0));
                    copy.Freeze();
                    return copy;
                }
            }
            catch (Exception) { return null; }            // повреждённая картинка или не картинка вовсе
        }
    }
}
