// Окно приложения. Разметка лежит в MainWindow.xaml и встраивается в exe как ресурс.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Shapes = System.Windows.Shapes;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Zapret")]
[assembly: AssemblyProduct("Zapret")]
[assembly: AssemblyVersion("2.0.0.0")]

namespace ZapretGui
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (var mutex = new Mutex(true, "ZapretGui.Instance", out first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "ZapretGui.Show"))
            {
                if (!first) { show.Set(); return; }

                var zapret = new Zapret(AppDomain.CurrentDomain.BaseDirectory);
                if (!zapret.IsValid || zapret.Strategies().Count == 0)
                {
                    MessageBox.Show("Рядом с программой нет файлов zapret-discord-youtube 2.0.0 или новее.\n\n"
                        + "Распакуйте архив целиком и положите Zapret.exe в папку zapret-discord-youtube, рядом с service.bat.",
                        "Zapret", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var ui = new MainUi(zapret);
                app.DispatcherUnhandledException += (s, e) => { ui.ShowError(e.Exception); e.Handled = true; };
                ThreadPool.RegisterWaitForSingleObject(show, (o, t) => app.Dispatcher.BeginInvoke(new Action(ui.ShowWindow)), null, -1, false);
                ui.ShowWindow();
                app.Run();
            }
        }
    }

    class MainUi
    {
        readonly Zapret z;
        readonly Window w;
        readonly Forms.NotifyIcon tray;
        readonly Forms.ToolStripMenuItem trayToggle;
        readonly ObservableCollection<TestResult> results = new ObservableCollection<TestResult>();
        readonly ObservableCollection<SiteItem> sites = new ObservableCollection<SiteItem>();
        readonly IconCache icons;
        readonly Dictionary<string, string> drafts = new Dictionary<string, string>();
        readonly DispatcherTimer timer, messageTimer;

        bool loading;        // идёт заполнение полей из кода, события игнорируем
        bool busy, exiting, refreshing, trayHintShown, diagnosed;
        ZapretState state = new ZapretState();
        bool? markShown;     // какое состояние сейчас показывает знак Z вокруг кнопки
        CancellationTokenSource testCancel;

        Button power, testButton, listSave;
        ComboBox strategyBox, listKind, gameBox, youtubeBox, ipsetBox, fakeDiscord, fakeGame;
        CheckBox autostart, updates;
        TextBox listText, siteInput, gameTcp, gameUdp;
        TextBlock statusText, statusHint, testText, message;

        T Get<T>(string name) where T : class { return (T)w.FindName(name); }

        public MainUi(Zapret zapret)
        {
            z = zapret;
            icons = new IconCache(z.Utils + "icons");
            using (Stream s = Resource("MainWindow.xaml")) w = (Window)XamlReader.Load(s);
            using (Stream s = Resource("app.ico"))
            {
                var frames = new IconBitmapDecoder(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;
                w.Icon = frames.OrderByDescending(f => f.PixelWidth).First();
                // В панели знак шириной 28: берём кадр 64, он чётко уменьшается при любом масштабе экрана
                Get<Image>("BrandMark").Source = frames.Where(f => f.PixelWidth >= 56).OrderBy(f => f.PixelWidth).First();
            }

            power = Get<Button>("PowerButton"); testButton = Get<Button>("TestButton"); listSave = Get<Button>("ListSave");
            strategyBox = Get<ComboBox>("StrategyBox"); listKind = Get<ComboBox>("ListBoxKind");
            gameBox = Get<ComboBox>("GameBox"); youtubeBox = Get<ComboBox>("YoutubeBox");
            gameTcp = Get<TextBox>("GameTcp"); gameUdp = Get<TextBox>("GameUdp"); ipsetBox = Get<ComboBox>("IpsetBox");
            fakeDiscord = Get<ComboBox>("FakeDiscord"); fakeGame = Get<ComboBox>("FakeGame");
            autostart = Get<CheckBox>("AutostartBox"); updates = Get<CheckBox>("UpdatesBox");
            listText = Get<TextBox>("ListText"); siteInput = Get<TextBox>("SiteInput");
            statusText = Get<TextBlock>("StatusText"); statusHint = Get<TextBlock>("StatusHint");
            testText = Get<TextBlock>("TestText"); message = Get<TextBlock>("MessageText");

            // Трей
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Открыть", null, (s, e) => ShowWindow());
            trayToggle = new Forms.ToolStripMenuItem("Включить", null, (s, e) => Toggle());
            menu.Items.Add(trayToggle);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Выход", null, (s, e) => Exit());
            System.Drawing.Icon icon;
            using (Stream s = Resource("app.ico")) icon = new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize);
            tray = new Forms.NotifyIcon { Icon = icon, Text = "Zapret", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };

            z.EnsureUserLists();
            LoadSettings();
            WireEvents();

            messageTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            messageTimer.Tick += (s, e) => { messageTimer.Stop(); Get<Border>("MessageBar").Visibility = Visibility.Collapsed; };
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (s, e) => Refresh();
            timer.Start();
            state = z.State();
            ShowState();

            if (z.CheckUpdates) CheckForUpdates(true);
        }

        static Stream Resource(string name) { return Assembly.GetExecutingAssembly().GetManifestResourceStream(name); }

        void LoadSettings()
        {
            loading = true;
            strategyBox.ItemsSource = z.Strategies();
            strategyBox.SelectedItem = z.SelectedStrategy;
            ServiceSettings settings = z.Settings();
            GameFilter game = settings.Game;
            SelectTag(gameBox, game.Mode);
            gameTcp.Text = game.Tcp;
            gameUdp.Text = game.Udp;
            Get<Grid>("GamePorts").Visibility = game.Mode == "disabled" ? Visibility.Collapsed : Visibility.Visible;
            youtubeBox.ItemsSource = settings.YoutubeModes.Select(m => new ComboBoxItem { Tag = m, Content = YoutubeName(m) }).ToList();
            SelectTag(youtubeBox, settings.YoutubeMode);
            SelectTag(ipsetBox, z.IpsetMode);
            fakeDiscord.ItemsSource = z.Fakes();
            fakeGame.ItemsSource = z.Fakes();
            fakeDiscord.SelectedItem = z.ActiveFake("DISCORD");
            fakeGame.SelectedItem = z.ActiveFake("GAME");
            updates.IsChecked = z.CheckUpdates;
            Get<TextBlock>("VersionText").Text = "Версия " + z.LocalVersion;
            loading = false;
        }

        static string YoutubeName(string mode)
        {
            switch (mode)
            {
                case "disabled": return "Выключен";
                case "ws-disorder": return "Обычный (ws-disorder)";
                case "ws-disorder2": return "Другой (ws-disorder2)";
                case "ws-fake": return "С подделкой (ws-fake)";
                default: return mode;
            }
        }

        static void SelectTag(ComboBox box, string tag)
        {
            box.SelectedItem = box.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag);
        }
        static string TagOf(ComboBox box) { return (string)((ComboBoxItem)box.SelectedItem).Tag; }

        string Strategy { get { return (string)strategyBox.SelectedItem; } }

        void WireEvents()
        {
            w.SourceInitialized += (s, e) =>
            {
                int dark = 1;
                try { Native.DwmSetWindowAttribute(new WindowInteropHelper(w).Handle, 20, ref dark, 4); }
                catch (DllNotFoundException) { }
            };
            w.Closing += OnClosing;

            foreach (string page in new[] { "Home", "Test", "Sites", "Settings", "Diag" })
            {
                string p = page;
                Get<RadioButton>("Nav" + p).Checked += (s, e) => ShowPage(p);
            }

            // Главная
            power.Click += (s, e) => Toggle();
            Get<Button>("GoTestButton").Click += (s, e) => Get<RadioButton>("NavTest").IsChecked = true;
            strategyBox.SelectionChanged += (s, e) =>
            {
                if (loading || Strategy == null) return;
                string name = Strategy;
                Run("Применяю стратегию…", () => { z.SelectedStrategy = name; z.Apply(name); }, null);
            };
            RoutedEventHandler autostartChanged = (s, e) =>
            {
                if (loading) return;
                bool on = autostart.IsChecked == true;
                string name = Strategy;
                Run(on ? "Устанавливаю службу…" : "Удаляю службу…", () => z.SetAutostart(on, name),
                    () => Say(on ? "Обход будет запускаться вместе с Windows." : "Автозапуск выключен."));
            };
            autostart.Checked += autostartChanged;
            autostart.Unchecked += autostartChanged;

            // Подбор
            Get<ItemsControl>("TestList").ItemsSource = results;
            testButton.Click += (s, e) => { if (testCancel != null) CancelTest(); else StartTest(); };
            Get<ItemsControl>("TestList").AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                var r = ((FrameworkElement)e.OriginalSource).DataContext as TestResult;
                if (r == null || busy) return;
                strategyBox.SelectedItem = r.Name;
                Get<RadioButton>("NavHome").IsChecked = true;
            }));

            // Мои сайты
            listKind.SelectionChanged += (s, e) => ShowList();
            listText.TextChanged += (s, e) => { if (!loading) SetDraft(listText.Text); };
            Get<RadioButton>("ViewVisual").Checked += (s, e) => ShowListView();
            Get<RadioButton>("ViewText").Checked += (s, e) => ShowListView();
            Get<Button>("ListRevert").Click += (s, e) => { drafts.Remove(TagOf(listKind)); ShowList(); Say("Изменения отменены."); };
            var siteList = Get<ItemsControl>("SiteList");
            siteList.ItemsSource = sites;
            siteList.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                if (!(e.OriginalSource is Button)) return;      // у полосы прокрутки свои кнопки
                var item = ((Button)e.OriginalSource).DataContext as SiteItem;
                if (item != null) RemoveSite(item.Name);
            }));
            siteInput.TextChanged += (s, e) => ShowSites();
            siteInput.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) AddSites(); };
            Get<Button>("SiteAdd").Click += (s, e) => AddSites();
            listSave.Click += (s, e) => SaveList();

            // Настройки
            gameBox.SelectionChanged += (s, e) => { if (!loading) SaveGame(); };
            Get<Button>("GameSave").Click += (s, e) => SaveGame();
            youtubeBox.SelectionChanged += (s, e) =>
            {
                if (loading || youtubeBox.SelectedItem == null) return;
                string mode = TagOf(youtubeBox), name = Strategy;
                Run("Применяю режим…", () => { z.YoutubeMode = mode; z.Apply(name); }, () => Say("Режим YouTube WS изменён."));
            };
            ipsetBox.SelectionChanged += (s, e) =>
            {
                if (loading) return;
                string mode = TagOf(ipsetBox), name = Strategy;
                Run("Применяю фильтр…", () => { z.IpsetMode = mode; z.Apply(name); }, () => Say("Фильтр по IP изменён."));
            };
            Get<Button>("IpsetUpdate").Click += (s, e) =>
            {
                int count = 0;
                string name = Strategy;
                Run("Скачиваю список адресов…", () =>
                {
                    count = z.UpdateIpset();
                    if (z.IpsetMode == "loaded") z.Apply(name);
                }, () => Say("Список обновлён, записей: " + count + "." + (TagOf(ipsetBox) == "loaded" ? "" : " Чтобы он заработал, выберите «По списку адресов».")));
            };
            fakeDiscord.SelectionChanged += (s, e) => SetFake("DISCORD", fakeDiscord);
            fakeGame.SelectionChanged += (s, e) => SetFake("GAME", fakeGame);
            RoutedEventHandler updatesChanged = (s, e) => { if (!loading) z.CheckUpdates = updates.IsChecked == true; };
            updates.Checked += updatesChanged;
            updates.Unchecked += updatesChanged;
            Get<Button>("UpdatesNow").Click += (s, e) => CheckForUpdates(false);
            Get<Button>("UpdateButton").Click += (s, e) => OpenExternal("explorer.exe", "\"" + Zapret.ReleaseUrl + "\"");
            Get<Button>("HostsCheck").Click += (s, e) =>
            {
                string file = null;
                Run("Проверяю hosts…", () => file = z.CheckHosts(), () =>
                {
                    if (file == null) { Say("В файле hosts уже есть все рекомендованные записи."); return; }
                    OpenExternal("notepad.exe", "\"" + file + "\"");
                    OpenExternal("explorer.exe", "/select,\"" + Zapret.HostsFile + "\"");
                    Say("Скопируйте записи из Блокнота в конец файла hosts.");
                });
            };

            // Диагностика
            Get<Button>("DiagRun").Click += (s, e) => Diagnose();
            Get<Button>("DiagCache").Click += (s, e) =>
            {
                if (!Confirm("Discord закроется, его кэш будет удалён. Аккаунт и настройки останутся. Продолжить?")) return;
                int n = 0;
                Run("Очищаю кэш Discord…", () => n = z.ClearDiscordCache(),
                    () => Say(n > 0 ? "Кэш Discord очищен, можно запускать его снова." : "Кэш Discord уже пуст."));
            };
            Get<Button>("DiagConflicts").Click += (s, e) =>
            {
                string names = string.Join(", ", z.ConflictingServices());
                if (!Confirm("Будут остановлены и удалены службы: " + names + ". Отменить это нельзя. Продолжить?")) return;
                Run("Удаляю службы…", z.RemoveConflicts, Diagnose);
            };
        }

        void ShowPage(string page)
        {
            foreach (string p in new[] { "Home", "Test", "Sites", "Settings", "Diag" })
                Get<FrameworkElement>("Page" + p).Visibility = p == page ? Visibility.Visible : Visibility.Collapsed;
            if (page == "Sites")
            {
                icons.ForgetFailures();
                if (listKind.SelectedIndex < 0) listKind.SelectedIndex = 0;
                else LoadIcons();
            }
            if (page == "Diag" && !diagnosed && !busy) Diagnose();
        }

        // ---------- Выполнение операций ----------

        /// Выполняет работу в фоне, блокируя управление. После неё поля перечитываются с диска.
        async void Run(string text, Action work, Action success, Action always = null)
        {
            if (busy) { LoadSettings(); ShowState(); return; }
            SetBusy(true);
            Say(text, false);
            Exception error = null;
            try { await Task.Run(work); }
            catch (Exception e) { error = e; }
            state = await Task.Run(() => z.State());
            SetBusy(false);
            LoadSettings();
            ShowState();
            if (exiting) return;
            if (always != null) always();
            if (error != null) ShowError(error);
            else
            {
                Get<Border>("MessageBar").Visibility = Visibility.Collapsed;
                if (success != null) success();
            }
        }

        void SetBusy(bool value)
        {
            busy = value;
            foreach (Control c in new Control[] { power, strategyBox, autostart, gameBox, gameTcp, gameUdp, Get<Button>("GameSave"), youtubeBox, ipsetBox, fakeDiscord, fakeGame,
                Get<Button>("IpsetUpdate"), Get<Button>("UpdatesNow"), Get<Button>("HostsCheck"),
                Get<Button>("DiagRun"), Get<Button>("DiagCache"), Get<Button>("DiagConflicts") })
                c.IsEnabled = !value;
            testButton.IsEnabled = !value || testCancel != null;
            Get<ItemsControl>("TestList").IsEnabled = !value;
            Get<DockPanel>("PageSites").IsEnabled = !value;
            trayToggle.Enabled = !value;
        }

        async void Refresh()
        {
            if (busy || refreshing) return;
            refreshing = true;
            try
            {
                ZapretState s = await Task.Run(() => z.State());
                if (!busy) { state = s; ShowState(); }
            }
            finally { refreshing = false; }
        }

        void ShowState()
        {
            power.Tag = state.Running ? "on" : "off";
            if (markShown != state.Running)
            {
                // При запуске программы знак просто стоит на месте, анимация — только на переключение
                AnimateMark(state.Running, markShown == null);
                markShown = state.Running;
            }
            loading = true;
            autostart.IsChecked = state.ServiceInstalled;
            loading = false;
            trayToggle.Text = state.Running ? "Выключить" : "Включить";
            tray.Text = state.Running ? "Zapret: включён" : "Zapret: выключен";
            if (testCancel != null)
            {
                statusText.Text = "Идёт подбор стратегии";
                statusHint.Text = "Ход проверки виден на вкладке «Подбор».";
                return;
            }
            statusText.Text = state.Running ? "Обход включён" : "Обход выключен";
            if (!state.Running)
                statusHint.Text = state.ServiceInstalled ? "Включится сам при следующем запуске Windows." : "Нажмите кнопку, чтобы открыть Discord и YouTube.";
            else if (state.ServiceInstalled) statusHint.Text = "Работает как служба, окно можно закрыть.";
            else if (z.OwnsProcess) statusHint.Text = "При закрытии окна программа останется в трее.";
            else statusHint.Text = "Запущен не из этой программы, например через .bat.";
        }

        // ---------- Знак Z вокруг кнопки ----------

        const double MarkShift = 56;          // на сколько разнесены половины Z до смыкания, в единицах знака 512×512
        const double MarkRest = 0.4;          // насколько заметен знак, пока обход работает

        void AnimateMark(bool on, bool instant)
        {
            var mark = Get<FrameworkElement>("ZMark");
            var halves = new[] { Get<Shapes.Path>("ZTop"), Get<Shapes.Path>("ZBottom") };
            var walls = new UIElement[] { Get<Shapes.Path>("ZWallLeft"), Get<Shapes.Path>("ZWallRight") };
            // Верхняя половина приезжает справа сверху, нижняя слева снизу — вдоль диагонали Z
            double[] dirX = { MarkShift, -MarkShift }, dirY = { -MarkShift, MarkShift };

            if (instant || !SystemParameters.ClientAreaAnimation)   // анимации выключены в Windows
            {
                mark.BeginAnimation(UIElement.OpacityProperty, null);
                mark.Opacity = on ? MarkRest : 0;
                for (int i = 0; i < 2; i++)
                {
                    var t = (TranslateTransform)halves[i].RenderTransform;
                    t.BeginAnimation(TranslateTransform.XProperty, null); t.BeginAnimation(TranslateTransform.YProperty, null);
                    t.X = 0; t.Y = 0;
                    halves[i].BeginAnimation(UIElement.OpacityProperty, null); halves[i].Opacity = 1;
                }
                foreach (var wall in walls) { wall.BeginAnimation(UIElement.OpacityProperty, null); wall.Opacity = 1; }
                return;
            }

            if (on)
            {
                // Половины съезжаются с лёгким «щелчком» в конце, стена проявляется первой, затем знак притухает
                var close = TimeSpan.FromMilliseconds(620);
                var snap = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut };
                for (int i = 0; i < 2; i++)
                {
                    var t = (TranslateTransform)halves[i].RenderTransform;
                    t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dirX[i], 0, close) { EasingFunction = snap, BeginTime = TimeSpan.FromMilliseconds(120) });
                    t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dirY[i], 0, close) { EasingFunction = snap, BeginTime = TimeSpan.FromMilliseconds(120) });
                    halves[i].BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(360)) { BeginTime = TimeSpan.FromMilliseconds(120) });
                }
                foreach (var wall in walls) wall.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
                var fade = new DoubleAnimationUsingKeyFrames();
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160))));
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1300))));
                fade.KeyFrames.Add(new EasingDoubleKeyFrame(MarkRest, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2200)), new SineEase()));
                mark.BeginAnimation(UIElement.OpacityProperty, fade);
            }
            else
            {
                // Выключение: половины расходятся и тают
                var part = TimeSpan.FromMilliseconds(380);
                var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
                for (int i = 0; i < 2; i++)
                {
                    var t = (TranslateTransform)halves[i].RenderTransform;
                    t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dirX[i], part) { EasingFunction = ease });
                    t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dirY[i], part) { EasingFunction = ease });
                }
                mark.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, part));
            }
        }

        void Toggle()
        {
            if (busy) return;
            string name = Strategy;
            if (state.Running) Run("Выключаю…", z.TurnOff, null);
            else Run("Включаю…", () => z.Start(name), null);
        }

        // ---------- Подбор ----------

        async void StartTest()
        {
            if (busy) return;
            results.Clear();
            testCancel = new CancellationTokenSource();
            SetBusy(true);
            ShowState();
            testButton.Content = "Остановить";
            var bar = Get<ProgressBar>("TestProgress");
            bar.Value = 0;
            bar.Visibility = Visibility.Visible;
            Get<Grid>("TestHeader").Visibility = Visibility.Visible;

            Exception error = null;
            bool cancelled = false;
            CancellationToken token = testCancel.Token;
            try
            {
                await Task.Run(() => z.RunTests(token,
                    (i, n, name) => w.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        bar.Maximum = n;
                        bar.Value = i;
                        testText.Text = "Проверяю: " + name + " (" + (i + 1) + " из " + n + ")";
                    })),
                    r => w.Dispatcher.Invoke(new Action(() => AddResult(r)))));
            }
            catch (OperationCanceledException) { cancelled = true; }
            catch (Exception e) { error = e; }

            testCancel = null;
            state = await Task.Run(() => z.State());
            SetBusy(false);
            testButton.Content = "Начать проверку";
            bar.Visibility = Visibility.Collapsed;
            testText.Text = cancelled ? "Проверка остановлена." : error != null ? "Проверка прервана." : Summary();
            LoadSettings();
            ShowState();
            if (error != null && !exiting) ShowError(error);
        }

        void CancelTest()
        {
            testCancel.Cancel();
            testButton.IsEnabled = false;
            testText.Text = "Останавливаю…";
        }

        // Лучшие сверху, строка «без обхода» всегда первая
        void AddResult(TestResult r)
        {
            int i = 0;
            while (!r.IsBaseline && i < results.Count && (results[i].IsBaseline || results[i].Ok > r.Ok
                || (results[i].Ok == r.Ok && results[i].AvgTime <= r.AvgTime))) i++;
            results.Insert(i, r);
        }

        string Summary()
        {
            TestResult baseline = results.FirstOrDefault(r => r.IsBaseline);
            TestResult best = results.FirstOrDefault(r => !r.IsBaseline);
            if (best == null || best.Ok == 0) return "Ни одна стратегия не открыла сайты. Проверьте интернет и откройте диагностику.";
            if (baseline != null && baseline.Ok >= best.Ok) return "Без обхода сайты открываются не хуже. Возможно, включён VPN или обход не нужен.";
            return "Лучше всех: " + best.Name + ".";
        }

        // ---------- Списки ----------

        // Оба вида показывают один и тот же черновик. Текстовое поле хранит его целиком, вместе с комментариями.

        void ShowList()
        {
            string file = TagOf(listKind), draft;
            loading = true;
            listText.Text = drafts.TryGetValue(file, out draft) ? draft : z.ReadUserList(file);
            siteInput.Text = "";
            loading = false;
            Get<TextBlock>("SitePlaceholder").Text = file.StartsWith("list-") ? "Найти или добавить сайт" : "Найти или добавить IP-адрес";
            System.Windows.Automation.AutomationProperties.SetName(siteInput, Get<TextBlock>("SitePlaceholder").Text);
            ShowHint();
            ShowDraftState();
            ShowSites();
        }

        void ShowHint()
        {
            string file = TagOf(listKind);
            bool text = Get<RadioButton>("ViewText").IsChecked == true;
            Get<TextBlock>("ListHint").Text = (text ? "Каждая запись с новой строки. " : "") + (
                file == "list-general-user.txt" ? "Поддомены добавятся сами. Discord, YouTube и другие популярные сайты уже есть в основном списке."
                : file == "list-exclude-user.txt" ? "Добавьте сюда сайты, которые перестали открываться из-за обхода."
                : "Адрес или подсеть, например 192.0.2.0/24.");
        }

        void ShowListView()
        {
            ShowHint();
            bool text = Get<RadioButton>("ViewText").IsChecked == true;
            Get<FrameworkElement>("SitesText").Visibility = text ? Visibility.Visible : Visibility.Collapsed;
            Get<FrameworkElement>("SitesVisual").Visibility = text ? Visibility.Collapsed : Visibility.Visible;
            if (!text) ShowSites();
        }

        void SetDraft(string text)
        {
            string file = TagOf(listKind);
            if (Same(text, z.ReadUserList(file))) drafts.Remove(file);
            else drafts[file] = text;
            ShowDraftState();
        }

        static bool Same(string a, string b) { return a.Replace("\r", "").TrimEnd() == b.Replace("\r", "").TrimEnd(); }

        void ShowDraftState()
        {
            bool dirty = drafts.ContainsKey(TagOf(listKind));
            listSave.IsEnabled = dirty;
            Get<Button>("ListRevert").Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("ListCount").Text = "Записей: " + Zapret.Entries(listText.Text).Distinct().Count();
        }

        void ShowSites()
        {
            if (loading || listKind.SelectedItem == null) return;
            string query = siteInput.Text.Trim();
            Get<Button>("SiteAdd").IsEnabled = query.Length > 0;
            Get<TextBlock>("SitePlaceholder").Visibility = siteInput.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;

            // Ссылку ищем по домену, который из неё получится
            string find = query;
            if (query.Contains("/")) try { find = Zapret.Normalize(TagOf(listKind), query); } catch (ZapretException) { }
            List<string> all = Zapret.Entries(listText.Text).Distinct().ToList();
            List<string> shown = all.Where(n => n.IndexOf(find, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (!shown.SequenceEqual(sites.Select(i => i.Name)))
            {
                var old = sites.ToDictionary(i => i.Name);
                // При удалении одной записи список не пересоздаётся, чтобы не сбилась прокрутка
                var keep = new HashSet<string>(shown);
                for (int i = sites.Count - 1; i >= 0; i--) if (!keep.Contains(sites[i].Name)) sites.RemoveAt(i);
                if (!shown.SequenceEqual(sites.Select(i => i.Name)))
                {
                    sites.Clear();
                    foreach (string n in shown)
                    {
                        SiteItem item;
                        sites.Add(old.TryGetValue(n, out item) ? item : new SiteItem(n));
                    }
                }
            }
            var empty = Get<TextBlock>("SiteEmpty");
            empty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            empty.Text = all.Count == 0 ? "Список пуст." : "В списке такого нет. Нажмите «Добавить».";
            LoadIcons();
        }

        async void LoadIcons()
        {
            if (listKind.SelectedItem == null || !TagOf(listKind).StartsWith("list-")
                || Get<FrameworkElement>("PageSites").Visibility != Visibility.Visible) return;
            // Сначала раздаём все запросы, затем ставим иконки по мере готовности
            var pending = sites.Where(i => !i.HasIcon).Select(i => SetIcon(i, icons.Get(i.Name))).ToList();
            await Task.WhenAll(pending);
        }

        static async Task SetIcon(SiteItem item, Task<ImageSource> load)
        {
            ImageSource icon = await load;
            if (icon != null && !item.HasIcon) item.Icon = icon;
        }

        // Меняем текст черновика, а список строится из него
        void EditText(string text)
        {
            loading = true;
            listText.Text = text;
            loading = false;
            SetDraft(text);
            ShowSites();
        }

        void AddSites()
        {
            string file = TagOf(listKind);
            var added = new List<string>();
            var have = new HashSet<string>(Zapret.Entries(listText.Text));
            string[] parts = siteInput.Text.Split(new[] { ' ', ',', ';', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return;
            try
            {
                foreach (string p in parts)
                {
                    string n = Zapret.Normalize(file, p);
                    if (file.StartsWith("list-") && !n.Contains(".")) throw new ZapretException("Укажите адрес целиком, например " + n + ".com.");
                    if (have.Add(n)) added.Add(n);
                }
            }
            catch (ZapretException e) { ShowError(e); return; }
            if (added.Count == 0) { Say(parts.Length == 1 ? "Этот адрес уже есть в списке." : "Все эти адреса уже есть в списке."); return; }

            if (file.StartsWith("list-")) foreach (string n in added.Take(10)) icons.Get(n, true);

            // Новые записи сверху, чтобы их было сразу видно
            loading = true;
            siteInput.Text = "";
            loading = false;
            EditText(string.Join("\r\n", added) + "\r\n" + listText.Text);
            var scroll = (ScrollViewer)Get<ItemsControl>("SiteList").Template.FindName("SiteScroll", Get<ItemsControl>("SiteList"));
            if (scroll != null) scroll.ScrollToTop();
            siteInput.Focus();
            Say((added.Count == 1 ? "Добавлено: " + added[0] : "Добавлено записей: " + added.Count) + ". Нажмите «Сохранить», чтобы применить.");
        }

        void RemoveSite(string name)
        {
            EditText(string.Join("\r\n", listText.Text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim() != name)));
            Say("Удалено: " + name + ". Нажмите «Сохранить», чтобы применить.");
        }

        void SaveList()
        {
            string file = TagOf(listKind), text = listText.Text, name = Strategy;
            bool saved = false;
            Run("Сохраняю…", () => { z.SaveUserList(file, text); saved = true; z.Apply(name); }, () => Say("Список сохранён."),
                () => { if (saved) { drafts.Remove(file); ShowList(); } });
        }

        // ---------- Прочее ----------

        void SaveGame()
        {
            var game = new GameFilter { Mode = TagOf(gameBox), Tcp = gameTcp.Text, Udp = gameUdp.Text };
            string name = Strategy;
            Run("Применяю фильтр…", () => { z.Game = game; z.Apply(name); }, () => Say("Игровой фильтр изменён."));
        }

        void SetFake(string kind, ComboBox box)
        {
            if (loading || box.SelectedItem == null) return;
            string fake = (string)box.SelectedItem, name = Strategy;
            Run("Меняю пакет…", () => { z.SetActiveFake(kind, fake); z.Apply(name); }, () => Say("Поддельный пакет заменён."));
        }

        async void CheckForUpdates(bool silent)
        {
            string latest;
            try { latest = await Task.Run(() => z.LatestVersion()); }
            catch (Exception e) { if (!silent) ShowError(e); return; }
            if (latest == z.LocalVersion) { if (!silent) Say("Установлена последняя версия."); return; }
            Get<TextBlock>("UpdateText").Text = "Доступна версия " + latest;
            Get<Border>("UpdateBar").Visibility = Visibility.Visible;
        }

        void Diagnose()
        {
            List<CheckItem> items = null;
            bool conflicts = false;
            Run("Проверяю систему…", () => { items = z.Diagnose(); conflicts = z.ConflictingServices().Count > 0; }, () =>
            {
                diagnosed = true;
                Get<ItemsControl>("DiagList").ItemsSource = items;
                Get<Button>("DiagConflicts").Visibility = conflicts ? Visibility.Visible : Visibility.Collapsed;
            });
        }

        bool Confirm(string text)
        {
            return MessageBox.Show(w, text, "Zapret", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
        }

        static void OpenExternal(string file, string args)
        {
            Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true });
        }

        void Say(string text, bool hide = true)
        {
            message.Text = text;
            message.Foreground = (Brush)w.FindResource("Text");
            Get<Border>("MessageBar").Visibility = Visibility.Visible;
            messageTimer.Stop();
            if (hide) messageTimer.Start();
        }

        public void ShowError(Exception e)
        {
            while (e is AggregateException && e.InnerException != null) e = e.InnerException;
            Say(e.Message, false);
            message.Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0x8B, 0x85));
        }

        public void ShowWindow()
        {
            w.Show();
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
        }

        void OnClosing(object sender, CancelEventArgs e)
        {
            if (exiting) return;
            e.Cancel = true;
            // Служба живёт сама по себе, поэтому в трей уходим, только если обход держит эта программа.
            if (!busy && !z.OwnsProcess) { Exit(); return; }
            w.Hide();
            if (!trayHintShown) tray.ShowBalloonTip(4000, "Zapret", "Программа продолжает работать в трее.", Forms.ToolTipIcon.None);
            trayHintShown = true;
        }

        async void Exit()
        {
            if (exiting) return;
            if (drafts.Count > 0)
            {
                ShowWindow();
                if (!Confirm("В «Моих сайтах» есть несохранённые изменения. Выйти без сохранения?")) return;
            }
            exiting = true;
            timer.Stop();
            if (testCancel != null) CancelTest();
            while (busy) await Task.Delay(100);
            try { if (z.OwnsProcess) await Task.Run(() => z.TurnOff()); }
            catch (ZapretException) { }
            tray.Visible = false;
            tray.Dispose();
            Application.Current.Shutdown();
        }
    }
}
