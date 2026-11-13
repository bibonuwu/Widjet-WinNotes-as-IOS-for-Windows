using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using WinNotes.Controls;
using Forms = System.Windows.Forms;

namespace WinNotes
{
    public partial class App : Application
    {
        /// <summary>Именованное событие: «WinNotes.exe --exit» или установщик просит запущенную копию закрыться.</summary>
        public const string ExitSignalName = @"Local\WinNotes.Exit";
        /// <summary>Именованное событие: вторая копия просит уже запущенную открыть заметку и сама закрывается.</summary>
        const string ShowSignalName = @"Local\WinNotes.Show";

        Mutex _mutex;
        bool _ownsMutex;
        EventWaitHandle _exitSignal, _showSignal;
        RegisteredWaitHandle _showWait;
        MainWindow _win;
        Forms.NotifyIcon _tray;
        ContextMenu _menu;
        MenuItem _titleItem, _openItem, _newItem, _copyItem, _deleteItem, _pinItem, _autoItem, _darkItem;
        Separator _titleSep;

        public static bool MenuOpen => (Current as App)?._menu?.IsOpen == true;

        /// <summary>Версия программы — из &lt;Version&gt; в WinNotes.csproj, например «1.1.0».</summary>
        public static string Version => typeof(App).Assembly.GetName().Version?.ToString(3) ?? "";

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // --snapshot <папка> — отрисовать все состояния в PNG и выйти (для проверки дизайна)
            // --exit            — закрыть запущенную копию (заметка при этом сохраняется)
            string snapshotDir = null;
            bool exit = false;
            for (int i = 0; i < e.Args.Length; i++)
            {
                if (e.Args[i] == "--snapshot" && i + 1 < e.Args.Length) snapshotDir = e.Args[i + 1];
                if (e.Args[i] == "--exit") exit = true;
            }

            if (exit)
            {
                Signal(ExitSignalName);
                Shutdown();
                return;
            }

            if (snapshotDir == null && !TakeSingleInstance())
            {
                // уже работает (например, запущен автозагрузкой) — вторую копию не открываем, открываем заметку в первой.
                // Право забрать фокус есть у нас (нас только что запустили), передаём его первой копии —
                // иначе Windows не даст ей стать активной и курсор не встанет в текст.
                Native.AllowSetForegroundWindow(Native.ASFW_ANY);
                Signal(ShowSignalName);
                Shutdown();
                return;
            }

            DispatcherUnhandledException += (_, a) => { Log(a.Exception); a.Handled = true; };
            AppDomain.CurrentDomain.UnhandledException += (_, a) => Log(a.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (_, a) => { Log(a.Exception); a.SetObserved(); };

            Theme.Init();
            if (snapshotDir == null)
            {
                ListenForExitSignal();
                ListenForShowSignal();
                Autostart.EnableOnFirstRun();
                Autostart.Repair();
            }

            _win = new MainWindow(snapshotDir);
            _win.Show();

            if (snapshotDir == null)
            {
                BuildMenu();
                BuildTray();
                Welcome();
            }
        }

        // ===================================================================
        //  Меню и трей
        // ===================================================================

        void BuildMenu()
        {
            _menu = new ContextMenu();

            // название и «Открыть» — только в меню трея; «Скопировать / Удалить» — только когда открыта заметка
            _titleItem = new MenuItem { Header = WithHint("WinNotes", Version), IsEnabled = false };
            _titleSep = new Separator();

            _openItem = new MenuItem();
            _openItem.Click += (_, _) => _win.OpenForTyping();

            _newItem = new MenuItem { Header = WithHint("Новая заметка", "Ctrl+N") };
            _newItem.Click += (_, _) => _win.NewNote();

            _copyItem = new MenuItem { Header = "Скопировать заметку" };
            _copyItem.Click += (_, _) => _win.CopyNote();

            _deleteItem = new MenuItem { Header = "Удалить заметку" };
            _deleteItem.Click += (_, _) => _win.DeleteCurrent();

            _pinItem = new MenuItem { Header = "Закрепить панель", IsCheckable = true };
            _pinItem.Click += (_, _) => _win.SetPinned(_pinItem.IsChecked);

            _autoItem = new MenuItem { Header = "Запускать вместе с Windows", IsCheckable = true };
            _autoItem.Click += (_, _) => Autostart.Set(_autoItem.IsChecked);

            _darkItem = new MenuItem { Header = "Тёмная тема", IsCheckable = true };
            _darkItem.Click += (_, _) => SetTheme(light: !_darkItem.IsChecked);

            var folder = new MenuItem { Header = "Папка с заметками" };
            folder.Click += (_, _) => NoteStore.RevealInExplorer(_win.CurrentId);

            var exit = new MenuItem { Header = "Выход" };
            exit.Click += (_, _) => Shutdown();

            foreach (Control item in new Control[]
            {
                _titleItem, _titleSep,
                _openItem, _newItem, _copyItem, _deleteItem, new Separator(),
                _pinItem, _autoItem, _darkItem, new Separator(),
                folder, new Separator(),
                exit,
            })
                _menu.Items.Add(item);

            // Важно: окну самого меню фокус насильно НЕ отдаём (SetForegroundWindow на попап) —
            // WPF от этого тут же закрывает меню, и кнопка ⋯ «не нажимается».
            // Вместо этого до открытия делаем активным главное окно (см. OpenMenu) — тогда меню
            // штатно закрывается кликом мимо и управляется с клавиатуры.
            _menu.Opened += (_, _) => AnimateMenuIn();
            _menu.Closed += (_, _) => _win.AfterMenu();
        }

