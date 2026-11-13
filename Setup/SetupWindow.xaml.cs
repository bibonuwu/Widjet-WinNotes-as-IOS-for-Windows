using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace WinNotesSetup
{
    public partial class SetupWindow : Window
    {
        readonly bool _uninstallMode;
        readonly string _snapshotDir;
        bool _busy, _donePending, _indeterminate, _isUpdate;
        int _lastPct = -1;
        string _lastText;

        /// <summary>Папка, которую надо стереть после выхода (деинсталлятор лежал в ней сам).</summary>
        public string CleanupDir { get; private set; }

        public SetupWindow(bool uninstall, string snapshotDir)
        {
            _uninstallMode = uninstall;
            _snapshotDir = snapshotDir;
            InitializeComponent();

            Title = uninstall ? "Удаление WinNotes" : "Установка WinNotes";
            Subtitle.Text = $"{Installer.About} · версия {Installer.Version}";
            PathText.Text = Installer.InstallDir;
            PathText.ToolTip = Installer.InstallDir;

            string installed = null;
            try { installed = Installer.InstalledVersion; } catch { }
            _isUpdate = installed != null;
            if (_isUpdate)
            {
                // обновление: сохраняем прежний выбор пользователя
                InstallBtn.Content = installed == Installer.Version ? "Переустановить" : $"Обновить до {Installer.Version}";
                DesktopSwitch.IsChecked = Installer.HasDesktopLink;
                AutostartSwitch.IsChecked = Installer.AutostartEnabled;
            }
            int notes = Installer.NotesCount;
            KeepNote.Visibility = _isUpdate || notes > 0 ? Visibility.Visible : Visibility.Collapsed;
            KeepText.Text = _isUpdate
                ? "Заметки и настройки останутся как были — обновится только программа."
                : $"На компьютере уже есть {Installer.Plural(notes, "заметка", "заметки", "заметок")} — они сразу появятся в WinNotes.";

            bool needRuntime = !Installer.HasRuntime();
            RuntimeNote.Visibility = needRuntime ? Visibility.Visible : Visibility.Collapsed;
            RuntimeText.Text = $"Для работы нужен .NET Desktop Runtime {Installer.RuntimeMajor} — установщик сам скачает его " +
                               "с сайта Microsoft (≈ 60 МБ) и попросит подтверждение Windows.";

            RemoveNotesSub.Text = notes > 0
                ? $"{Installer.Plural(notes, "заметка уйдёт", "заметки уйдут", "заметок уйдут")} в Корзину Windows"
                : "Папка с заметками уйдёт в Корзину Windows";
            RemoveNotesSwitch.Checked += (_, _) => UninstallBtn.Content = "Удалить вместе с заметками";
            RemoveNotesSwitch.Unchecked += (_, _) => UninstallBtn.Content = "Удалить";

            ShowPage(uninstall ? PageUninstall : PageWelcome, false);

            Loaded += OnLoaded;
            Closing += (_, e) =>
            {
                if (_busy) { e.Cancel = true; return; }
                if (_donePending) ApplyDone(); // закрыли крестиком — выбор всё равно применяем
            };

            // автозапуск пишется в реестр сразу при переключении, а не только по кнопке «Готово»
            AutostartSwitch.Checked += (_, _) => ApplyAutostart();
            AutostartSwitch.Unchecked += (_, _) => ApplyAutostart();

            if (snapshotDir != null)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = -4000;
                Top = 0;
                ShowInTaskbar = false;
                ShowActivated = false; // проверка дизайна не должна забирать фокус у других окон
            }
        }

        // ===================================================================
        //  Анимация шапки: курсор подводят к краю — панель выезжает, как в самом WinNotes
        // ===================================================================

        async void OnLoaded(object sender, RoutedEventArgs e)
        {
            var inOut = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
            var bouncy = new ElasticEase { EasingMode = EasingMode.EaseOut, Oscillations = 1, Springiness = 6 };

            // 1. курсор едет к полоске у левого края, ждёт, пока выедет панель, и наводится на первую заметку
            //    (одной анимацией по ключевым точкам: второй BeginAnimation на то же свойство отменил бы первый)
            HeroCursor.BeginAnimation(OpacityProperty, Anim(1, 220, null, 250));
            CursorShift.BeginAnimation(TranslateTransform.XProperty, Route(inOut, (300, 330), (1060, 6), (1650, 6), (2270, 150)));
            CursorShift.BeginAnimation(TranslateTransform.YProperty, Route(inOut, (300, 122), (1060, 80), (1650, 80), (2270, 66)));

            // 2. полоска «чувствует» курсор и подрастает
            HeroHandle.BeginAnimation(WidthProperty, Anim(7, 360, spring, 850));
            HeroHandle.BeginAnimation(HeightProperty, Anim(68, 520, bouncy, 850));

            // 3. панель выезжает с пружинкой, полоска прячется
            MiniShift.BeginAnimation(TranslateTransform.XProperty, Anim(0, 720, spring, 1020));
            MiniPanel.BeginAnimation(OpacityProperty, Anim(1, 200, null, 1020));
            HeroHandle.BeginAnimation(OpacityProperty, Anim(0, 140, null, 1060));

            // 4. строки проявляются одна за другой
            for (int i = 0; i < MiniRows.Children.Count; i++)
            {
                var row = (UIElement)MiniRows.Children[i];
                var shift = new TranslateTransform(0, 6);
                row.RenderTransform = shift;
                row.Opacity = 0;
                row.BeginAnimation(OpacityProperty, Anim(1, 260, null, 1250 + i * 80));
                shift.BeginAnimation(TranslateTransform.YProperty, Anim(0, 420, spring, 1250 + i * 80));
            }

            // 5. курсор над первой заметкой — строка подсвечивается
            MiniHover.BeginAnimation(OpacityProperty, Anim(1, 180, null, 2150));

            if (_snapshotDir != null) await RunSnapshots();
        }

        static DoubleAnimation Anim(double to, double ms, IEasingFunction ease, double delayMs = 0) =>
            new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = ease ?? new CubicEase { EasingMode = EasingMode.EaseOut },
                BeginTime = TimeSpan.FromMilliseconds(delayMs)
            };

        /// <summary>Движение по точкам (мс, значение): между ними — плавно, одинаковые подряд — пауза.</summary>
        static DoubleAnimationUsingKeyFrames Route(IEasingFunction ease, params (double Ms, double Value)[] points)
        {
            var a = new DoubleAnimationUsingKeyFrames();
            foreach (var p in points)
                a.KeyFrames.Add(new EasingDoubleKeyFrame(p.Value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(p.Ms)), ease));
            return a;
        }

        void ShowPage(FrameworkElement page, bool animate = true)
        {
            foreach (FrameworkElement p in new[] { PageWelcome, PageProgress, PageDone, PageUninstall, PageRemoved, PageError })
                if (p != page) p.Visibility = Visibility.Collapsed;

            page.Visibility = Visibility.Visible;
            if (!animate) return;

            var shift = new TranslateTransform(0, 12);
            page.RenderTransform = shift;
            page.Opacity = 0;
            page.BeginAnimation(OpacityProperty, Anim(1, 260, null));
            shift.BeginAnimation(TranslateTransform.YProperty, Anim(0, 420, new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.3 }));
            UpdateLayout();
        }

        void SetBusy(bool busy)
        {
            _busy = busy;
            CloseBtn.IsEnabled = !busy;
        }

        // ---------- полоса прогресса ----------

        void Report(double? f, string text)
        {
            if (text != null && text != _lastText) { _lastText = text; ProgressText.Text = text; }
            double w = BarTrack.ActualWidth;
            if (w <= 0) return;

            if (f == null)
            {
                if (_indeterminate) return;
                _indeterminate = true;
                BarFill.BeginAnimation(WidthProperty, null);
                BarFill.Width = w * 0.3;
                var a = new DoubleAnimation(-w * 0.3, w, TimeSpan.FromSeconds(1.25))
                {
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                BarShift.BeginAnimation(TranslateTransform.XProperty, a);
                return;
            }

            if (_indeterminate)
            {
                _indeterminate = false;
                BarShift.BeginAnimation(TranslateTransform.XProperty, null);
                BarShift.X = 0;
                BarFill.BeginAnimation(WidthProperty, null);
                BarFill.Width = 0;
            }
            double v = Math.Max(0, Math.Min(1, f.Value));
            BarFill.BeginAnimation(WidthProperty, Anim(v * w, 220, null));
        }

        /// <summary>Отчёт о прогрессе из фонового потока.</summary>
        void ReportFromWorker(double? f, string text)
        {
            int pct = f.HasValue ? (int)(f.Value * 100) : -1;
            if (pct == _lastPct && text == _lastText) return;
            _lastPct = pct;
            Dispatcher.BeginInvoke(new Action(() => Report(f, text)));
        }

        // ===================================================================
        //  Кнопки
        // ===================================================================

        void Card_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
        }

        void Close_Click(object sender, RoutedEventArgs e) => Close();

        void Retry_Click(object sender, RoutedEventArgs e) => ShowPage(_uninstallMode ? PageUninstall : PageWelcome);

        void OpenNotes_Click(object sender, RoutedEventArgs e) => Installer.OpenNotesFolder();

        async void Install_Click(object sender, RoutedEventArgs e)
        {
            SetBusy(true);
            ProgressTitle.Text = InstallBtn.Content is string s && s.StartsWith("Обновить") ? "Обновляю WinNotes…" : "Устанавливаю WinNotes…";
            ShowPage(PageProgress);
            Report(null, "Подготовка…");
            try
            {
                if (!Installer.HasRuntime())
                    await Installer.InstallRuntimeAsync(Report);

                bool desktop = DesktopSwitch.IsChecked == true;
                await Task.Run(() => Installer.Install(desktop, ReportFromWorker));
                await Task.Delay(250);

                SetBusy(false);
                _donePending = true;
                ApplyAutostart(); // сразу, как только файлы на месте: запись не зависит от того, как закроют окно
                DoneTitle.Text = _isUpdate ? $"WinNotes обновлён до {Installer.Version}" : "WinNotes установлен";
                ShowPage(PageDone);
            }
            catch (Exception ex)
            {
                SetBusy(false);
                ShowError(ex);
            }
        }

        void Done_Click(object sender, RoutedEventArgs e) => Close(); // выбор применится в Closing

        /// <summary>Записать в реестр текущее положение переключателя автозапуска (только после установки).</summary>
        void ApplyAutostart()
        {
            if (!_donePending || _snapshotDir != null) return;
            try { Installer.SetAutostart(AutostartSwitch.IsChecked == true); }
            catch (Exception ex) { MessageBox.Show(this, "Не удалось настроить автозапуск: " + ex.Message, "WinNotes"); }
        }

        /// <summary>Закрытие последнего экрана: запуск (автозапуск к этому моменту уже записан — см. ApplyAutostart).</summary>
        void ApplyDone()
        {
            _donePending = false;

            if (LaunchSwitch.IsChecked == true)
            {
                try { Installer.Launch(); }
                catch (Exception ex) { MessageBox.Show("Не удалось запустить WinNotes: " + ex.Message, "WinNotes"); }
            }
        }

        async void Uninstall_Click(object sender, RoutedEventArgs e)
        {
            bool removeNotes = RemoveNotesSwitch.IsChecked == true;
            SetBusy(true);
            ProgressTitle.Text = "Удаляю WinNotes…";
            ShowPage(PageProgress);
            Report(null, "Подготовка…");
            try
            {
                var r = await Task.Run(() => Installer.Uninstall(removeNotes, ReportFromWorker));
                CleanupDir = r.CleanupDir;
                await Task.Delay(250);
                SetBusy(false);
                ShowRemoved(removeNotes, r.NotesRecycled);
            }
            catch (Exception ex)
            {
                SetBusy(false);
                ShowError(ex);
            }
        }

        void ShowRemoved(bool removeNotes, bool recycled)
        {
            if (!removeNotes)
                RemovedText.Text = "Заметки остались на компьютере — если снова установить WinNotes, они вернутся на место.";
            else if (recycled)
                RemovedText.Text = "Заметки в Корзине Windows — если передумаешь, их можно восстановить оттуда.";
            else
                RemovedText.Text = "Заметки удалить не получилось — они остались в папке, можно убрать их вручную.";
            OpenNotesBtn.Visibility = !removeNotes || !recycled ? Visibility.Visible : Visibility.Collapsed;
            ShowPage(PageRemoved);
        }

        void ShowError(Exception ex)
        {
            ErrorText.Text = ex is InstallException ? ex.Message : "Ошибка: " + ex.Message;
            ShowPage(PageError);
        }

        // ===================================================================
        //  --snapshot <папка>: все экраны в PNG (проверка дизайна, ничего не ставит и не удаляет)
        // ===================================================================

        async Task RunSnapshots()
        {
            Directory.CreateDirectory(_snapshotDir);
            Shot("0-hero-start");
            await Task.Delay(950);
            Shot("0-hero-edge");
            await Task.Delay(350);
            Shot("0-hero-middle");
            await Task.Delay(1600);

            RuntimeNote.Visibility = Visibility.Visible;
            KeepNote.Visibility = Visibility.Visible;
            ShowPage(PageWelcome, false);
            Shot("1-welcome");

            ProgressTitle.Text = "Устанавливаю WinNotes…";
            ShowPage(PageProgress, false);
            UpdateLayout();
            Report(0.62, "Копирую файлы…");
            await Task.Delay(500);
            Shot("2-progress");

            DoneTitle.Text = $"WinNotes обновлён до {Installer.Version}";
            ShowPage(PageDone, false);
            await Task.Delay(600);
            Shot("3-done");

            ShowPage(PageUninstall, false);
            await Task.Delay(300);
            Shot("4-uninstall");
            RemoveNotesSwitch.IsChecked = true;
            await Task.Delay(500);
            Shot("4b-uninstall-notes");
            RemoveNotesSwitch.IsChecked = false;

            RemovedText.Text = "Заметки остались на компьютере — если снова установить WinNotes, они вернутся на место.";
            ShowPage(PageRemoved, false);
            await Task.Delay(300);
            Shot("5-removed");

            ErrorText.Text = "Установка .NET отменена.";
            ShowPage(PageError, false);
            await Task.Delay(300);
            Shot("6-error");

            Application.Current.Shutdown();
        }

        void Shot(string name)
        {
            UpdateLayout();
            int w = (int)ActualWidth, h = (int)ActualHeight;
            var rtb = new RenderTargetBitmap(w * 2, h * 2, 192, 192, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x8E, 0xA6, 0xD8), Color.FromRgb(0xD6, 0xD6, 0xDE), 90), null, new Rect(0, 0, w, h));
            rtb.Render(dv);
            rtb.Render(Root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(System.IO.Path.Combine(_snapshotDir, name + ".png")))
                enc.Save(fs);
        }
    }
}
