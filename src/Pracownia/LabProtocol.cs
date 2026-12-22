using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace StraznikPracowni
{
    /// <summary>
    /// Wspólne ustalenia konsoli i agenta: porty, format wiadomości.
    /// Połączenie TCP jest szyfrowane TLS 1.2 i obie strony pokazują certyfikat:
    /// agent wpuszcza tylko konsolę, której klucz dostał przy instalacji,
    /// a konsola pamięta klucz każdego agenta (przy pierwszym połączeniu).
    /// Wiadomość = 4 bajty długości (big-endian) + JSON w UTF-8.
    /// </summary>
    internal static class LabProtocol
    {
        public const int TcpPort = 47810;      // polecenia (TLS)
        public const int DiscoveryPort = 47811; // wyszukiwanie agentów w sieci (UDP, rozgłoszenie)
        public const string DiscoverMagic = "STRAZNIK-PRACOWNI?1";
        public const string DiscoverReply = "STRAZNIK-PRACOWNI!1";
        public const int Version = 1;
        private const int MaxMessage = 16 * 1024 * 1024;

        public static string ToJson(object value) => new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(value);

        public static Dictionary<string, object> FromJson(string json) =>
            new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json);

        public static void Write(Stream stream, object message)
        {
            byte[] body = Encoding.UTF8.GetBytes(ToJson(message));
            byte[] head = { (byte)(body.Length >> 24), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length };
            stream.Write(head, 0, 4);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        /// <summary>Czyta jedną wiadomość; null = druga strona zakończyła połączenie.</summary>
        public static Dictionary<string, object> Read(Stream stream)
        {
            byte[] head = new byte[4];
            if (!ReadExactly(stream, head, allowEof: true)) return null;
            int length = (head[0] << 24) | (head[1] << 16) | (head[2] << 8) | head[3];
            if (length < 0 || length > MaxMessage) throw new InvalidDataException("Nieprawidłowa długość wiadomości.");
            byte[] body = new byte[length];
            ReadExactly(stream, body, allowEof: false);
            return FromJson(Encoding.UTF8.GetString(body));
        }

        private static bool ReadExactly(Stream stream, byte[] buffer, bool allowEof)
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int n = stream.Read(buffer, read, buffer.Length - read);
                if (n == 0)
                {
                    if (allowEof && read == 0) return false;
                    throw new EndOfStreamException("Połączenie zostało przerwane.");
                }
                read += n;
            }
            return true;
        }

        // ---------- Odczyt pól z JSON (JavaScriptSerializer zwraca int/long/decimal/ArrayList…) ----------

        public static string Str(this IDictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : null;

        public static bool Bool(this IDictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v is bool b && b;

        public static long Long(this IDictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v != null ? Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture) : 0;

        public static List<string> List(this IDictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v is IEnumerable e && !(v is string)
                ? e.Cast<object>().Where(o => o != null).Select(o => o.ToString()).ToList()
                : new List<string>();

        public static Dictionary<string, object> Dict(this IDictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) ? v as Dictionary<string, object> : null;
    }
}