        /// <summary>Меню из панели: под кнопкой ⋯ (anchor) или у курсора (правый клик по шапке).</summary>
        public void ShowMenu(FrameworkElement anchor = null) => OpenMenu(anchor, fromTray: false);

        void ShowTrayMenu() => OpenMenu(null, fromTray: true);

        void OpenMenu(FrameworkElement anchor, bool fromTray)
        {
            if (_menu == null) return;
            if (_menu.IsOpen) { _menu.IsOpen = false; return; }

            var trayOnly = fromTray ? Visibility.Visible : Visibility.Collapsed;
            _titleItem.Visibility = _titleSep.Visibility = _openItem.Visibility = trayOnly;
            var noteOnly = !fromTray && _win.NoteOpen ? Visibility.Visible : Visibility.Collapsed;
            _copyItem.Visibility = _deleteItem.Visibility = noteOnly;
            _copyItem.IsEnabled = _win.NoteHasText;

            _openItem.Header = WithHint("Открыть заметки", _win.HotkeyText);
            _pinItem.IsChecked = _win.Pinned;
            _autoItem.IsChecked = Autostart.IsEnabled;
            _darkItem.IsChecked = !Theme.IsLight;

            if (anchor != null)
            {
                // выпадает из-под кнопки, правым краем по кнопке — как меню «⋯» в iOS
                _menu.PlacementTarget = anchor;
                _menu.Placement = PlacementMode.Custom;
                _menu.CustomPopupPlacementCallback = (popup, target, _) => UnderAnchor(popup, target, anchor);
                _menuOrigin = new Point(1, 0);
            }
            else
            {
                _menu.PlacementTarget = null;
                _menu.Placement = PlacementMode.MousePoint;
                _menuOrigin = new Point(0, fromTray ? 1 : 0);
            }

            // Меню закрывается кликом мимо, только если наше окно сейчас в фокусе.
            // Из панели оно и так в фокусе (по нему кликнули), из трея — делаем его активным сами.
            _win.TakeForeground();
            _menu.IsOpen = true;
        }

        Point _menuOrigin;

        /// <summary>Под кнопкой, правый край меню — по правому краю кнопки; не влезает вниз — над кнопкой.</summary>
        static CustomPopupPlacement[] UnderAnchor(Size popup, Size target, FrameworkElement anchor)
        {
            double k = anchor.ActualWidth > 0 ? target.Width / anchor.ActualWidth : 1; // DIP → единицы колбэка
            double m = MenuMargin * k, gap = 4 * k;
            double x = target.Width - popup.Width + m;
            return new[]
            {
                new CustomPopupPlacement(new Point(x, target.Height + gap - m), PopupPrimaryAxis.Horizontal),
                new CustomPopupPlacement(new Point(x, -popup.Height - gap + m), PopupPrimaryAxis.Horizontal),
            };
        }

        /// <summary>Поле вокруг меню под тень — Margin у Border в шаблоне ContextMenu (App.xaml).</summary>
        const double MenuMargin = 12;

