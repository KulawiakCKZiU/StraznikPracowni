using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace StraznikPracowni
{
    /// <summary>
    /// Pomocnik zdalnego logowania (tryb /logon-input). Agent uruchamia go na koncie systemowym w sesji przy monitorze,
    /// na pulpicie ekranu logowania (winsta0\Winlogon). Pomocnik dostaje przez potok: konto, pełną nazwę i hasło;
    /// odsłania ekran blokady, wybiera kafelek konta (albo wpisuje nazwę konta), wpisuje hasło i naciska Enter –
    /// dokładnie tak, jak zrobiłby to uczeń przy klawiaturze. Hasło nie jest nigdzie zapisywane.
    /// Wynik (pierwsza linia: „OK” albo „ERR opis”, dalej opis ekranu do diagnostyki) wraca do agenta przez potok.
    /// </summary>
    internal static class LogonInput
    {
        private static readonly StringBuilder Diag = new StringBuilder();

        /// <summary>Proces, w którego oknach szukamy pól (ekran logowania). Inny tylko w testach na atrapie.</summary>
        private static string _target = "LogonUI";

        public static int Run(string target = null)
        {
            if (!string.IsNullOrEmpty(target)) _target = target;
            string user, fullName, password;
            using (var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
            {
                user = input.ReadLine() ?? "";
                fullName = input.ReadLine() ?? "";
                password = input.ReadToEnd();
            }
            string result;
            try
            {
                IntPtr desk = OpenInputDesktop(0, false, 0x10000000 /* GENERIC_ALL */);
                if (desk != IntPtr.Zero) SetThreadDesktop(desk);
                result = Enter(user, fullName, password);
            }
            catch (Exception ex) { result = "ERR " + ex.Message; }
            password = null;

            try
            {
                using (var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
                {
                    output.WriteLine(result);
                    if (!result.StartsWith("OK")) output.Write(Diag.ToString());
                }
            }
            catch { }
            return result.StartsWith("OK") ? 0 : 1;
        }

        private static string Enter(string user, string fullName, string password)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            bool tileChosen = false, otherChosen = false;
            int curtainTaps = 0;

            while (DateTime.UtcNow < deadline)
            {
                var root = new Screen(_target);
                var edits = root.Find(ControlType.Edit).Where(Visible).ToList();
                var passwordBox = edits.FirstOrDefault(e => Safe(() => e.Current.IsPassword));
                var userBox = edits.FirstOrDefault(e => !Safe(() => e.Current.IsPassword));
                var tiles = root.Find(ControlType.ListItem).Where(Visible).ToList();

                // 1) Ekran z polami „Nazwa użytkownika” + „Hasło” (np. „Inny użytkownik”).
                if (userBox != null && passwordBox != null)
                {
                    Type(userBox, user, clear: true);
                    if (IsPin(passwordBox)) return Pin();
                    Type(passwordBox, password, clear: true);
                    Key(VK_RETURN);
                    return "OK pola";
                }

                // Kafelek naszego konta – po podpisie kafelka albo tekście w jego środku
                // (w Windows 11 nazwa elementu listy bywa techniczna, a imię konta siedzi w tekście wewnątrz).
                var tile = tiles.FirstOrDefault(t => TileMatches(t, user, fullName));
                bool targetShown = (tile != null && IsSelected(tile)) || CenterShows(root, user, fullName);

                // 2) Na środku jest już nasze konto z polem hasła – wpisujemy.
                if (passwordBox != null && (targetShown || tileChosen))
                {
                    if (IsPin(passwordBox)) return Pin();
                    Type(passwordBox, password, clear: true);
                    Key(VK_RETURN);
                    return "OK haslo";
                }

                // 3) Wybieramy kafelek konta (albo „Inny użytkownik”, gdy konta nie ma na liście).
                if (tile != null && !tileChosen)
                {
                    Choose(tile);
                    tileChosen = true;
                    Thread.Sleep(1500);
                    continue;
                }
                if (tiles.Count > 0 && tile == null && !tileChosen)
                {
                    var other = tiles.FirstOrDefault(t => TileMatches(t, "Inny użytkownik", "Other user"));
                    if (other == null || otherChosen) { Dump(root); return "ERR Na ekranie logowania nie ma kafelka konta " + user + "."; }
                    Choose(other);
                    otherChosen = true;
                    Thread.Sleep(1500);
                    continue;
                }
                if (passwordBox != null && tiles.Count == 0)
                { Dump(root); return "ERR Ekran logowania pokazuje inne konto niż " + user + "."; }

                // 4) Konto bez hasła po wybraniu kafelka – przycisk „Zaloguj”.
                if (tileChosen)
                {
                    var signIn = root.Find(ControlType.Button).Where(Visible)
                        .FirstOrDefault(b => Matches(b.Current.Name, "Zaloguj", "Zaloguj się") || Matches(b.Current.Name, "Sign in", "Prześlij"));
                    if (signIn != null && password.Length == 0)
                    {
                        if (signIn.TryGetCurrentPattern(InvokePattern.Pattern, out object inv)) ((InvokePattern)inv).Invoke();
                        else Key(VK_RETURN);
                        return "OK bez hasla";
                    }
                }

                // 5) Nic z powyższych – zasłona ekranu blokady (zegar). Ctrl odsłania ją, niczego nie wpisując.
                if (curtainTaps++ < 12) Key(VK_CONTROL);
                Thread.Sleep(1200);
            }
            Dump(new Screen(_target));
            return "ERR Nie udało się znaleźć pól ekranu logowania.";
        }

        private static string Pin()
        {
            Dump(new Screen(_target));
            return "ERR Konto loguje się kodem PIN (Windows Hello) – zdalnie można zalogować tylko hasłem. Usuń PIN w Ustawieniach konta ucznia.";
        }

        // ---------- Pomocnicze ----------

        private static bool Visible(AutomationElement e) => Safe(() => !e.Current.IsOffscreen && e.Current.IsEnabled);

        private static bool Safe(Func<bool> f) { try { return f(); } catch { return false; } }

        private static bool Matches(string name, string a, string b) =>
            !string.IsNullOrWhiteSpace(name) &&
            ((!string.IsNullOrEmpty(a) && string.Equals(name.Trim(), a, StringComparison.CurrentCultureIgnoreCase)) ||
             (!string.IsNullOrEmpty(b) && string.Equals(name.Trim(), b, StringComparison.CurrentCultureIgnoreCase)));

        private static bool IsPin(AutomationElement box) =>
            Safe(() => (box.Current.Name ?? "").IndexOf("PIN", StringComparison.Ordinal) >= 0);

        /// <summary>Podpisy kafelka: nazwa elementu i teksty w jego środku.</summary>
        private static IEnumerable<string> Labels(AutomationElement tile)
        {
            var list = new List<string>();
            try { list.Add(tile.Current.Name); } catch { }
            try
            {
                foreach (AutomationElement t in tile.FindAll(TreeScope.Descendants, Condition.TrueCondition))
                    try { list.Add(t.Current.Name); } catch { }
            }
            catch { }
            return list.Where(n => !string.IsNullOrWhiteSpace(n));
        }

        private static bool TileMatches(AutomationElement tile, string user, string fullName) =>
            Labels(tile).Any(n => Matches(n, user, fullName) || StartsWithName(n, user) || StartsWithName(n, fullName));

        /// <summary>„Foto” pasuje do „Foto, konto lokalne” albo „Foto (zalogowany)”, ale nie do „Fotografia”.</summary>
        private static bool StartsWithName(string label, string name) =>
            !string.IsNullOrEmpty(name) && label.Trim().StartsWith(name, StringComparison.CurrentCultureIgnoreCase) &&
            (label.Trim().Length == name.Length || !char.IsLetterOrDigit(label.Trim()[name.Length]));

        private static bool IsSelected(AutomationElement tile) =>
            Safe(() => tile.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object p) && ((SelectionItemPattern)p).Current.IsSelected);

        /// <summary>Nazwa konta wyświetlona na środku ekranu (poza listą kafelków w rogu).</summary>
        private static bool CenterShows(Screen root, string user, string fullName) =>
            root.Find(ControlType.Text).Any(t => Safe(() => Matches(t.Current.Name, user, fullName) && !InsideListItem(t)));

        private static bool InsideListItem(AutomationElement e)
        {
            var walker = TreeWalker.ControlViewWalker;
            for (var p = walker.GetParent(e); p != null && p != AutomationElement.RootElement; p = walker.GetParent(p))
                if (p.Current.ControlType == ControlType.ListItem) return true;
            return false;
        }

        private static void Choose(AutomationElement tile)
        {
            try
            {
                if (tile.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object sel)) { ((SelectionItemPattern)sel).Select(); return; }
                if (tile.TryGetCurrentPattern(InvokePattern.Pattern, out object inv)) { ((InvokePattern)inv).Invoke(); return; }
            }
            catch { }
            try { tile.SetFocus(); } catch { }
            Key(VK_SPACE);
        }

        private static void Type(AutomationElement box, string text, bool clear)
        {
            box.SetFocus();
            Thread.Sleep(250);
            if (clear)
            {
                Send(KeyInput(VK_CONTROL, false), KeyInput(0x41 /* A */, false), KeyInput(0x41, true), KeyInput(VK_CONTROL, true));
                Key(VK_BACK);
            }
            foreach (char c in text)
                Send(new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE } } },
                     new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } });
            Thread.Sleep(150);
        }

        private static void Key(ushort vk) { Send(KeyInput(vk, false), KeyInput(vk, true)); Thread.Sleep(80); }

        private static INPUT KeyInput(ushort vk, bool up) =>
            new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0 } } };

        private static void Send(params INPUT[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());

        /// <summary>Opis ekranu logowania do dziennika agenta, gdy coś pójdzie nie tak (bez zawartości pól).</summary>
        private static void Dump(Screen root)
        {
            try
            {
                int n = 0;
                foreach (AutomationElement e in root.All())
                {
                    if (++n > 120) break;
                    var c = e.Current;
                    if (c.IsOffscreen) continue;
                    Diag.AppendLine($"  {c.ControlType.ProgrammaticName.Replace("ControlType.", "")} „{c.Name}” id={c.AutomationId}" +
                                    (c.ControlType == ControlType.Edit && c.IsPassword ? " (hasło)" : ""));
                }
            }
            catch (Exception ex) { Diag.AppendLine("  (opis ekranu niedostępny: " + ex.Message + ")"); }
        }

        /// <summary>Okna wskazanego procesu (ekranu logowania) – tylko w nich szukamy pól i kafelków.</summary>
        private sealed class Screen
        {
            private readonly List<AutomationElement> _windows = new List<AutomationElement>();

            public Screen(string processName)
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(processName))
                    using (p)
                        foreach (AutomationElement w in AutomationElement.RootElement.FindAll(TreeScope.Children,
                                     new PropertyCondition(AutomationElement.ProcessIdProperty, p.Id)))
                            _windows.Add(w);
            }

            public IEnumerable<AutomationElement> Find(ControlType type) =>
                _windows.SelectMany(w => w.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, type))
                    .Cast<AutomationElement>());

            public IEnumerable<AutomationElement> All() =>
                _windows.SelectMany(w => w.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>());
        }

        // ---------- WinAPI ----------

        private const ushort VK_RETURN = 0x0D, VK_CONTROL = 0x11, VK_SPACE = 0x20, VK_BACK = 0x08;
        private const uint KEYEVENTF_KEYUP = 0x2, KEYEVENTF_UNICODE = 0x4;

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT { public uint type; public InputUnion u; }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desktop);
    }
}
