using System;
using System.Drawing;
using System.IO;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace WinNotes
{
    /// <summary>Автозапуск через HKCU\...\Run (без прав администратора).</summary>
    internal static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        // сюда Windows пишет «отключено» из Диспетчера задач / Параметров: пока флаг стоит, запись в Run не запускается
        const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        const string Name = "WinNotes";

        static string Command => $"\"{Environment.ProcessPath}\"";

        /// <summary>Запись есть и Windows её не отключила — то есть программа реально запустится при входе.</summary>
        public static bool IsEnabled
        {
            get
            {
                try
                {
                    using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                    if (!(k?.GetValue(Name) is string cmd) || cmd.Length == 0) return false;
                    using var a = Registry.CurrentUser.OpenSubKey(ApprovedKey);
                    // первый байт: чётный — включено, нечётный — отключено пользователем
                    return !(a?.GetValue(Name) is byte[] flag && flag.Length > 0 && (flag[0] & 1) != 0);
                }
                catch { return false; }
            }
        }

        public static void Set(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(Name, Command, RegistryValueKind.String);
                    else k.DeleteValue(Name, false);
                }
                // снимаем «отключено», иначе запись в Run была бы, а запуска — нет
                using var a = Registry.CurrentUser.OpenSubKey(ApprovedKey, true);
                a?.DeleteValue(Name, false);
            }
            catch (Exception ex) { App.Log(ex); }
        }

        /// <summary>Самый первый запуск — сразу включаем автозапуск (потом его можно выключить в меню).</summary>
        public static void EnableOnFirstRun()
        {
            if (Settings.GetInt("AutostartInit", 0) == 1) return;
            Settings.SetInt("AutostartInit", 1);
            Set(true);
        }

        /// <summary>Автозапуск включён, но ведёт на файл, которого уже нет (программу перенесли) — переписываем на текущий путь.</summary>
        public static void Repair()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
                if (!(k?.GetValue(Name) is string cmd)) return;
                cmd = cmd.Trim();
                int end = cmd.StartsWith("\"") ? cmd.IndexOf('"', 1) : -1;
                string path = end > 0 ? cmd.Substring(1, end - 1) : cmd;
                if (!File.Exists(path)) k.SetValue(Name, Command, RegistryValueKind.String);
            }
            catch (Exception ex) { App.Log(ex); }
        }
    }

    /// <summary>Иконка в трее — та же, что у exe, нужного под экран размера.</summary>
    internal static class TrayIcon
    {
        public static Icon Create()
        {
            try
            {
                var info = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/WinNotes.ico"));
                using var s = info.Stream;
                return new Icon(s, Forms.SystemInformation.SmallIconSize);
            }
            catch (Exception ex)
            {
                App.Log(ex);
                return (Icon)SystemIcons.Application.Clone();
            }
        }
    }
}
