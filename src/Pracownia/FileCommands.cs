using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace StraznikPracowni
{
    /// <summary>
    /// Polecenia plikowe agenta (etap 3): przeglądanie dysków i folderów, pobieranie i wysyłanie plików
    /// w kawałkach, nowy folder, zmiana nazwy, usuwanie. Agent działa na koncie systemowym, więc widzi
    /// wszystkie pliki – dostęp ma wyłącznie zaufana konsola nauczyciela.
    /// </summary>
    internal static class FileCommands
    {
        public const int MaxChunk = 4 * 1024 * 1024; // 4 MB na wiadomość (po base64 ok. 5,3 MB)

        public static Dictionary<string, object> Execute(string op, Dictionary<string, object> request, string remote)
        {
            switch (op)
            {
                case "fs.places": return Ok(new Dictionary<string, object> { ["places"] = Places() });
                case "fs.list": return Ok(List(request.Str("path")));
                case "fs.read": return Ok(Read(request.Str("path"), request.Long("offset"), (int)Math.Min(request.Long("length"), MaxChunk)));

                case "fs.write":
                {
                    string path = FullPath(request.Str("path"));
                    long offset = request.Long("offset");
                    byte[] data = Convert.FromBase64String(request.Str("data") ?? "");
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var fs = new FileStream(path, offset == 0 ? FileMode.Create : FileMode.Open, FileAccess.Write, FileShare.Read))
                    {
                        if (fs.Length != offset) throw new IOException("Przerwane przesyłanie – plik ma inną długość niż oczekiwano.");
                        fs.Seek(offset, SeekOrigin.Begin);
                        fs.Write(data, 0, data.Length);
                    }
                    if (offset == 0) AgentLog.Write($"{remote}: zapis pliku {path}");
                    return Ok(null);
                }

                case "fs.mkdir":
                {
                    string path = FullPath(request.Str("path"));
                    Directory.CreateDirectory(path);
                    AgentLog.Write($"{remote}: nowy folder {path}");
                    return Ok(null);
                }

                case "fs.rename":
                {
                    string path = FullPath(request.Str("path"));
                    string name = request.Str("name") ?? "";
                    if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        return Fail("Nieprawidłowa nazwa.");
                    Guard(path);
                    string target = Path.Combine(Path.GetDirectoryName(path), name);
                    if (Directory.Exists(path)) Directory.Move(path, target);
                    else File.Move(path, target);
                    AgentLog.Write($"{remote}: zmiana nazwy {path} → {name}");
                    return Ok(null);
                }

                case "fs.delete":
                {
                    var problems = new List<string>();
                    foreach (string raw in request.List("paths"))
                    {
                        try
                        {
                            string path = FullPath(raw);
                            Guard(path);
                            if (Directory.Exists(path)) DeleteDirectory(path);
                            else if (File.Exists(path)) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); }
                            AgentLog.Write($"{remote}: usunięto {path}");
                        }
                        catch (Exception ex) { problems.Add($"{Path.GetFileName(raw)}: {ex.Message}"); }
                    }
                    var result = Ok(null);
                    if (problems.Count > 0) result["warnings"] = problems;
                    return result;
                }

                default:
                    return Fail("Agent nie zna polecenia „" + op + "” – zaktualizuj agenta.");
            }
        }

        // ---------- Przeglądanie ----------

        /// <summary>Skróty: Pulpit/Dokumenty/Pobrane każdego konta (zalogowane – pierwsze) + dyski.</summary>
        public static List<Dictionary<string, object>> Places()
        {
            var places = new List<Dictionary<string, object>>();
            string current = AgentCommands.LoggedOnUser();
            string usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), "Users");

            var profiles = Directory.Exists(usersRoot)
                ? Directory.GetDirectories(usersRoot)
                    .Where(d => !new[] { "Public", "Default", "Default User", "All Users", "Wszyscy użytkownicy" }
                        .Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
                    .Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0)
                    .OrderBy(d => string.Equals(Path.GetFileName(d), current, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(d => d, StringComparer.OrdinalIgnoreCase)
                : Enumerable.Empty<string>();

            foreach (string profile in profiles)
            {
                string user = Path.GetFileName(profile);
                foreach (var (folder, label) in new[] { ("Desktop", "Pulpit"), ("Documents", "Dokumenty"), ("Downloads", "Pobrane") })
                {
                    string path = Path.Combine(profile, folder);
                    // Pulpit przeniesiony do OneDrive
                    if (!Directory.Exists(path) && folder != "Downloads")
                    {
                        string od = Path.Combine(profile, "OneDrive", folder);
                        if (Directory.Exists(od)) path = od;
                    }
                    if (Directory.Exists(path))
                        places.Add(Place($"{label} – {user}", path, "folder", user == current));
                }
            }

            foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady &&
                         (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable)))
                places.Add(Place(DriveLabel(drive), drive.RootDirectory.FullName, "drive", false));
            return places;
        }

        private static Dictionary<string, object> Place(string name, string path, string kind, bool current) =>
            new Dictionary<string, object> { ["name"] = name, ["path"] = path, ["kind"] = kind, ["current"] = current };

        public static string DriveLabel(DriveInfo d)
        {
            string label = "";
            try { label = d.VolumeLabel; } catch { }
            string letter = d.Name.TrimEnd('\\');
            return string.IsNullOrEmpty(label) ? $"Dysk {letter}" : $"{label} ({letter})";
        }

        /// <summary>Zawartość folderu: najpierw foldery, potem pliki; bez plików ukrytych systemowych.</summary>
        public static Dictionary<string, object> List(string rawPath)
        {
            string path = FullPath(rawPath);
            var dir = new DirectoryInfo(path);
            if (!dir.Exists) throw new DirectoryNotFoundException("Folder nie istnieje: " + path);

            var entries = new List<Dictionary<string, object>>();
            foreach (var info in dir.EnumerateFileSystemInfos())
            {
                try
                {
                    var attr = info.Attributes;
                    if ((attr & FileAttributes.Hidden) != 0 && (attr & FileAttributes.System) != 0) continue;
                    bool isDir = (attr & FileAttributes.Directory) != 0;
                    entries.Add(new Dictionary<string, object>
                    {
                        ["n"] = info.Name,
                        ["d"] = isDir,
                        ["s"] = isDir ? 0L : ((FileInfo)info).Length,
                        ["m"] = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                        ["h"] = (attr & FileAttributes.Hidden) != 0,
                    });
                }
                catch { /* element zniknął w trakcie */ }
            }

            return new Dictionary<string, object>
            {
                ["path"] = dir.FullName,
                ["parent"] = dir.Parent?.FullName,
                ["entries"] = entries
                    .OrderByDescending(e => (bool)e["d"])
                    .ThenBy(e => (string)e["n"], StringComparer.CurrentCultureIgnoreCase).ToList(),
            };
        }

        private static Dictionary<string, object> Read(string rawPath, long offset, int length)
        {
            string path = FullPath(rawPath);
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                byte[] buffer = new byte[Math.Max(0, Math.Min(length, fs.Length - offset))];
                int read = 0;
                while (read < buffer.Length)
                {
                    int n = fs.Read(buffer, read, buffer.Length - read);
                    if (n == 0) break;
                    read += n;
                }
                if (read != buffer.Length) Array.Resize(ref buffer, read);
                return new Dictionary<string, object>
                {
                    ["data"] = Convert.ToBase64String(buffer),
                    ["size"] = fs.Length,
                };
            }
        }

        // ---------- Pomocnicze ----------

        private static string FullPath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) throw new ArgumentException("Brak ścieżki.");
            string path = Path.GetFullPath(raw);
            if (!Path.IsPathRooted(path)) throw new ArgumentException("Ścieżka musi być pełna.");
            return path;
        }

        /// <summary>Nie pozwalamy usunąć ani przenieść całego dysku, folderu Windows ani programów.</summary>
        private static void Guard(string path)
        {
            string trimmed = path.TrimEnd('\\');
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
            var protectedPaths = new[]
            {
                windows,
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\'),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\'),
                Path.Combine(Path.GetPathRoot(windows), "Users"),
            };
            if (Path.GetPathRoot(path).TrimEnd('\\') == trimmed
                || protectedPaths.Any(p => p.Length > 0 && string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase))
                || trimmed.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Tego folderu nie można usuwać ani zmieniać zdalnie.");
        }

        private static void DeleteDirectory(string path)
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal); // pliki tylko do odczytu
            Directory.Delete(path, recursive: true);
        }

        private static Dictionary<string, object> Ok(object data) =>
            new Dictionary<string, object> { ["ok"] = true, ["data"] = data };

        private static Dictionary<string, object> Fail(string error) =>
            new Dictionary<string, object> { ["ok"] = false, ["error"] = error };
    }
}
