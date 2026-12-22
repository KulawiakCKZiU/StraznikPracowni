using System;
using System.Collections.Generic;
using System.DirectoryServices;
using System.DirectoryServices.AccountManagement;
using System.Linq;
using System.Management;
using System.Security.Principal;

namespace StraznikPracowni
{
    /// <summary>Lokalne konto użytkownika – dane do wyświetlenia na liście.</summary>
    internal sealed class LocalAccount
    {
        public string Name;
        public string FullName;
        public string Sid;
        public bool IsAdmin;
        public bool Enabled;
        public bool PasswordNeverExpires;
        public bool CannotChangePassword;
        public DateTime? LastLogon;
        public bool IsBuiltInAdmin;  // wbudowane konto „Administrator” – nie do usunięcia
        public bool IsCurrentUser;   // konto, na którym działa program
        public bool? HasPassword;    // null = nie udało się ustalić (np. konto zablokowane)
        public bool IsLockedOut;     // zablokowane po zbyt wielu błędnych hasłach
    }

    /// <summary>Dane z formularza dodawania / edycji konta.</summary>
    internal sealed class AccountData
    {
        public string Name;
        public string FullName;
        public string Password;      // null = bez zmiany (edycja); "" = puste hasło
        public bool IsAdmin;
        public bool Enabled = true;
        public bool PasswordNeverExpires = true;
        public bool CannotChangePassword;
    }

    /// <summary>Zarządzanie lokalnymi kontami Windows (baza SAM tego komputera).</summary>
    internal static class AccountService
    {
        // Grupy wbudowane szukamy po SID, bo ich nazwy zależą od języka systemu („Administratorzy”).
        private const string AdminsSid = "S-1-5-32-544";
        private const string UsersSid = "S-1-5-32-545";

        // Konta systemowe ukrywane na liście: Gość (501), DefaultAccount (503), WDAGUtilityAccount (504).
        private static readonly string[] HiddenRids = { "-501", "-503", "-504" };

        private static readonly char[] InvalidNameChars = "\"/\\[]:;|=,+*?<>@".ToCharArray();

        public static List<LocalAccount> GetAccounts()
        {
            string currentSid = WindowsIdentity.GetCurrent().User?.Value;
            var result = new List<LocalAccount>();

            using (var ctx = new PrincipalContext(ContextType.Machine))
            using (var admins = FindGroup(ctx, AdminsSid))
            using (var searcher = new PrincipalSearcher(new UserPrincipal(ctx)))
            {
                var adminSids = new HashSet<string>(
                    admins.GetMembers().Select(m => m.Sid?.Value).Where(s => s != null));

                foreach (var user in searcher.FindAll().OfType<UserPrincipal>())
                    using (user)
                    {
                        string sid = user.Sid.Value;
                        if (HiddenRids.Any(sid.EndsWith)) continue;
                        string name = user.SamAccountName;

                        // Zablokowanego konta nie sprawdzamy – nie dokładamy błędnych prób.
                        bool locked = IsLockedOut(name);
                        bool? hasPassword = PasswordState.Get(sid, name, LastPasswordSet(user),
                            allowProbe: !locked, out bool failedProbe);

                        // Konto nie było zablokowane, a jest po naszej próbie → to my je zablokowaliśmy: cofamy.
                        if (failedProbe && IsLockedOut(name))
                            Unlock(name);

                        result.Add(new LocalAccount
                        {
                            Name = name,
                            FullName = user.DisplayName ?? "",
                            Sid = sid,
                            IsAdmin = adminSids.Contains(sid),
                            Enabled = user.Enabled ?? true,
                            PasswordNeverExpires = user.PasswordNeverExpires,
                            CannotChangePassword = user.UserCannotChangePassword,
                            LastLogon = user.LastLogon, // baza SAM zwraca już czas lokalny
                            IsBuiltInAdmin = sid.EndsWith("-500"),
                            IsCurrentUser = sid == currentSid,
                            HasPassword = hasPassword,
                            IsLockedOut = locked,
                        });
                    }
            }

            return result.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>Zwraca opis błędu nazwy albo null, gdy nazwa jest poprawna.</summary>
        public static string ValidateName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Podaj nazwę konta.";
            if (name.Length > 20) return "Nazwa konta może mieć najwyżej 20 znaków.";
            if (name.IndexOfAny(InvalidNameChars) >= 0)
                return "Nazwa konta nie może zawierać znaków: \" / \\ [ ] : ; | = , + * ? < > @";
            if (name.Trim('.', ' ').Length == 0) return "Nazwa konta nie może składać się z samych kropek i spacji.";
            return null;
        }

