using System;
using System.Windows;
using System.Windows.Media;
using WinNotes.Controls;

namespace WinNotes
{
    /// <summary>
    /// Тёмная / светлая тема. Все цвета лежат в ресурсах приложения (DynamicResource),
    /// при смене темы кисти не пересоздаются, а плавно перетекают в новый цвет.
    /// Выбор хранится в HKCU\Software\WinNotes\Theme.
    /// </summary>
    internal static class Theme
    {
        const double FadeMs = 380;

        public static bool IsLight { get; private set; }
        public static event Action Changed;

        // ключ ресурса → цвет в тёмной и светлой теме (ARGB)
        static readonly (string Key, uint Dark, uint Light)[] Palette =
        {
            ("PanelBg",       0xFF000000, 0xFFFFFFFF),
            ("PanelStroke",   0x2BFFFFFF, 0x1A000000),
            ("Fg",            0xFFFFFFFF, 0xFF1C1C1E),
            ("Secondary",     0xFF98989F, 0xFF6E6E73),
            ("Tertiary",      0xFF5E5E63, 0xFFAEAEB2),
            ("Accent",        0xFFFFD60A, 0xFFE8A800),
            ("OnAccent",      0xFF000000, 0xFFFFFFFF),
            ("ScrollThumb",   0x59FFFFFF, 0x47000000),
            ("HandleBg",      0xC8000000, 0xEBFFFFFF),
            ("HandleStroke",  0x73FFFFFF, 0x47000000),
            ("MenuBg",        0xF51C1C1E, 0xF7FBFBFD),
            ("MenuStroke",    0x26FFFFFF, 0x1A000000),
            ("MenuFg",        0xFFF2F2F7, 0xFF1C1C1E),
            ("MenuHover",     0x26FFFFFF, 0x12000000),
            ("MenuSep",       0x22FFFFFF, 0x17000000),
            ("TipBg",         0xF52C2C2E, 0xF7FFFFFF),
            ("ToastBg",       0xFF2C2C2E, 0xFF1C1C1E),   // «Заметка удалена · Вернуть» — тёмная таблетка в обеих темах
            ("ToastFg",       0xFFF2F2F7, 0xFFF2F2F7),
        };

        public static double ShadowOpacity => IsLight ? 0.20 : 0.55;

        /// <summary>Загрузить сохранённую тему и положить кисти в ресурсы. Вызывать до создания окон.</summary>
        public static void Init()
        {
            IsLight = Settings.GetString("Theme", "dark") == "light";
            Apply(false);
        }

        /// <param name="save">false — только показать (для --snapshot), выбор пользователя не трогать.</param>
        public static void Set(bool light, bool save = true)
        {
            if (light == IsLight) return;
            IsLight = light;
            if (save) Settings.SetString("Theme", light ? "light" : "dark");
            Apply(true);
        }

        static void Apply(bool animate)
        {
            var res = Application.Current.Resources;
            foreach (var p in Palette)
            {
                var c = C(IsLight ? p.Light : p.Dark);
                if (animate && res[p.Key] is SolidColorBrush b && !b.IsFrozen) Anim.Tint(b, c, FadeMs);
                else res[p.Key] = new SolidColorBrush(c);
            }
            Changed?.Invoke();
        }

        static Color C(uint argb) =>
            Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    }
}
