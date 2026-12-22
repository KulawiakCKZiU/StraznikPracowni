using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace StraznikPracowni
{
    /// <summary>Element listy plików (plik albo folder).</summary>
    internal sealed class FsEntry
    {
        // Właściwości (nie pola) – WPF wiąże tylko właściwości.
        public string Name { get; set; }
        public string Path { get; set; }
        public bool IsDir { get; set; }
        public long Size { get; set; }
        public string Modified { get; set; }
        public bool Hidden { get; set; }

        public string Glyph => IsDir ? "" : "";
        public string SizeText => IsDir ? "" : FormatSize(Size);
        public double RowOpacity => Hidden ? 0.6 : 1;

        public static string FormatSize(long bytes) =>
            bytes < 1024 ? $"{bytes} B"
            : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB"
            : bytes < 1024L * 1024 * 1024 ? $"{bytes / (1024.0 * 1024):0.#} MB"
            : $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }

    /// <summary>Skrót w panelu (Pulpit ucznia, dysk C: …).</summary>
    internal sealed class FsPlace
    {
        public string Name;
        public string Path;
        public bool IsDrive;
        public bool Current; // folder konta zalogowanego teraz ucznia
        public override string ToString() => Name;
    }

    internal sealed class FsListing
    {
        public string Path;
        public string Parent;
        public List<FsEntry> Entries = new List<FsEntry>();
    }

    /// <summary>Źródło plików: ten komputer albo komputer ucznia (przez agenta).</summary>
    internal interface IFileSource
    {
        string Title { get; }
        Task<List<FsPlace>> PlacesAsync();
        Task<FsListing> ListAsync(string path);
        Task MkdirAsync(string path);
        Task RenameAsync(string path, string newName);
        Task<List<string>> DeleteAsync(IEnumerable<string> paths); // zwraca problemy
        /// <summary>Kawałek pliku; Total = rozmiar całego pliku.</summary>
        Task<(byte[] Data, long Total)> ReadAsync(string path, long offset, int length);
        Task WriteAsync(string path, long offset, byte[] data);
        string Combine(string folder, string name);
    }

    // =====================================================================
    //  Komputer nauczyciela
    // =====================================================================

    internal sealed class LocalFileSource : IFileSource
    {
        public string Title => "Ten komputer (" + Environment.MachineName + ")";

        public Task<List<FsPlace>> PlacesAsync() => Task.Run(() =>
        {
            var places = new List<FsPlace>
            {
                new FsPlace { Name = "Pulpit", Path = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) },
                new FsPlace { Name = "Dokumenty", Path = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) },
                new FsPlace { Name = "Pobrane", Path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") },
            };
            places.RemoveAll(p => !Directory.Exists(p.Path));
            places.AddRange(DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType != DriveType.CDRom)
                .Select(d => new FsPlace { Name = FileCommands.DriveLabel(d), Path = d.RootDirectory.FullName, IsDrive = true }));
            return places;
        });

        public Task<FsListing> ListAsync(string path) => Task.Run(() =>
        {
            var d = FileCommands.List(path);
            return Remote.ToListing(d);
        });

        public Task MkdirAsync(string path) => Task.Run(() => { Directory.CreateDirectory(path); });

        public Task RenameAsync(string path, string newName) => Task.Run(() =>
        {
            string target = Path.Combine(Path.GetDirectoryName(path), newName);
            if (Directory.Exists(path)) Directory.Move(path, target); else File.Move(path, target);
        });

        public Task<List<string>> DeleteAsync(IEnumerable<string> paths) => Task.Run(() =>
        {
            var problems = new List<string>();
            foreach (string p in paths)
            {
                try
                {
                    if (Directory.Exists(p)) Directory.Delete(p, true);
                    else { File.SetAttributes(p, FileAttributes.Normal); File.Delete(p); }
                }
                catch (Exception ex) { problems.Add($"{Path.GetFileName(p)}: {ex.Message}"); }
            }
            return problems;
        });

        public Task<(byte[] Data, long Total)> ReadAsync(string path, long offset, int length) => Task.Run(() =>
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                var buffer = new byte[Math.Max(0, Math.Min(length, fs.Length - offset))];
                int read = 0;
                while (read < buffer.Length) { int n = fs.Read(buffer, read, buffer.Length - read); if (n == 0) break; read += n; }
                if (read != buffer.Length) Array.Resize(ref buffer, read);
                return (buffer, fs.Length);
            }
        });

        public Task WriteAsync(string path, long offset, byte[] data) => Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var fs = new FileStream(path, offset == 0 ? FileMode.Create : FileMode.Open, FileAccess.Write))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                fs.Write(data, 0, data.Length);
            }
        });

        public string Combine(string folder, string name) => Path.Combine(folder, name);
    }

    // =====================================================================
    //  Komputer ucznia (agent)
    // =====================================================================

    internal sealed class RemoteFileSource : IFileSource
    {
        private readonly Station _station;
        public RemoteFileSource(Station station) => _station = station;

        public string Title => _station.Name + (_station.User != null ? " – " + _station.User : "");

        private async Task<AgentReply> Call(Dictionary<string, object> request)
        {
            var ip = _station.Ip ?? throw new InvalidOperationException("Nie znam adresu komputera " + _station.Name + ".");
            var reply = await LabClient.SendAsync(ip, _station.Name, _station.Pin, request, LabKeys.ConsoleCertificate());
            if (reply.State != StationState.Online) throw new IOException(reply.Error ?? "Brak połączenia z agentem.");
            if (!reply.Ok) throw new IOException(reply.Error ?? "Agent nie wykonał polecenia.");
            return reply;
        }

        public async Task<List<FsPlace>> PlacesAsync()
        {
            var reply = await Call(new Dictionary<string, object> { ["op"] = "fs.places" });
            var list = reply.Data?["places"] as System.Collections.IEnumerable;
            return list == null ? new List<FsPlace>()
                : list.OfType<Dictionary<string, object>>().Select(p => new FsPlace
                {
                    Name = p.Str("name"), Path = p.Str("path"), IsDrive = p.Str("kind") == "drive", Current = p.Bool("current"),
                }).ToList();
        }

        public async Task<FsListing> ListAsync(string path) =>
            Remote.ToListing((await Call(new Dictionary<string, object> { ["op"] = "fs.list", ["path"] = path })).Data);

        public Task MkdirAsync(string path) => Call(new Dictionary<string, object> { ["op"] = "fs.mkdir", ["path"] = path });

        public Task RenameAsync(string path, string newName) =>
            Call(new Dictionary<string, object> { ["op"] = "fs.rename", ["path"] = path, ["name"] = newName });

        public async Task<List<string>> DeleteAsync(IEnumerable<string> paths) =>
            (await Call(new Dictionary<string, object> { ["op"] = "fs.delete", ["paths"] = paths.ToList() })).Warnings;

        public async Task<(byte[] Data, long Total)> ReadAsync(string path, long offset, int length)
        {
            var d = (await Call(new Dictionary<string, object>
            {
                ["op"] = "fs.read", ["path"] = path, ["offset"] = offset, ["length"] = length,
            })).Data;
            return (Convert.FromBase64String(d.Str("data") ?? ""), d.Long("size"));
        }

        public Task WriteAsync(string path, long offset, byte[] data) => Call(new Dictionary<string, object>
        {
            ["op"] = "fs.write", ["path"] = path, ["offset"] = offset, ["data"] = Convert.ToBase64String(data),
        });

        public string Combine(string folder, string name) => Path.Combine(folder, name);
    }

    internal static class Remote
    {
        public static FsListing ToListing(Dictionary<string, object> d)
        {
            var listing = new FsListing { Path = d.Str("path"), Parent = d.Str("parent") };
            if (d.TryGetValue("entries", out var raw) && raw is System.Collections.IEnumerable items)
                foreach (var e in items.OfType<Dictionary<string, object>>())
                    listing.Entries.Add(new FsEntry
                    {
                        Name = e.Str("n"),
                        Path = Path.Combine(listing.Path, e.Str("n")),
                        IsDir = e.Bool("d"),
                        Size = e.Long("s"),
                        Modified = e.Str("m"),
                        Hidden = e.Bool("h"),
                    });
            return listing;
        }
    }

    // =====================================================================
    //  Kopiowanie między komputerami
    // =====================================================================

    internal sealed class TransferProgress
    {
        public string CurrentFile;
        public int FilesDone, FilesTotal;
        public long BytesDone, BytesTotal;
    }

    internal static class FileTransfer
    {
        private const int Chunk = FileCommands.MaxChunk;

        /// <summary>
        /// Kopiuje pliki i foldery (z zawartością) do folderu <paramref name="targetFolder"/>.
        /// <paramref name="overwrite"/> = false → istniejące pliki są pomijane. Zwraca listę problemów.
        /// </summary>
        public static async Task<List<string>> CopyAsync(IFileSource from, IEnumerable<FsEntry> items, IFileSource to,
            string targetFolder, bool overwrite, ISet<string> existingNames, IProgress<TransferProgress> progress, CancellationToken cancel)
        {
            // 1) lista plików do skopiowania (foldery rozwijamy)
            var plan = new List<(FsEntry Entry, string Target)>();
            var folders = new List<string>();
            var problems = new List<string>();

            async Task Expand(FsEntry e, string target)
            {
                cancel.ThrowIfCancellationRequested();
                if (e.IsDir)
                {
                    folders.Add(target);
                    FsListing listing;
                    try { listing = await from.ListAsync(e.Path); }
                    catch (Exception ex) { problems.Add($"{e.Name}: {ex.Message}"); return; }
                    foreach (var child in listing.Entries) await Expand(child, to.Combine(target, child.Name));
                }
                else plan.Add((e, target));
            }

            foreach (var item in items)
            {
                if (!overwrite && existingNames.Contains(item.Name)) continue;
                await Expand(item, to.Combine(targetFolder, item.Name));
            }

            var p = new TransferProgress { FilesTotal = plan.Count, BytesTotal = plan.Sum(x => x.Entry.Size) };
            progress?.Report(p);

            // 2) foldery, potem pliki kawałkami
            foreach (string folder in folders)
            {
                try { await to.MkdirAsync(folder); }
                catch (Exception ex) { problems.Add($"{Path.GetFileName(folder)}: {ex.Message}"); }
            }

            foreach (var (entry, target) in plan)
            {
                cancel.ThrowIfCancellationRequested();
                p.CurrentFile = entry.Name;
                progress?.Report(p);
                long offset = 0, startBytes = p.BytesDone;
                try
                {
                    while (true)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var (data, total) = await from.ReadAsync(entry.Path, offset, Chunk);
                        await to.WriteAsync(target, offset, data);
                        offset += data.Length;
                        p.BytesDone = startBytes + offset;
                        progress?.Report(p);
                        if (data.Length == 0 || offset >= total) break;
                    }
                }
                catch (OperationCanceledException)
                {
                    try { await to.DeleteAsync(new[] { target }); } catch { } // nie zostawiamy połówki pliku
                    throw;
                }
                catch (Exception ex)
                {
                    problems.Add($"{entry.Name}: {ex.Message}");
                    try { await to.DeleteAsync(new[] { target }); } catch { }
                }
                p.FilesDone++;
                p.BytesDone = startBytes + entry.Size;
                progress?.Report(p);
            }
            return problems;
        }
    }
}
