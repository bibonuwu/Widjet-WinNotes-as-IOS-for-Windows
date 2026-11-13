using System;
using Microsoft.Win32;

namespace WinNotes
{
    /// <summary>Мелкие настройки (тема, закрепление, размер шрифта…) — в HKCU\Software\WinNotes.</summary>
    internal static class Settings
    {
        const string Key = @"Software\WinNotes";

        public static int GetInt(string name, int fallback)
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(Key);
                return k?.GetValue(name) is int v ? v : fallback;
            }
            catch { return fallback; }
        }

        public static void SetInt(string name, int value)
        {
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(Key);
                k.SetValue(name, value, RegistryValueKind.DWord);
            }
            catch (Exception ex) { App.Log(ex); }
        }

        public static string GetString(string name, string fallback)
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(Key);
                return k?.GetValue(name) as string ?? fallback;
            }
            catch { return fallback; }
        }

        public static void SetString(string name, string value)
        {
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(Key);
                k.SetValue(name, value, RegistryValueKind.String);
            }
            catch (Exception ex) { App.Log(ex); }
        }
    }
}