        /// <summary>Меню «распускается» от кнопки: лёгкий масштаб с пружинкой и проявление.</summary>
        void AnimateMenuIn()
        {
            if (_menu.Template?.FindName("Bd", _menu) is not Border bd) return;
            // свой ScaleTransform: объявленный в шаблоне WPF замораживает, и его нельзя анимировать
            var st = bd.RenderTransform as ScaleTransform;
            if (st == null || st.IsFrozen) bd.RenderTransform = st = new ScaleTransform();
            bd.RenderTransformOrigin = _menuOrigin;
            Anim.From(bd, UIElement.OpacityProperty, 0, 1, 140, Anim.OutCubic);
            Anim.From(st, ScaleTransform.ScaleXProperty, 0.9, 1, 420, Anim.Spring);
            Anim.From(st, ScaleTransform.ScaleYProperty, 0.9, 1, 420, Anim.Spring);
        }

        void BuildTray()
        {
            _tray = new Forms.NotifyIcon
            {
                Icon = TrayIcon.Create(),
                Text = $"WinNotes {Version} — заметки",
                Visible = true
            };
            _tray.MouseUp += (_, a) =>
            {
                if (a.Button == Forms.MouseButtons.Right) ShowTrayMenu();
                else if (a.Button == Forms.MouseButtons.Left) _win.Toggle();
            };
        }

        /// <summary>Пункт меню с подсказкой справа (сочетание клавиш).</summary>
        static object WithHint(string text, string hint)
        {
            if (string.IsNullOrEmpty(hint)) return text;
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = text });
            var h = new TextBlock { Text = hint, Opacity = 0.5, Margin = new Thickness(20, 0, 0, 0) };
            Grid.SetColumn(h, 1);
            g.Children.Add(h);
            return g;
        }

        void SetTheme(bool light)
        {
            if (Theme.IsLight == light) return;
            Theme.Set(light);
            _win.Peek(); // панель выезжает на пару секунд — видно новую тему
        }

        /// <summary>Самый первый запуск — подсказка, где живёт заметка.</summary>
        void Welcome()
        {
            if (Settings.GetInt("Welcomed", 0) == 1) return;
            Settings.SetInt("Welcomed", 1);
            string key = _win.HotkeyText != null ? $" или нажми {_win.HotkeyText}" : "";
            _tray.ShowBalloonTip(6000, "WinNotes работает",
                $"Наведи курсор на полоску у левого края экрана{key}. Текст сохраняется сам и не пропадёт после перезагрузки.",
                Forms.ToolTipIcon.None);
        }

        // ===================================================================
        //  Одна копия, сигналы, завершение
        // ===================================================================

        /// <summary>true — мы единственная копия в этом сеансе пользователя.</summary>
        bool TakeSingleInstance()
        {
            try
            {
                _mutex = new Mutex(true, @"Local\WinNotes.SingleInstance", out _ownsMutex);
                return _ownsMutex;
            }
            catch (UnauthorizedAccessException) { return false; } // первая копия запущена с другими правами
        }

        static void Signal(string name)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(name, out var ev))
                    using (ev) ev.Set();
            }
            catch { }
        }

        void ListenForShowSignal()
        {
            try
            {
                _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
                _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal,
                    (_, _) => Dispatcher.BeginInvoke(new Action(() => _win?.OpenForTyping())), null, Timeout.Infinite, false);
            }
            catch (Exception ex) { Log(ex); }
        }

        void ListenForExitSignal()
        {
            try
            {
                _exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ExitSignalName);
                _exitSignal.Reset(); // мы единственная копия (мьютекс) — старый сигнал не наш
                ThreadPool.RegisterWaitForSingleObject(_exitSignal,
                    (_, _) => Dispatcher.BeginInvoke(new Action(() => Shutdown())), null, Timeout.Infinite, true);
            }
            catch (Exception ex) { Log(ex); }
        }

        protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
        {
            _win?.SaveNow(); // выключение / перезагрузка — сохраняем немедленно
            base.OnSessionEnding(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                _win?.Cleanup(); // внутри — финальное сохранение заметки
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
                _showWait?.Unregister(null);
                _showSignal?.Dispose();
                _exitSignal?.Dispose();
                if (_ownsMutex) _mutex.ReleaseMutex();
                _mutex?.Dispose();
            }
            catch { }
            base.OnExit(e);
        }

        internal static void Log(Exception ex)
        {
            if (ex == null) return;
            try
            {
                Directory.CreateDirectory(NoteStore.Dir);
                File.AppendAllText(Path.Combine(NoteStore.Dir, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n\r\n");
            }
            catch { }
        }
    }
}
