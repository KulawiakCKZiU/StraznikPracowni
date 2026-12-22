using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Media.Imaging;

namespace StraznikPracowni
{
    /// <summary>
    /// Polecenia agenta odpowiadające zakładkom konsoli: Konta (accounts.*), Programy (programs.*), Czyszczenie (cleanup.*).
    /// Wykonują te same funkcje, co zakładki na komputerze nauczyciela – tylko na komputerze ucznia.
    /// Hasła z poleceń kont nie trafiają do dziennika.
    /// </summary>
    internal static class ManageCommands
    {
        private static readonly object Sync = new object();

        public static Dictionary<string, object> Execute(string op, Dictionary<string, object> request, string remote)
        {
            switch (op)
            {
                // ---------- Konta ----------

                case "accounts.list":
                {
                    var accounts = AccountService.GetAccounts();
                    var loggedOn = CleanupService.LoggedOnSids();
                    return Ok(new Dictionary<string, object>
                    {
                        ["accounts"] = Dto.ToList(accounts),
                        ["loggedOn"] = accounts.Where(a => a.Sid != null && loggedOn.Contains(a.Sid)).Select(a => a.Name).ToList(),
                    });
                }

                case "accounts.create":
                {
                    var data = Dto.FromDict<AccountData>(request.Dict("account"));
                    string error = AccountService.ValidateName(data?.Name);
                    if (error != null) return Fail(error);
                    lock (Sync) AccountService.Create(data);
                    AgentLog.Write($"{remote}: nowe konto „{data.Name}”{(data.IsAdmin ? " (administrator)" : "")}");
                    return Ok(null);
                }

                case "accounts.update":
                {
                    string name = request.Str("name");
                    var data = Dto.FromDict<AccountData>(request.Dict("account"));
                    if (string.IsNullOrEmpty(name) || data == null) return Fail("Brak danych konta.");
                    if (!AccountService.GetAccounts().Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        return Fail($"Na tym komputerze nie ma konta „{name}”.");
                    lock (Sync) AccountService.Update(name, data);
                    AgentLog.Write($"{remote}: zmiana konta „{name}”" + (data.Name != name ? $" → „{data.Name}”" : "") +
                                   (data.Password != null ? " (nowe hasło)" : ""));
                    return Ok(null);
                }

                case "accounts.delete":
                {
                    string name = request.Str("name");
                    if (string.IsNullOrEmpty(name)) return Fail("Brak nazwy konta.");
                    lock (Sync) AccountService.Delete(name, request.Bool("deleteProfile"));
                    AgentLog.Write($"{remote}: usunięcie konta „{name}”" + (request.Bool("deleteProfile") ? " z profilem" : ""));
                    return Ok(null);
                }

                case "accounts.unlock":
                {
                    string name = request.Str("name");
                    lock (Sync) AccountService.Unlock(name);
                    AgentLog.Write($"{remote}: odblokowanie konta „{name}”");
                    return Ok(null);
                }

                // ---------- Programy ----------

                case "programs.list":
                {
                    var programs = ProgramService.GetPrograms();
                    bool icons = request.Bool("icons");
                    var list = programs.Select(p => Dto.ToDict(p)).ToList();
                    if (icons)
                    {
                        var pngs = IconsAsPng(programs.Select(p => p.IconPath).ToList());
                        for (int i = 0; i < list.Count; i++) if (pngs[i] != null) list[i]["_icon"] = pngs[i];
                    }
                    return Ok(new Dictionary<string, object> { ["programs"] = list });
                }

                case "programs.startup":
                {
                    var program = Dto.FromDict<InstalledProgram>(request.Dict("program"));
                    if (program == null) return Fail("Brak danych programu.");
                    bool enable = request.Bool("enable");
                    lock (Sync) ProgramService.SetStartup(program, enable);
                    AgentLog.Write($"{remote}: autostart „{program.Name}” – {(enable ? "włączony" : "wyłączony")}");
                    return Ok(new Dictionary<string, object> { ["program"] = Dto.ToDict(program) });
                }

                case "programs.block":
                {
                    var program = Dto.FromDict<InstalledProgram>(request.Dict("program"));
                    if (program?.InstallDir == null) return Fail("Nie znam folderu programu.");
                    lock (Sync) ProgramService.Block(program);
                    AgentLog.Write($"{remote}: blokada programu „{program.Name}” ({program.InstallDir})");
                    return Ok(null);
                }

                case "programs.unblock":
                {
                    string folder = request.Str("folder");
                    if (string.IsNullOrEmpty(folder)) return Fail("Brak folderu.");
                    lock (Sync) ProgramService.Unblock(folder);
                    AgentLog.Write($"{remote}: odblokowanie folderu {folder}");
                    return Ok(null);
                }

                case "programs.install":
                {
                    // Instalator „dla użytkownika” (np. electron-builder): najnowsza wersja z opisu wydania (latest.yml),
                    // sprawdzona sumą SHA-512, uruchamiana po cichu na koncie zalogowanego ucznia.
                    string manifest = request.Str("manifest"), name = request.Str("name") ?? "program";
                    if (string.IsNullOrEmpty(manifest) || !manifest.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        return Fail("Brak adresu instalatora.");
                    if (UserSession.ActiveUserSid() == null)
                        return Fail("Nikt nie jest zalogowany – program instaluje się na koncie ucznia. Zaloguj ucznia i spróbuj ponownie.");
                    lock (InstallSync)
                    {
                        AgentLog.Write($"{remote}: instalacja {name} ({manifest})");
                        var result = Installers.InstallPerUser(manifest, name, out string error);
                        if (result == null) { AgentLog.Write($"Instalacja {name}: {error}"); return Fail(error); }
                        AgentLog.Write($"Instalacja {name}: zainstalowano wersję {result}");
                        return Ok(new Dictionary<string, object> { ["version"] = result });
                    }
                }

                case "programs.installMachine":
                {
                    // Program dla wszystkich kont, instalowany na koncie systemowym. Tylko programy z listy agenta –
                    // skąd pobrać i jak sprawdzić instalator, wie agent, nie konsola.
                    string program = request.Str("program");
                    string name = program == "winrar" ? "WinRAR" : program == "7zip" ? "7-Zip" : null;
                    if (name == null) return Fail("Nieznany program.");
                    lock (InstallSync)
                    {
                        AgentLog.Write($"{remote}: instalacja {name} (dla wszystkich kont)");
                        string error;
                        var result = program == "winrar" ? Installers.InstallWinRar(out error) : Installers.Install7Zip(out error);
                        if (result == null) { AgentLog.Write($"Instalacja {name}: {error}"); return Fail(error); }
                        AgentLog.Write($"Instalacja {name}: wersja {result}");
                        return Ok(new Dictionary<string, object> { ["version"] = result });
                    }
                }

                // ---------- Czyszczenie ----------

                case "cleanup.run":
                {
                    // Konta wskazujemy nazwami (SID-y są inne na każdym komputerze). Tylko konta standardowe –
                    // tak jak w zakładce, administratora nie da się tu usunąć ani wyczyścić.
                    var names = new HashSet<string>(request.List("accounts"), StringComparer.OrdinalIgnoreCase);
                    var options = new CleanupOptions
                    {
                        Accounts = AccountService.GetAccounts()
                            .Where(a => names.Contains(a.Name) && !a.IsAdmin && !a.IsBuiltInAdmin).ToList(),
                        DeleteAccounts = request.Bool("deleteAccounts"),
                        BrowserData = request.Bool("browserData"),
                        RecycleBin = request.Bool("recycleBin"),
                        TempFiles = request.Bool("tempFiles"),
                        PublicFiles = request.Bool("publicFiles"),
                    };
                    AgentLog.Write($"{remote}: czyszczenie – konta: {(options.Accounts.Count > 0 ? string.Join(", ", options.Accounts.Select(a => a.Name)) : "brak")}" +
                                   $"{(options.DeleteAccounts ? " (usunięcie)" : "")}, kosz {options.RecycleBin}, temp {options.TempFiles}, publiczne {options.PublicFiles}");
                    CleanupReport report;
                    lock (Sync) report = CleanupService.Run(options, _ => { });
                    var skippedNames = names.Where(n => !options.Accounts.Any(a => a.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList();
                    if (skippedNames.Count > 0)
                        report.Done.Add("Pominięte (brak konta ucznia o tej nazwie): " + string.Join(", ", skippedNames));
                    AgentLog.Write($"{remote}: czyszczenie zakończone – {report.Files} plików, {report.Bytes / 1048576} MB, błędy: {report.Errors.Count}");
                    return Ok(Dto.ToDict(report));
                }
            }
            return Fail("Nieznane polecenie: " + op);
        }

        /// <summary>Ikony programów jako PNG 32×32 (base64). Funkcje powłoki – w wątku STA.</summary>
        private static string[] IconsAsPng(List<string> paths)
        {
            var result = new string[paths.Count];
            var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var thread = new Thread(() =>
            {
                for (int i = 0; i < paths.Count; i++)
                {
                    string path = paths[i];
                    if (path == null) continue;
                    if (!cache.TryGetValue(path, out string png))
                    {
                        try
                        {
                            var icon = File.Exists(path) ? ShellIcons.Load(path, 32) : null;
                            if (icon != null)
                            {
                                var encoder = new PngBitmapEncoder();
                                encoder.Frames.Add(BitmapFrame.Create(icon));
                                using (var ms = new MemoryStream()) { encoder.Save(ms); png = Convert.ToBase64String(ms.ToArray()); }
                            }
                        }
                        catch { png = null; }
                        cache[path] = png;
                    }
                    result[i] = png;
                }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join(60000);
            return result;
        }

        private static readonly object InstallSync = new object();

        private static Dictionary<string, object> Ok(object data) =>
            new Dictionary<string, object> { ["ok"] = true, ["data"] = data };

        private static Dictionary<string, object> Fail(string error) =>
            new Dictionary<string, object> { ["ok"] = false, ["error"] = error };
    }
}