        public static void Create(AccountData data)
        {
            using (var ctx = new PrincipalContext(ContextType.Machine))
            {
                using (var existing = UserPrincipal.FindByIdentity(ctx, IdentityType.SamAccountName, data.Name))
                    if (existing != null)
                        throw new InvalidOperationException($"Konto „{data.Name}” już istnieje.");

                using (var user = new UserPrincipal(ctx))
                {
                    user.SamAccountName = data.Name;
                    user.DisplayName = data.FullName;
                    user.PasswordNeverExpires = data.PasswordNeverExpires;
                    user.UserCannotChangePassword = data.CannotChangePassword;
                    user.SetPassword(data.Password ?? "");
                    user.Enabled = data.Enabled;
                    user.Save();
                    // Hasło ustawione przed chwilą – zapamiętujemy stan bez próby logowania.
                    PasswordState.Remember(user.Sid.Value, DateTime.UtcNow, !string.IsNullOrEmpty(data.Password));

                    // Każde konto do „Użytkownicy” (jak przy tworzeniu w Ustawieniach), admin dodatkowo do „Administratorzy”.
                    SetGroupMembership(ctx, UsersSid, user, true);
                    if (data.IsAdmin) SetGroupMembership(ctx, AdminsSid, user, true);
                }
            }
        }

        /// <summary>Zapisuje zmiany konta <paramref name="originalName"/> (także zmianę nazwy).</summary>
        public static void Update(string originalName, AccountData data)
        {
            using (var ctx = new PrincipalContext(ContextType.Machine))
            using (var user = FindUser(ctx, originalName))
            {
                CheckNotLosingLastAdmin(ctx, user, stillAdmin: data.IsAdmin && data.Enabled);

                user.DisplayName = data.FullName;
                user.Enabled = data.Enabled;
                user.PasswordNeverExpires = data.PasswordNeverExpires;
                user.UserCannotChangePassword = data.CannotChangePassword;
                if (data.Password != null) user.SetPassword(data.Password);
                user.Save();
                if (data.Password != null)
                {
                    PasswordState.Remember(user.Sid.Value, DateTime.UtcNow, data.Password.Length > 0);
                    // Nowe hasło = typowo „uczeń zapomniał hasła i się zablokował” – zdejmujemy też blokadę.
                    if (IsLockedOut(originalName)) Unlock(originalName);
                }

                SetGroupMembership(ctx, AdminsSid, user, data.IsAdmin);
                if (!data.IsAdmin) SetGroupMembership(ctx, UsersSid, user, true);

                if (!string.Equals(originalName, data.Name, StringComparison.Ordinal))
                {
                    if (!string.Equals(originalName, data.Name, StringComparison.OrdinalIgnoreCase))
                        using (var other = UserPrincipal.FindByIdentity(ctx, IdentityType.SamAccountName, data.Name))
                            if (other != null)
                                throw new InvalidOperationException($"Konto „{data.Name}” już istnieje.");

                    var entry = (DirectoryEntry)user.GetUnderlyingObject();
                    entry.Rename(data.Name);
                    entry.CommitChanges();
                }
            }
        }

        /// <summary>Usuwa konto; opcjonalnie także folder profilu (C:\Users\…) z plikami użytkownika.</summary>
        public static void Delete(string name, bool deleteProfile)
        {
            using (var ctx = new PrincipalContext(ContextType.Machine))
            using (var user = FindUser(ctx, name))
            {
                string sid = user.Sid.Value;
                if (sid == WindowsIdentity.GetCurrent().User?.Value)
                    throw new InvalidOperationException("Nie można usunąć konta, na którym działa program.");
                if (sid.EndsWith("-500"))
                    throw new InvalidOperationException("Wbudowanego konta Administrator nie można usunąć (można je wyłączyć).");

                CheckNotLosingLastAdmin(ctx, user, stillAdmin: false);

                // Profilu zalogowanego konta nie da się usunąć – sprawdzamy przed usunięciem konta,
                // żeby nie zostawić „osieroconego” folderu.
                ManagementObject profile = deleteProfile ? FindProfile(sid) : null;
                if (profile != null && profile["Loaded"] is bool loaded && loaded)
                    throw new InvalidOperationException(
                        $"Konto „{name}” jest teraz zalogowane. Wyloguj je i spróbuj ponownie.");

                user.Delete();
                PasswordState.Forget(sid);

                if (profile != null)
                    using (profile)
                        profile.Delete(); // usuwa folder profilu i wpis w rejestrze
            }
        }

