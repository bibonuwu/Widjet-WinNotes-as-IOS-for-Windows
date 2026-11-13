using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using WinNotes.Controls;

namespace WinNotes
{
    public partial class MainWindow : Window
    {
        // размеры (DIP)
        const double PanelW = 310, Gap = 10, ShadowRoom = 64;
        const double MinPanelH = 380, MaxPanelH = 580, PanelShare = 0.52; // ~половина высоты экрана, не больше 580
        const double PanelRadius = 24;
        const double HandleW = 5, HandleH = 64, HandleNearW = 7, HandleNearH = 92, HandlePad = 5;

        // поведение
        const int RevealDelayMs = 150;   // столько держать курсор на ручке, чтобы панель выехала
        const int ConcealDelayMs = 380;  // столько панель ждёт, когда курсор ушёл
        const int TypingGraceMs = 1200;  // курсор ушёл, но ты печатаешь — прячем, когда сделаешь паузу
        const int SaveDelayMs = 500;     // сохранение через полсекунды после последней буквы
        const int RetryDelayMs = 3000;   // повтор, если файл не записался
        const int ToastMs = 5000;        // сколько висит «Заметка удалена · Вернуть»
        const int MinFont = 12, MaxFont = 26, DefaultFont = 15;
        const int HotkeyId = 0x4E01;     // Win+Shift+N

        static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
        static readonly SolidColorBrush ErrorBrush = Frozen(Color.FromRgb(0xFF, 0x45, 0x3A));

        enum Badge { Saved, Pending, Error }
        enum Mode { List, Note }

