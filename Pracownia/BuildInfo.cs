using System;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace StraznikPracowni
{
    /// <summary>Wersja programu + znacznik kompilacji (data i godzina UTC, z pliku .csproj).</summary>
    internal static class BuildInfo
    {
        /// <summary>„yyyyMMddHHmmss” – im większy, tym nowsza kompilacja; "" gdy brak znacznika.</summary>
        public static readonly string Stamp;
        public static readonly string Version = typeof(BuildInfo).Assembly.GetName().Version.ToString(3);

        static BuildInfo()
        {
            string info = typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            var m = Regex.Match(info, @"build(\d{14})");
            Stamp = m.Success ? m.Groups[1].Value : "";
        }

        /// <summary>Czytelny opis wersji, np. „2.2.0 (7.12.2026 15:04)”.</summary>
        public static string Describe(string version, string stamp)
        {
            if (DateTime.TryParseExact(stamp ?? "", "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
                return $"{version} ({utc.ToLocalTime():d.MM.yyyy HH:mm})";
            return version ?? "?";
        }

        /// <summary>Czy kompilacja <paramref name="other"/> jest starsza od tej (brak znacznika = bardzo stara).</summary>
        public static bool IsOlder(string other) =>
            Stamp.Length > 0 && string.CompareOrdinal(other ?? "", Stamp) < 0;
    }
}