        /// <summary>
        /// Zdejmuje blokadę konta nałożoną po zbyt wielu błędnych hasłach (jak w „Zarządzaniu komputerem”).
        /// Zeruje też licznik błędnych prób.
        /// </summary>
        public static void Unlock(string name)
        {
            using (var entry = UserEntry(name))
            {
                entry.InvokeSet("IsAccountLocked", false);
                entry.CommitChanges();
            }
        }

        public static bool IsLockedOut(string name)
        {
            try
            {
                using (var entry = UserEntry(name))
                    return entry.InvokeGet("IsAccountLocked") is bool locked && locked;
            }
            catch { return false; }
        }

        // ---------- Pomocnicze ----------

        // Stan blokady czytamy przez dostawcę WinNT – zawsze aktualny, bez pamięci podręcznej.
        private static DirectoryEntry UserEntry(string name) =>
            new DirectoryEntry($"WinNT://{Environment.MachineName}/{name},user");

        /// <summary>
        /// Data ostatniej zmiany hasła. Windows liczy ją jako „teraz − wiek hasła”, więc dla konta,
        /// któremu nigdy nie ustawiono hasła, wychodzi „teraz” – wtedy zwracamy null (stała wartość).
        /// </summary>
        private static DateTime? LastPasswordSet(UserPrincipal user)
        {
            var set = user.LastPasswordSet;
            if (set.HasValue && (DateTime.UtcNow - set.Value).Duration() < TimeSpan.FromSeconds(10)) return null;
            return set;
        }

        private static UserPrincipal FindUser(PrincipalContext ctx, string name) =>
            UserPrincipal.FindByIdentity(ctx, IdentityType.SamAccountName, name)
            ?? throw new InvalidOperationException($"Nie znaleziono konta „{name}”.");

        private static GroupPrincipal FindGroup(PrincipalContext ctx, string sid) =>
            GroupPrincipal.FindByIdentity(ctx, IdentityType.Sid, sid)
            ?? throw new InvalidOperationException($"Nie znaleziono grupy systemowej {sid}.");

        private static void SetGroupMembership(PrincipalContext ctx, string groupSid, UserPrincipal user, bool member)
        {
            using (var group = FindGroup(ctx, groupSid))
            {
                bool isMember = group.Members.Contains(user);
                if (member == isMember) return;
                if (member) group.Members.Add(user);
                else group.Members.Remove(user);
                group.Save();
            }
        }

        /// <summary>
        /// Nie pozwala odebrać praw (degradacja, wyłączenie, usunięcie) ostatniemu aktywnemu administratorowi
        /// ani administratorowi, na którego koncie działa program – inaczej można by zablokować sobie komputer.
        /// </summary>
        private static void CheckNotLosingLastAdmin(PrincipalContext ctx, UserPrincipal user, bool stillAdmin)
        {
            if (stillAdmin) return;

            using (var admins = FindGroup(ctx, AdminsSid))
            {
                var members = admins.GetMembers().ToList();
                try
                {
                    if (!members.Any(m => m.Sid == user.Sid)) return; // nie jest adminem – nic nie tracimy

                    if (user.Sid.Value == WindowsIdentity.GetCurrent().User?.Value)
                        throw new InvalidOperationException(
                            "Nie można odebrać uprawnień administratora kontu, na którym działa program.");

                    bool otherActiveAdmin = members.OfType<UserPrincipal>()
                        .Any(m => m.Sid != user.Sid && m.Context.ContextType == ContextType.Machine && (m.Enabled ?? true));
                    if (!otherActiveAdmin)
                        throw new InvalidOperationException(
                            "To ostatnie aktywne konto administratora na tym komputerze – nie można odebrać mu uprawnień.");
                }
                finally
                {
                    foreach (var m in members) m.Dispose();
                }
            }
        }

        private static ManagementObject FindProfile(string sid)
        {
            using (var searcher = new ManagementObjectSearcher(
                       $"SELECT * FROM Win32_UserProfile WHERE SID = '{sid}'"))
                return searcher.Get().OfType<ManagementObject>().FirstOrDefault();
        }
    }
}