        readonly DispatcherTimer _mouseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        readonly DispatcherTimer _fsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        readonly DispatcherTimer _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SaveDelayMs) };
        readonly DispatcherTimer _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        readonly DispatcherTimer _countTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1300) };
        readonly DispatcherTimer _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ToastMs) };

        readonly string _snapshotDir;
        IntPtr _hwnd, _lastForeign;
        bool _revealed, _pinned, _hiddenFs, _hotkey, _handleNear;
        bool _mouseVisited;   // курсор уже побывал над открытой панелью
        long _typedAt;        // последняя нажатая клавиша
        ContextMenu _ctxMenu; // открытое сейчас контекстное меню
        bool _loading, _dirty, _saveFailed, _readFailed;
        long _nearSince, _leaveSince, _holdUntil, _deactivatedAt;
        DateTime _modified;   // когда текст последний раз менялся — для подписи «Сохранено · 14:32»
        DateTime _diskStamp;  // время записи файла, которое мы видели сами — чтобы заметить правку извне
        DateTime _today;
        Badge _badge = Badge.Saved;

        Mode _mode = Mode.List;
        string _noteId;                                             // открытая заметка; null — новая, на диске её ещё нет
        List<Note> _notes = new();
        readonly Dictionary<string, int> _carets = new();          // где стоял курсор в каждой заметке
        string _undoPath, _undoId;                                  // последняя удалённая — для «Вернуть»
        List<(string Id, string Text, DateTime Modified)> _sample;  // --snapshot: примеры вместо настоящих заметок

        public bool Pinned => _pinned;
        public string HotkeyText => _hotkey ? "Win+Shift+N" : null;
        public bool NoteOpen => _mode == Mode.Note;
        public bool NoteHasText => NoteOpen && !string.IsNullOrWhiteSpace(Editor.Text);
        public string CurrentId => NoteOpen ? _noteId : null;

        public MainWindow(string snapshotDir = null)
        {
            _snapshotDir = snapshotDir;
            InitializeComponent();

            ShadowFx.Opacity = Theme.ShadowOpacity;
            Theme.Changed += OnThemeChanged;

            _mouseTimer.Tick += (_, _) => OnMouseTick();
            _fsTimer.Tick += (_, _) => CheckFullscreen();
            _saveTimer.Tick += (_, _) => SaveNow();
            _clockTimer.Tick += (_, _) => OnClock();
            _countTimer.Tick += (_, _) => { _countTimer.Stop(); UpdateCount(); };
            _toastTimer.Tick += (_, _) => HideToast();

            Editor.TextChanged += OnTextChanged;
            Editor.PreviewMouseWheel += OnEditorWheel;
            PreviewKeyDown += (_, _) => _typedAt = Environment.TickCount64;
            // открытое контекстное меню (у текста, у строки списка) держит панель, даже если курсор над ним, а не над панелью
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
                new RoutedEventHandler((s, _) => _ctxMenu = s as ContextMenu));
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.ClosedEvent,
                new RoutedEventHandler((s, _) => { if (ReferenceEquals(s, _ctxMenu)) _ctxMenu = null; }));
            Deactivated += (_, _) =>
            {
                _deactivatedAt = Environment.TickCount64;
                SaveNow();
            };

            if (_snapshotDir == null)
            {
                _pinned = Settings.GetInt("Pinned", 0) == 1;
                Editor.FontSize = Math.Clamp(Settings.GetInt("FontSize", DefaultFont), MinFont, MaxFont);
            }
            UpdatePinUI(false);
            UpdateStatus();
        }

        // ===================================================================
        //  Окно
        // ===================================================================

        void OnSourceInitialized(object sender, EventArgs e)
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            int ex = Native.GetWindowLong(_hwnd, Native.GWL_EXSTYLE);
            // не в Alt+Tab и не в панели задач
            ex = (ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW;
            Native.SetWindowLong(_hwnd, Native.GWL_EXSTYLE, ex);
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

            if (_snapshotDir == null)
                _hotkey = Native.RegisterHotKey(_hwnd, HotkeyId, Native.MOD_WIN | Native.MOD_SHIFT | Native.MOD_NOREPEAT, 'N');
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_HOTKEY = 0x0312, WM_DISPLAYCHANGE = 0x007E, WM_SETTINGCHANGE = 0x001A, WM_DPICHANGED = 0x02E0;
            const int WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016;
            switch (msg)
            {
                case WM_HOTKEY:
                    if (wParam.ToInt32() == HotkeyId) { handled = true; Toggle(); }
                    break;
                case WM_DISPLAYCHANGE:
                case WM_SETTINGCHANGE:
                case WM_DPICHANGED:
                    Dispatcher.InvokeAsync(LayoutPanel, DispatcherPriority.Background);
                    break;
                case WM_QUERYENDSESSION:
                case WM_ENDSESSION:
                    SaveNow(); // Windows выключается или перезагружается
                    break;
            }
            return IntPtr.Zero;
        }

        /// <summary>Окно прижато к левому краю рабочей области, панель — по центру по высоте.</summary>
        void LayoutPanel()
        {
            Rect wa = SystemParameters.WorkArea;
            double h = Math.Round(Math.Clamp(wa.Height * PanelShare, Math.Min(MinPanelH, wa.Height - 40), MaxPanelH));
            Panel.Width = PanelW;
            Panel.Height = h;
            Panel.CornerRadius = new CornerRadius(PanelRadius);
            PanelShadow.CornerRadius = new CornerRadius(PanelRadius - 2);
            Width = Gap + PanelW + ShadowRoom;
            Height = h + ShadowRoom * 2;
            if (_snapshotDir != null) { Left = -6000; Top = 0; return; }
            Left = wa.Left;
            Top = Math.Round(wa.Top + (wa.Height - Height) / 2);
        }

        double HiddenX => -(Gap + PanelW + 32);

        /// <summary>Содержимое панели обрезается по скруглённым углам — экраны уезжают «внутрь» карточки.</summary>
        void Body_SizeChanged(object sender, SizeChangedEventArgs e) =>
            Body.Clip = new RectangleGeometry(new Rect(e.NewSize), PanelRadius - 1, PanelRadius - 1);

        async void OnLoaded(object sender, RoutedEventArgs e)
        {
            LayoutPanel();

            // старт: панель за левым краем
            _revealed = false;
            FloatShift.X = HiddenX;
            Floater.Opacity = 0;

            if (_snapshotDir != null) { await RunSnapshots(); return; }

            NoteStore.Prepare();     // перенос старой note.txt, недописанные файлы, пустые заметки, старая корзина
            NoteStore.DailyBackup();
            _today = DateTime.Today;

            // открываем то, что было открыто в прошлый раз
            string last = Settings.GetString("Current", "");
            if (Settings.GetString("Screen", "list") == "note" && NoteStore.Exists(last)) OpenNote(last, animate: false, focus: false);
            else ShowList(animate: false);

            // выезжает на ~3 секунды — видно, где живут заметки и что в них
            await Task.Delay(300);
            Reveal();
            _holdUntil = Environment.TickCount64 + 2600;

            _mouseTimer.Start();
            _fsTimer.Start();
            _clockTimer.Start();
            TrimLater();
        }

        public void Cleanup()
        {
            Theme.Changed -= OnThemeChanged;
            _mouseTimer.Stop();
            _fsTimer.Stop();
            _clockTimer.Stop();
            SaveNow();
            if (_hotkey) Native.UnregisterHotKey(_hwnd, HotkeyId);
        }

        async void TrimLater()
        {
            await Task.Delay(15000);
            try
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Native.EmptyWorkingSet(Process.GetCurrentProcess().Handle);
            }
            catch { }
        }

        void OnThemeChanged() =>
            Anim.To(ShadowFx, System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, Theme.ShadowOpacity, 380, Anim.OutCubic);

        // ===================================================================
        //  Экраны: список ↔ заметка
        // ===================================================================

        /// <summary>Открыть заметку (null — новая). Экран заметки въезжает справа, как в iOS.</summary>
        void OpenNote(string id, bool animate = true, bool focus = true)
        {
            bool wasNote = NoteOpen;
            LeaveNote();
            _noteId = id;
            LoadEditor();
            if (_snapshotDir == null)
            {
                Settings.SetString("Current", id ?? "");
                Settings.SetString("Screen", "note");
            }

            if (wasNote && animate)
            {
                // из заметки сразу в другую (например, «+» прямо в заметке) — лёгкая смена страницы
                Anim.From(NoteShift, TranslateTransform.XProperty, 40, 0, 460, Anim.Spring);
                Anim.From(NotePane, OpacityProperty, 0, 1, 200, Anim.OutCubic);
            }
            else SwitchTo(Mode.Note, animate);

            if (focus) FocusEditor();
        }

        /// <summary>Назад к списку.</summary>
        void ShowList(bool animate = true)
        {
            LeaveNote();
            if (_snapshotDir == null) Settings.SetString("Screen", "list");
            RefreshList();
            SwitchTo(Mode.List, animate);
            if (IsKeyboardFocusWithin) ListScroll.Focus(); // чтобы буквы не уходили в спрятанное поле
        }

        /// <summary>Уходим с заметки: сохраняем; пустую не храним (как в iOS).</summary>
        void LeaveNote()
        {
            if (!NoteOpen) return;
            SaveNow();
            if (_noteId == null) return;
            _carets[_noteId] = Editor.CaretIndex;
            if (_snapshotDir == null && !_readFailed && !_dirty && string.IsNullOrWhiteSpace(Editor.Text))
                NoteStore.DeleteIfEmpty(_noteId);
        }

        void SwitchTo(Mode mode, bool animate)
        {
            _mode = mode;
            bool toNote = mode == Mode.Note;
            FrameworkElement show = toNote ? NotePane : ListPane, hide = toNote ? ListPane : NotePane;
            TranslateTransform showT = toNote ? NoteShift : ListShift, hideT = toNote ? ListShift : NoteShift;

            show.IsHitTestVisible = true;
            hide.IsHitTestVisible = false;

            if (!animate)
            {
                Place(show, showT, 0, 1, Visibility.Visible);
                Place(hide, hideT, 0, 0, Visibility.Hidden);
                return;
            }

            // вперёд (к заметке): она въезжает справа, список чуть уходит влево; назад — наоборот
            if (show.Visibility != Visibility.Visible)
                Place(show, showT, toNote ? PanelW : -PanelW * 0.3, 0, Visibility.Visible);
            Anim.To(showT, TranslateTransform.XProperty, 0, 520, Anim.Spring);
            Anim.To(show, OpacityProperty, 1, toNote ? 160 : 260, Anim.OutCubic);
            Anim.To(hideT, TranslateTransform.XProperty, toNote ? -PanelW * 0.3 : PanelW, 300, Anim.OutCubic);
            Anim.To(hide, OpacityProperty, 0, toNote ? 260 : 200, Anim.OutCubic, 0, () =>
            {
                if (_mode == mode) hide.Visibility = Visibility.Hidden;
            });
        }

        static void Place(UIElement el, TranslateTransform t, double x, double opacity, Visibility v)
        {
            t.BeginAnimation(TranslateTransform.XProperty, null);
            t.X = x;
            el.BeginAnimation(OpacityProperty, null);
            el.Opacity = opacity;
            el.Visibility = v;
        }

        void FocusEditor()
        {
            Editor.Focus();
            Keyboard.Focus(Editor);
        }

        // ===================================================================
        //  Список
        // ===================================================================

        void RefreshList()
        {
            var fresh = _sample != null
                ? _sample.OrderByDescending(s => s.Modified).Select(s => NoteStore.Make(s.Id, s.Text, s.Modified)).ToList()
                : NoteStore.All();

            // строки пересоздаём, только если что-то поменялось — иначе список мигал бы при каждом открытии панели
            if (!SameNotes(fresh, _notes) || NoteList.ItemsSource == null)
            {
                _notes = fresh;
                NoteList.ItemsSource = _notes;
            }
            int n = _notes.Count;
            EmptyList.Visibility = n == 0 ? Visibility.Visible : Visibility.Collapsed;
            ListSubtitle.Text = n == 0 ? "Нет заметок" : $"{n} {Plural(n, "заметка", "заметки", "заметок")}";
        }

        static bool SameNotes(List<Note> a, List<Note> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Id != b[i].Id || a[i].Modified != b[i].Modified || a[i].When != b[i].When ||
                    a[i].Title != b[i].Title || a[i].Preview != b[i].Preview) return false;
            }
            return true;
        }

        static Note NoteOf(object sender) => (sender as FrameworkElement)?.DataContext as Note;

        void Row_Click(object sender, RoutedEventArgs e)
        {
            if (NoteOf(sender) is Note n) OpenNote(n.Id);
        }

        void RowCopy_Click(object sender, RoutedEventArgs e)
        {
            if (NoteOf(sender) is not Note n) return;
            CopyText(_sample != null ? _sample.FirstOrDefault(s => s.Id == n.Id).Text : NoteStore.Load(n.Id, out _));
        }

        void RowDelete_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true; // корзина лежит внутри строки — сама строка открываться не должна
            if (NoteOf(sender) is Note n) DeleteNote(n.Id);
        }

        void Back_Click(object sender, RoutedEventArgs e) => ShowList();

        void New_Click(object sender, RoutedEventArgs e) => NewNote();

        // ===================================================================
        //  Создать, удалить, вернуть
        // ===================================================================

        /// <summary>Новая заметка с курсором в тексте (кнопка «+», Ctrl+N, меню).</summary>
        public void NewNote()
        {
            if (_hiddenFs || _hwnd == IntPtr.Zero) return;
            if (!_revealed)
            {
                TrackForeign();
                Reveal();
                _holdUntil = Environment.TickCount64 + 1500;
            }
            // уже открыта новая пустая — вторую такую же не плодим
            if (!(NoteOpen && _noteId == null && string.IsNullOrWhiteSpace(Editor.Text)))
                OpenNote(null, focus: false);
            TakeForeground();
            FocusEditor();
        }

        /// <summary>Удалить открытую заметку (из меню ⋯).</summary>
        public void DeleteCurrent()
        {
            if (!NoteOpen) return;
            SaveNow();
            if (_noteId == null) { ShowList(); return; } // новая, ни разу не сохранённая — просто закрываем
            DeleteNote(_noteId);
        }

        /// <summary>В корзину + «Вернуть» на 5 секунд.</summary>
        void DeleteNote(string id)
        {
            bool current = NoteOpen && _noteId == id;
            if (current)
            {
                _saveTimer.Stop();
                _dirty = false;
            }

            string trash;
            if (_sample != null)
            {
                _sample.RemoveAll(s => s.Id == id);
                trash = id;
            }
            else trash = NoteStore.Delete(id);
            if (trash == null) return;

            _undoPath = trash;
            _undoId = id;
            if (current)
            {
                _noteId = null;
                ShowList();
            }
            else RefreshList();
            ShowToast();
        }

        void Undo_Click(object sender, RoutedEventArgs e)
        {
            string path = _undoPath, id = _undoId;
            HideToast();
            if (path == null || _sample != null) return;
            NoteStore.Restore(path, id);
            RefreshList();
        }

        void ShowToast()
        {
            _toastTimer.Stop();
            _toastTimer.Start();
            Toast.IsHitTestVisible = true;
            Anim.To(Toast, OpacityProperty, 1, 180, Anim.OutCubic);
            Anim.To(ToastShift, TranslateTransform.YProperty, 0, 560, Anim.Bouncy);
        }

        void HideToast()
        {
            _toastTimer.Stop();
            _undoPath = _undoId = null;
            Toast.IsHitTestVisible = false;
            Anim.To(Toast, OpacityProperty, 0, 200, Anim.OutCubic);
            Anim.To(ToastShift, TranslateTransform.YProperty, 16, 240, Anim.OutCubic);
        }

        public void CopyNote()
        {
            if (NoteOpen) CopyText(Editor.Text);
        }

        static void CopyText(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            try { Clipboard.SetText(s); } catch (Exception ex) { App.Log(ex); }
        }

        // ===================================================================
        //  Заметка: загрузка и сохранение
        // ===================================================================

        /// <summary>Загрузить в поле открытую заметку (_noteId; null — новая пустая).</summary>
        void LoadEditor()
        {
            string text = "";
            DateTime modified = DateTime.MinValue;
            if (_noteId != null && _sample != null)
            {
                var s = _sample.FirstOrDefault(x => x.Id == _noteId);
                text = s.Text ?? "";
                modified = s.Modified;
            }
            else if (_noteId != null) text = NoteStore.Load(_noteId, out modified);

            _readFailed = text == null;
            // не смогли прочитать файл — не даём писать, иначе новый текст затёр бы старый
            Editor.IsReadOnly = _readFailed;
            text ??= "";

            _loading = true;
            Editor.IsUndoEnabled = false; // загрузка не должна попадать в «Отменить»
            Editor.Text = text;
            Editor.IsUndoEnabled = true;
            _loading = false;

            _saveTimer.Stop();
            _dirty = false;
            _saveFailed = false;
            _modified = modified;
            _diskStamp = _noteId != null && _sample == null ? NoteStore.Stamp(_noteId) : DateTime.MinValue;
            Editor.CaretIndex = _noteId != null && _carets.TryGetValue(_noteId, out int c) ? Math.Min(c, text.Length) : text.Length;
            Editor.ScrollToHome();

            UpdatePlaceholder();
            UpdateCount();
            UpdateStatus();
        }

        /// <summary>Файлы поменяли снаружи (например, в Блокноте) — подхватываем, если у нас нет несохранённого.</summary>
        void ReloadIfChangedOnDisk()
        {
            if (_snapshotDir != null) return;
            if (!NoteOpen) { RefreshList(); return; }
            if (_dirty || _noteId == null) return;
            if (!NoteStore.Exists(_noteId)) { ShowList(animate: false); return; } // заметку удалили снаружи
            if (_readFailed || NoteStore.Stamp(_noteId) != _diskStamp)
            {
                _carets[_noteId] = Editor.CaretIndex;
                LoadEditor();
            }
        }

        void OnTextChanged(object sender, TextChangedEventArgs e)
        {
            UpdatePlaceholder();
            if (!_countTimer.IsEnabled) UpdateCount();
            if (_loading) return;

            _dirty = true;
            _modified = DateTime.Now;
            _saveTimer.Stop();
            _saveTimer.Interval = TimeSpan.FromMilliseconds(SaveDelayMs);
            _saveTimer.Start();
            UpdateStatus();
        }

        /// <summary>Записать на диск прямо сейчас (если есть что).</summary>
        public void SaveNow()
        {
            _saveTimer.Stop();
            if (_snapshotDir != null || !_dirty || _readFailed) return;

            string text = Editor.Text;
            if (_noteId == null)
            {
                // новая заметка появляется на диске, только когда в ней есть текст
                if (string.IsNullOrWhiteSpace(text))
                {
                    _dirty = false;
                    _modified = DateTime.MinValue;
                    UpdateStatus();
                    return;
                }
                _noteId = NoteStore.NewId();
                Settings.SetString("Current", _noteId);
            }

            if (NoteStore.Save(_noteId, text))
            {
                _dirty = false;
                _saveFailed = false;
                _diskStamp = NoteStore.Stamp(_noteId);
            }
            else
            {
                _saveFailed = true;
                _saveTimer.Interval = TimeSpan.FromMilliseconds(RetryDelayMs);
                _saveTimer.Start();
            }
            UpdateStatus();
        }

        // ===================================================================
        //  Подписи: статус, счётчик
        // ===================================================================

        void OnClock()
        {
            if (DateTime.Today != _today)
            {
                _today = DateTime.Today;
                NoteStore.DailyBackup();
                RefreshList(); // «14:32» → «Вчера»
            }
            if (!_dirty && !_saveFailed) UpdateStatus();
        }

        void UpdatePlaceholder() =>
            Placeholder.Visibility = Editor.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        void UpdateCount()
        {
            int n = 0;
            foreach (char ch in Editor.Text) if (ch != '\r' && ch != '\n') n++;
            CountText.Text = n == 0 ? "" : $"{n.ToString("N0", Ru)} {Plural(n, "символ", "символа", "символов")}";
        }

        void UpdateStatus()
        {
            if (_readFailed)
            {
                SetBadge(Badge.Error);
                SaveText.Text = "Не получилось открыть файл заметки";
            }
            else if (_saveFailed)
            {
                SetBadge(Badge.Error);
                SaveText.Text = "Не сохранилось — пробую снова";
            }
            else if (_dirty)
            {
                SetBadge(Badge.Pending);
                SaveText.Text = "Изменено";
            }
            else
            {
                SetBadge(Badge.Saved);
                SaveText.Text = _modified == DateTime.MinValue ? "Сохраняется автоматически" : "Сохранено · " + When(_modified);
            }
        }

        static string When(DateTime t)
        {
            var today = DateTime.Today;
            if (t.Date == today) return t.ToString("H:mm", Ru);
            if (t.Date == today.AddDays(-1)) return "вчера, " + t.ToString("H:mm", Ru);
            return t.ToString(t.Year == today.Year ? "d MMMM" : "d MMMM yyyy", Ru);
        }

        static string Plural(int n, string one, string few, string many)
        {
            int n10 = n % 10, n100 = n % 100;
            if (n10 == 1 && n100 != 11) return one;
            if (n10 >= 2 && n10 <= 4 && (n100 < 12 || n100 > 14)) return few;
            return many;
        }

        /// <summary>Значок слева от статуса: точка (печатаешь) → жёлтая галочка с «пружинкой» (сохранено).</summary>
        void SetBadge(Badge b)
        {
            if (b == _badge) return;
            _badge = b;
            switch (b)
            {
                case Badge.Pending:
                    BadgeDot.SetResourceReference(Shape.FillProperty, "Secondary");
                    Anim.To(BadgeGlyph, OpacityProperty, 0, 100, Anim.OutCubic);
                    Anim.To(BadgeScale, ScaleTransform.ScaleXProperty, 0.42, 220, Anim.OutCubic);
                    Anim.To(BadgeScale, ScaleTransform.ScaleYProperty, 0.42, 220, Anim.OutCubic);
                    break;

                case Badge.Saved:
                    BadgeDot.SetResourceReference(Shape.FillProperty, "Accent");
                    BadgeGlyph.FontFamily = (FontFamily)FindResource("Icons");
                    BadgeGlyph.Text = ""; // галочка
                    BadgeGlyph.SetResourceReference(TextBlock.ForegroundProperty, "OnAccent");
                    Anim.To(BadgeGlyph, OpacityProperty, 1, 200, Anim.OutCubic, 60);
                    Anim.To(BadgeScale, ScaleTransform.ScaleXProperty, 1, 560, Anim.Bouncy);
                    Anim.To(BadgeScale, ScaleTransform.ScaleYProperty, 1, 560, Anim.Bouncy);
                    break;

                case Badge.Error:
                    BadgeDot.Fill = ErrorBrush;
                    BadgeGlyph.FontFamily = new FontFamily("Segoe UI");
                    BadgeGlyph.Text = "!";
                    BadgeGlyph.Foreground = Brushes.White;
                    Anim.To(BadgeGlyph, OpacityProperty, 1, 160, Anim.OutCubic);
                    Anim.To(BadgeScale, ScaleTransform.ScaleXProperty, 1, 560, Anim.Bouncy);
                    Anim.To(BadgeScale, ScaleTransform.ScaleYProperty, 1, 560, Anim.Bouncy);
                    break;
            }
        }

        void PopBadge()
        {
            Anim.From(BadgeScale, ScaleTransform.ScaleXProperty, 0.6, 1, 560, Anim.Bouncy);
            Anim.From(BadgeScale, ScaleTransform.ScaleYProperty, 0.6, 1, 560, Anim.Bouncy);
        }

        // ===================================================================
        //  Клавиши и колесо
        // ===================================================================

        void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                HideAndReturn();
                return;
            }
            if (e.Key == Key.System && e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt && NoteOpen)
            {
                e.Handled = true; // Alt+← — к списку
                ShowList();
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            switch (e.Key)
            {
                case Key.N:
                    e.Handled = true;
                    NewNote();
                    break;
                case Key.S:
                    e.Handled = true;
                    SaveNow();
                    if (NoteOpen) PopBadge();
                    break;
                case Key.OemPlus:
                case Key.Add:
                    e.Handled = true;
                    Zoom(+1);
                    break;
                case Key.OemMinus:
                case Key.Subtract:
                    e.Handled = true;
                    Zoom(-1);
                    break;
                case Key.D0:
                case Key.NumPad0:
                    e.Handled = true;
                    Zoom(0);
                    break;
            }
        }

        void OnEditorWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            e.Handled = true;
            Zoom(e.Delta > 0 ? +1 : -1);
        }

        /// <summary>Размер текста: +1 / −1 / 0 — по умолчанию. Запоминается.</summary>
        void Zoom(int step)
        {
            int size = step == 0 ? DefaultFont : Math.Clamp((int)Math.Round(Editor.FontSize) + step, MinFont, MaxFont);
            Editor.FontSize = size;
            if (_snapshotDir == null) Settings.SetInt("FontSize", size);
            CountText.Text = $"Размер текста: {size}";
            _countTimer.Stop();
            _countTimer.Start();
        }

        // ===================================================================
        //  Кнопки шапки
        // ===================================================================

        void Pin_Click(object sender, RoutedEventArgs e) => SetPinned(!_pinned);

        public void SetPinned(bool on)
        {
            _pinned = on;
            if (_snapshotDir == null) Settings.SetInt("Pinned", on ? 1 : 0);
            UpdatePinUI(true);
            if (on) Reveal();
        }

        /// <summary>Значок булавки в шапке виден, только пока панель закреплена — лишнего на экране нет.</summary>
        void UpdatePinUI(bool animate)
        {
            PinBtn.Visibility = _pinned ? Visibility.Visible : Visibility.Collapsed;
            if (animate && _pinned)
            {
                Anim.From(PinScale, ScaleTransform.ScaleXProperty, 0.4, 1, 520, Anim.Bouncy);
                Anim.From(PinScale, ScaleTransform.ScaleYProperty, 0.4, 1, 520, Anim.Bouncy);
            }
        }

        void More_Click(object sender, RoutedEventArgs e) => (Application.Current as App)?.ShowMenu(MoreBtn);

        void Header_RightClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            (Application.Current as App)?.ShowMenu();
        }

        /// <summary>
        /// Панель по-настоящему в фокусе (активное окно Windows). WPF-овский IsActive для этого не годится:
        /// он бывает true, когда Windows не дала окну фокус (например, на экране блокировки), — и панель не пряталась.
        /// </summary>
        bool HasFocus => _hwnd != IntPtr.Zero && Native.GetForegroundWindow() == _hwnd;

        /// <summary>Сделать окно активным перед открытием меню — тогда меню закрывается кликом мимо.</summary>
        public void TakeForeground()
        {
            if (_hwnd == IntPtr.Zero || HasFocus) return;
            TrackForeign();
            Native.SetForegroundWindow(_hwnd);
        }

        /// <summary>Меню закрылось. Если его открывали из трея при спрятанной панели — возвращаем фокус,
        /// чтобы набранный дальше текст не уходил в невидимую заметку. После обработки пункта меню
        /// (он мог как раз открыть панель), поэтому с низким приоритетом.</summary>
        public void AfterMenu() =>
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!_revealed && HasFocus) ReleaseFocus();
            }));

        // ===================================================================
        //  Показать / спрятать
        // ===================================================================

        /// <summary>Открыть панель и сразу дать фокус (трей, Win+Shift+N, повторный запуск).</summary>
        public void OpenForTyping()
        {
            if (_hiddenFs || _hwnd == IntPtr.Zero) return;
            TrackForeign();
            Reveal();
            _holdUntil = Environment.TickCount64 + 1500; // если Windows не отдаст фокус — панель всё равно не исчезнет сразу
            Activate();
            Native.SetForegroundWindow(_hwnd);
            if (NoteOpen) FocusEditor();
            else ListScroll.Focus();
        }

        /// <summary>Открыта и в фокусе — прячем и возвращаем фокус; иначе открываем.</summary>
        public void Toggle()
        {
            bool wasActive = HasFocus || Environment.TickCount64 - _deactivatedAt < 500; // клик по трею снимает фокус чуть раньше
            if (_revealed && wasActive) HideAndReturn();
            else OpenForTyping();
        }

        /// <summary>Показать на пару секунд (например, чтобы было видно новую тему).</summary>
        public void Peek()
        {
            if (_hiddenFs || _snapshotDir != null) return;
            Reveal();
            _holdUntil = Environment.TickCount64 + 1600;
        }

        void HideAndReturn()
        {
            SaveNow();
            if (HasFocus) ReleaseFocus();
            if (!_pinned) Conceal();
        }

        /// <summary>Вернуть фокус окну, в котором человек был до заметки.</summary>
        void ReleaseFocus()
        {
            IntPtr target = _lastForeign;
            if (target == IntPtr.Zero || !Native.IsWindow(target) || !Native.IsWindowVisible(target))
                target = Native.FindWindow("Shell_TrayWnd", null);
            if (target == IntPtr.Zero || !Native.SetForegroundWindow(target))
                Keyboard.ClearFocus(); // хотя бы не печатать в спрятанную панель
        }

        /// <summary>Запоминаем последнее «чужое» активное окно — туда вернём фокус по Esc.</summary>
        void TrackForeign()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == _hwnd || fg == _lastForeign || Native.IsOwnProcess(fg)) return;
            switch (Native.ClassName(fg))
            {
                case "Shell_TrayWnd":
                case "Shell_SecondaryTrayWnd":
                case "NotifyIconOverflowWindow":
                case "TopLevelWindowForOverflowXamlIsland":
                case "Windows.UI.Core.CoreWindow":
                case "XamlExplorerHostIslandWindow":
                    return;
            }
            _lastForeign = fg;
        }

        void OnMouseTick()
        {
            if (_hiddenFs || _hwnd == IntPtr.Zero) return;
            TrackForeign();
            if (!Native.GetCursorPos(out var pt) || !Native.GetWindowBounds(_hwnd, out var wr)) return;

            var dpi = VisualTreeHelper.GetDpi(this);
            double sx = dpi.DpiScaleX, sy = dpi.DpiScaleY;
            double midY = (wr.Top + wr.Bottom) / 2.0;
            double dy = Math.Abs(pt.Y - midY);
            long now = Environment.TickCount64;
            bool over, near = false;

            if (_revealed)
            {
                // панель на виду — держим, пока курсор над ней или в щели у края (с запасом, чтобы не мигало)
                double pad = 10;
                over = pt.X >= wr.Left - 2 && pt.X <= wr.Left + (Gap + PanelW + pad) * sx &&
                       dy <= (Panel.ActualHeight / 2 + pad) * sy;
            }
            else
            {
                // панель спрятана — выезжает, только если навести курсор на саму ручку у края
                double half = (Handle.ActualHeight / 2 + HandlePad) * sy;
                over = pt.X >= wr.Left - 2 && pt.X <= wr.Left + (Handle.Margin.Left + Handle.ActualWidth + HandlePad) * sx && dy <= half;
                near = pt.X >= wr.Left - 2 && pt.X <= wr.Left + 70 * sx && dy <= half + 90 * sy;
            }
            SetHandleNear(near || (over && !_revealed));

            // курсор далеко — проверяем реже, рядом — чаще (быстрая реакция, почти ноль нагрузки)
            var iv = TimeSpan.FromMilliseconds(_revealed || near ? 40 : 150);
            if (_mouseTimer.Interval != iv) _mouseTimer.Interval = iv;

            if (_revealed)
            {
                if (over) _mouseVisited = true;
                // Увёл курсор с панели — она прячется, даже если в ней фокус.
                // Фокус держит её, только пока мышь сюда ещё не заходила (открыли с клавиатуры или из трея)
                // или пока ты печатаешь — чтобы буквы не улетели в чужое окно.
                bool typing = HasFocus && (!_mouseVisited || now - _typedAt < TypingGraceMs);
                bool menu = App.MenuOpen || _ctxMenu?.IsOpen == true;
                bool keep = over || _pinned || typing || menu || Mouse.Captured != null || now < _holdUntil;
                if (keep) _leaveSince = 0;
                else if (_leaveSince == 0) _leaveSince = now;
                else if (now - _leaveSince >= ConcealDelayMs) Conceal();
            }
            else if (over)
            {
                // маленькая задержка: случайный пролёт курсора по краю не открывает панель
                if (_nearSince == 0) _nearSince = now;
                else if (now - _nearSince >= RevealDelayMs) Reveal();
            }
            else _nearSince = 0;
        }

        void SetHandleNear(bool near)
        {
            if (near == _handleNear) return;
            _handleNear = near;
            Anim.To(Handle, WidthProperty, near ? HandleNearW : HandleW, 360, Anim.Spring);
            Anim.To(Handle, HeightProperty, near ? HandleNearH : HandleH, 460, Anim.Bouncy);
        }

        void Reveal()
        {
            _nearSince = 0;
            _leaveSince = 0;
            if (_revealed) return;
            _revealed = true;
            _mouseVisited = false;

            ReloadIfChangedOnDisk();
            UpdateStatus();

            Native.SetClickThrough(_hwnd, false);
            Native.BringToTopmost(_hwnd); // выезжая, панель всегда оказывается поверх всех окон
            Anim.To(FloatShift, TranslateTransform.XProperty, 0, 640, Anim.Bouncy);
            Anim.To(Floater, OpacityProperty, 1, 200, Anim.OutCubic);
            Anim.To(Handle, OpacityProperty, 0, 120, Anim.OutCubic);
        }

        void Conceal()
        {
            _leaveSince = 0;
            if (!_revealed) return;
            _revealed = false;

            SaveNow();
            if (HasFocus) ReleaseFocus();

            Native.SetClickThrough(_hwnd, true); // клики проходят к окнам под панелью
            Anim.To(FloatShift, TranslateTransform.XProperty, HiddenX, 300, Anim.OutCubic);
            Anim.To(Floater, OpacityProperty, 0, 240, Anim.OutCubic);
            Anim.To(Handle, OpacityProperty, 1, 260, Anim.OutCubic, 160);
        }

        // ===================================================================
        //  Полноэкранные приложения
        // ===================================================================

        void CheckFullscreen()
        {
            bool fs = Native.IsForegroundFullscreen(_hwnd);
            if (fs != _hiddenFs)
            {
                _hiddenFs = fs;
                ApplyHidden();
            }

            KeepOnTop();
        }

        // ===================================================================
        //  Поверх всех окон
        // ===================================================================

        const int RaiseLimit = 5;           // столько раз за RaiseWindowMs подряд поднимаемся над чужим «поверх всех» окном,
        const int RaiseWindowMs = 20000;    // дальше — значит, другая программа тоже лезет наверх: не воюем с ней
        const int RaisePauseMs = 60000;     // (мигало бы), а ждём минуту; при наведении панель всё равно встанет наверх
        int _raiseCount;
        long _raiseSince, _raisePauseUntil;

        /// <summary>
        /// Раз в секунду: полоска у края (или открытая панель) должна быть поверх всех окон.
        /// Накрыло обычное окно или другое окно «поверх всех» легло на неё сверху — поднимаемся обратно, фокус не трогаем.
        /// </summary>
        void KeepOnTop()
        {
            if (_hiddenFs || !IsVisible || _hwnd == IntPtr.Zero) return;
            if (App.MenuOpen || _ctxMenu?.IsOpen == true) return; // открытое меню лежит над панелью — не накрываем его

            var cover = Native.CoveredBy(_hwnd, VisibleArea());
            if (cover == Native.Cover.None) return;

            long now = Environment.TickCount64;
            if (cover == Native.Cover.Topmost)
            {
                if (now < _raisePauseUntil) return;
                if (now - _raiseSince > RaiseWindowMs) { _raiseSince = now; _raiseCount = 0; }
                if (++_raiseCount > RaiseLimit) { _raisePauseUntil = now + RaisePauseMs; return; }
            }
            Native.BringToTopmost(_hwnd);
        }

        /// <summary>Видимая часть в пикселях экрана: открытая панель или полоска у края.</summary>
        Native.RECT VisibleArea()
        {
            FrameworkElement el = _revealed ? Panel : Handle;
            try
            {
                if (el.ActualWidth <= 0 || PresentationSource.FromVisual(el) == null) return default;
                Point a = el.PointToScreen(new Point(0, 0)), b = el.PointToScreen(new Point(el.ActualWidth, el.ActualHeight));
                return new Native.RECT
                {
                    Left = (int)Math.Floor(Math.Min(a.X, b.X)),
                    Top = (int)Math.Floor(Math.Min(a.Y, b.Y)),
                    Right = (int)Math.Ceiling(Math.Max(a.X, b.X)),
                    Bottom = (int)Math.Ceiling(Math.Max(a.Y, b.Y)),
                };
            }
            catch (InvalidOperationException) { return default; }
        }

        void ApplyHidden()
        {
            if (_hiddenFs)
            {
                SaveNow();
                if (_revealed && !_pinned) Conceal();
                Stage.IsHitTestVisible = false;
                // полностью убираем окно, чтобы не мешать играм и видео
                Anim.To(Stage, OpacityProperty, 0, 220, Anim.OutCubic, 0, () => { if (_hiddenFs) Hide(); });
            }
            else
            {
                if (!IsVisible) Show();
                Native.BringToTopmost(_hwnd);
                Stage.IsHitTestVisible = true;
                Anim.To(Stage, OpacityProperty, 1, 280, Anim.OutCubic);
            }
        }

        static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        // ===================================================================
        //  --snapshot: отрисовка состояний в PNG (для проверки дизайна, настоящие заметки не трогает)
        // ===================================================================

        async Task RunSnapshots()
        {
            Directory.CreateDirectory(_snapshotDir);
            Theme.Set(false, save: false);

            var now = DateTime.Now;
            _sample = new()
            {
                ("a", "Купить продукты\nмолоко, хлеб, кофе и сыр", now.AddMinutes(-12)),
                ("b", "Позвонить маме в 19:00\nспросить про выходные", now.AddHours(-3)),
                ("c", "Идеи для проекта\n\n— виджет заметок у левого края\n— тёмная и светлая тема\n— автосохранение и автозапуск\n\n" +
                      "Сделать красиво и минималистично: ничего лишнего, только текст.", now.AddDays(-1)),
                ("d", "Оплатить интернет до 15 числа", now.AddDays(-3)),
                ("e", "Посылка на почте\nкод получения 4821", now.AddDays(-9)),
            };

            ShowList(animate: false);
            Reveal();
            await Shot("1-list-dark");

            OpenNote("c", focus: false);
            await Shot("2-note-dark");

            _pinned = true;
            UpdatePinUI(false);
            _dirty = true;
            UpdateStatus();
            await Shot("3-note-dark-pinned-typing");
            _pinned = false;
            UpdatePinUI(false);
            _dirty = false;
            UpdateStatus();

            Theme.Set(true, save: false);
            await Shot("4-note-light");

            ShowList();
            await Shot("5-list-light");

            DeleteNote("d");
            await Shot("6-list-light-deleted");
            HideToast();

            OpenNote(null, focus: false);
            await Shot("7-new-light");

            Theme.Set(false, save: false);
            _sample.Clear();
            ShowList();
            await Shot("8-list-empty-dark");

            Conceal();
            await Shot("9-hidden");
            SetHandleNear(true);
            await Shot("10-hidden-near");

            Application.Current.Shutdown();
        }

        async Task Shot(string name)
        {
            await Task.Delay(1200);
            int w = (int)ActualWidth, h = (int)ActualHeight;
            var rtb = new RenderTargetBitmap(w * 2, h * 2, 192, 192, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x3B, 0x4A, 0x7A), Color.FromRgb(0x9A, 0x7B, 0xB8), 35),
                                 null, new Rect(0, 0, w, h));
            rtb.Render(dv);
            rtb.Render(Stage);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(System.IO.Path.Combine(_snapshotDir, name + ".png"));
            enc.Save(fs);
        }
    }
}
