using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace WinNotes
{
    /// <summary>Строка в списке заметок.</summary>
    public sealed class Note
    {
        public string Id { get; init; }
        public DateTime Modified { get; init; }
        /// <summary>Первая непустая строка текста.</summary>
        public string Title { get; init; }
        /// <summary>Продолжение текста одной строкой.</summary>
        public string Preview { get; init; }
        /// <summary>«14:32», «Вчера», «Понедельник», «3 ноября».</summary>
        public string When { get; init; }
        public string Tail => string.IsNullOrEmpty(Preview) ? "" : "   " + Preview;
    }

    /// <summary>
    /// Каждая заметка — обычный текстовый файл в %LOCALAPPDATA%\WinNotes\notes\ (UTF-8, открывается Блокнотом).
    /// Запись атомарная: сначала &lt;id&gt;.txt.tmp со сбросом на диск, потом подмена одним действием —
    /// даже если выключить питание посреди записи, остаётся либо старый, либо новый текст целиком.
    /// Удалённые заметки 30 дней лежат в trash\, раз в день все заметки копируются в backups\ГГГГ-ММ-ДД\ (хранятся 14 дней).
    /// </summary>
    internal static class NoteStore
    {
        const int KeepBackups = 14, KeepTrashDays = 30;
        static readonly Encoding Utf8 = new UTF8Encoding(false);
        static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static readonly string Dir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinNotes");
        public static readonly string NotesDir = Path.Combine(Dir, "notes");
        static readonly string TrashDir = Path.Combine(Dir, "trash");
        static readonly string BackupDir = Path.Combine(Dir, "backups");

        // заголовок и превью по файлам — чтобы не перечитывать все заметки при каждом открытии панели
        static readonly Dictionary<string, (DateTime Stamp, long Length, string Title, string Preview)> Cache = new();

        static string PathOf(string id) => Path.Combine(NotesDir, id + ".txt");
        static string TempOf(string id) => PathOf(id) + ".tmp";
        static bool IsTxt(string path) => string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase);

        public static bool Exists(string id) => !string.IsNullOrEmpty(id) && File.Exists(PathOf(id));

        public static string NewId() => UniqueId(DateTime.Now);

        static string UniqueId(DateTime t)
        {
            string id = t.ToString("yyyyMMdd-HHmmss-fff", Inv), baseId = id;
            for (int i = 2; File.Exists(PathOf(id)) || File.Exists(TempOf(id)); i++) id = $"{baseId}-{i}";
            return id;
        }

        // ===================================================================
        //  Список
        // ===================================================================

        /// <summary>Все заметки, свежие сверху.</summary>
        public static List<Note> All()
        {
            var list = new List<Note>();
            try
            {
                if (!Directory.Exists(NotesDir)) return list;
                foreach (var f in new DirectoryInfo(NotesDir).EnumerateFiles("*.txt"))
                {
                    if (!IsTxt(f.Name)) continue;
                    string id = Path.GetFileNameWithoutExtension(f.Name);
                    if (!Cache.TryGetValue(id, out var c) || c.Stamp != f.LastWriteTimeUtc || c.Length != f.Length)
                    {
                        string text = TryRead(f.FullName);
                        var (title, preview) = Summarize(text ?? "");
                        c = (f.LastWriteTimeUtc, f.Length, title, preview);
                        if (text != null) Cache[id] = c;
                    }
                    list.Add(new Note { Id = id, Modified = f.LastWriteTime, Title = c.Title, Preview = c.Preview, When = FormatWhen(f.LastWriteTime) });
                }
            }
            catch (Exception ex) { App.Log(ex); }
            list.Sort((a, b) => b.Modified.CompareTo(a.Modified));
            return list;
        }

        public static Note Make(string id, string text, DateTime modified)
        {
            var (title, preview) = Summarize(text);
            return new Note { Id = id, Modified = modified, Title = title, Preview = preview, When = FormatWhen(modified) };
        }

        /// <summary>Заголовок — первая непустая строка, превью — следующие строки одной строкой.</summary>
        static (string Title, string Preview) Summarize(string text)
        {
            string title = null;
            var sb = new StringBuilder();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (title == null) { title = line; continue; }
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(line);
                if (sb.Length > 160) break;
            }
            return (Clip(title ?? "Новая заметка", 120), Clip(sb.ToString(), 160));
        }

        static string Clip(string s, int max) => s.Length <= max ? s : s.Substring(0, max);

        public static string FormatWhen(DateTime t)
        {
            var today = DateTime.Today;
            if (t.Date == today) return t.ToString("H:mm", Ru);
            if (t.Date == today.AddDays(-1)) return "Вчера";
            if (t.Date > today.AddDays(-7))
            {
                string d = t.ToString("dddd", Ru);
                return char.ToUpper(d[0], Ru) + d.Substring(1);
            }
            return t.ToString(t.Year == today.Year ? "d MMMM" : "d MMMM yyyy", Ru);
        }

        static string TryRead(string path)
        {
            try { return File.ReadAllText(path, Encoding.UTF8); }
            catch { return null; }
        }

        // ===================================================================
        //  Одна заметка
        // ===================================================================

        /// <summary>Текст заметки; "" — файла нет; null — файл есть, но прочитать не удалось.</summary>
        public static string Load(string id, out DateTime modified)
        {
            modified = DateTime.MinValue;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // .tmp без основного файла бывает, только если самая первая запись оборвалась
                    string path = File.Exists(PathOf(id)) ? PathOf(id) : File.Exists(TempOf(id)) ? TempOf(id) : null;
                    if (path == null) return "";
                    modified = File.GetLastWriteTime(path);
                    return File.ReadAllText(path, Encoding.UTF8);
                }
                catch (Exception) when (attempt < 4)
                {
                    Thread.Sleep(150); // файл мог на миг занять антивирус или синхронизация
                }
                catch (Exception ex)
                {
                    App.Log(ex);
                    return null;
                }
            }
        }

        public static bool Save(string id, string text)
        {
            try
            {
                Directory.CreateDirectory(NotesDir);
                byte[] data = Utf8.GetBytes(text ?? "");
                using (var fs = new FileStream(TempOf(id), FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(data, 0, data.Length);
                    fs.Flush(true);
                }
                File.Move(TempOf(id), PathOf(id), true);
                return true;
            }
            catch (Exception ex)
            {
                App.Log(ex);
                return false;
            }
        }

        /// <summary>Время последней записи файла (UTC) — чтобы заметить, что его поменяли снаружи.</summary>
        public static DateTime Stamp(string id)
        {
            try { return File.Exists(PathOf(id)) ? File.GetLastWriteTimeUtc(PathOf(id)) : DateTime.MinValue; }
            catch { return DateTime.MinValue; }
        }

        /// <summary>В корзину (не насовсем). Возвращает путь в корзине — для «Вернуть»; null — не вышло.</summary>
        public static string Delete(string id)
        {
            try
            {
                if (!File.Exists(PathOf(id))) return null;
                Cache.Remove(id);
                return MoveToTrash(PathOf(id), id);
            }
            catch (Exception ex)
            {
                App.Log(ex);
                return null;
            }
        }

        /// <summary>Вернуть из корзины. Дата файла сохраняется — заметка встаёт на прежнее место в списке.</summary>
        public static string Restore(string trashPath, string id)
        {
            try
            {
                if (!File.Exists(trashPath)) return null;
                Directory.CreateDirectory(NotesDir);
                if (File.Exists(PathOf(id))) id = UniqueId(DateTime.Now);
                File.Move(trashPath, PathOf(id));
                return id;
            }
            catch (Exception ex)
            {
                App.Log(ex);
                return null;
            }
        }

        /// <summary>Пустую заметку не храним (как в iOS) — удаляем насовсем, но только если на диске правда пусто.</summary>
        public static void DeleteIfEmpty(string id)
        {
            try
            {
                string p = PathOf(id);
                if (File.Exists(p) && string.IsNullOrWhiteSpace(File.ReadAllText(p, Encoding.UTF8)))
                {
                    File.Delete(p);
                    Cache.Remove(id);
                }
            }
            catch (Exception ex) { App.Log(ex); }
        }

        static string MoveToTrash(string src, string id)
        {
            Directory.CreateDirectory(TrashDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", Inv); // по этой метке корзина чистится через 30 дней
            string dst = Path.Combine(TrashDir, $"{stamp}~{id}.txt");
            for (int i = 2; File.Exists(dst); i++) dst = Path.Combine(TrashDir, $"{stamp}~{id}-{i}.txt");
            File.Move(src, dst);
            return dst;
        }

        // ===================================================================
        //  Обслуживание
        // ===================================================================

        /// <summary>При запуске: перенос старой единственной заметки, недописанные файлы, пустые заметки, старая корзина.</summary>
        public static void Prepare()
        {
            try { Directory.CreateDirectory(NotesDir); }
            catch (Exception ex) { App.Log(ex); return; }
            MigrateLegacy();
            RecoverTemp();
            DeleteEmptyNotes();
            PurgeTrash();
        }

        /// <summary>Раньше заметка была одна — WinNotes\note.txt. Переносим её в notes\ как обычную заметку.</summary>
        static void MigrateLegacy()
        {
            string legacy = Path.Combine(Dir, "note.txt"), tmp = legacy + ".tmp", legacyText = null;
            foreach (string src in new[] { legacy, tmp })
            {
                try
                {
                    if (!File.Exists(src)) continue;
                    string text = File.ReadAllText(src, Encoding.UTF8);
                    if (string.IsNullOrWhiteSpace(text) || text == legacyText) { File.Delete(src); continue; }
                    File.Move(src, PathOf(UniqueId(File.GetLastWriteTime(src))));
                    legacyText ??= text;
                }
                catch (Exception ex) { App.Log(ex); }
            }
        }

        static void RecoverTemp()
        {
            foreach (string tmp in Directory.GetFiles(NotesDir, "*.txt.tmp"))
            {
                try
                {
                    string main = tmp.Substring(0, tmp.Length - 4);
                    if (!File.Exists(main)) File.Move(tmp, main);                          // первая запись оборвалась — берём что есть
                    else MoveToTrash(tmp, Path.GetFileNameWithoutExtension(main) + "-tmp"); // недописанный черновик — не удаляем, в корзину
                }
                catch (Exception ex) { App.Log(ex); }
            }
        }

        static void DeleteEmptyNotes()
        {
            foreach (string f in Directory.GetFiles(NotesDir, "*.txt"))
            {
                try
                {
                    if (IsTxt(f) && new FileInfo(f).Length <= 64 && string.IsNullOrWhiteSpace(File.ReadAllText(f, Encoding.UTF8)))
                        File.Delete(f);
                }
                catch { }
            }
        }

        static void PurgeTrash()
        {
            try
            {
                if (!Directory.Exists(TrashDir)) return;
                var limit = DateTime.Now.AddDays(-KeepTrashDays);
                foreach (string f in Directory.GetFiles(TrashDir))
                {
                    string name = Path.GetFileName(f);
                    if (name.Length >= 15 && DateTime.TryParseExact(name.Substring(0, 15), "yyyyMMdd-HHmmss", Inv, DateTimeStyles.None, out var when) && when < limit)
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
            }
            catch (Exception ex) { App.Log(ex); }
        }

        /// <summary>Раз в день — копия всех заметок в backups\ГГГГ-ММ-ДД\; хранятся последние 14 дней.</summary>
        public static void DailyBackup()
        {
            try
            {
                if (!Directory.Exists(NotesDir)) return;
                var files = Array.FindAll(Directory.GetFiles(NotesDir, "*.txt"), IsTxt);
                if (files.Length == 0) return;

                Directory.CreateDirectory(BackupDir);
                string day = Path.Combine(BackupDir, DateTime.Now.ToString("yyyy-MM-dd", Inv));
                if (!Directory.Exists(day))
                {
                    // сначала во временную папку — недоделанная копия не выдаст себя за готовую
                    string part = day + ".part";
                    if (Directory.Exists(part)) Directory.Delete(part, true);
                    Directory.CreateDirectory(part);
                    foreach (string f in files) File.Copy(f, Path.Combine(part, Path.GetFileName(f)));
                    Directory.Move(part, day);
                }

                var days = new List<string>();
                foreach (string d in Directory.GetDirectories(BackupDir))
                    if (DateTime.TryParseExact(Path.GetFileName(d), "yyyy-MM-dd", Inv, DateTimeStyles.None, out _)) days.Add(d);
                days.Sort(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < days.Count - KeepBackups; i++)
                {
                    try { Directory.Delete(days[i], true); } catch { }
                }
            }
            catch (Exception ex) { App.Log(ex); }
        }

        /// <summary>Открыть папку с заметками (с выделенным файлом, если заметка открыта).</summary>
        public static void RevealInExplorer(string id = null)
        {
            try
            {
                Directory.CreateDirectory(NotesDir);
                string file = string.IsNullOrEmpty(id) ? null : PathOf(id);
                string args = file != null && File.Exists(file) ? $"/select,\"{file}\"" : $"\"{NotesDir}\"";
                Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
            }
            catch (Exception ex) { App.Log(ex); }
        }
    }
}
