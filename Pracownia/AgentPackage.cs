using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace StraznikPracowni
{
    /// <summary>
    /// Instalator agenta w jednym pliku: zwykły StraznikPracowni.exe + dopisany na końcu klucz konsoli
    /// (certyfikat publiczny nauczyciela). Windows i .NET ignorują dane dopisane za programem,
    /// a program po uruchomieniu znajduje w sobie klucz i proponuje instalację agenta.
    /// Układ końcówki pliku: [certyfikat DER][4 bajty długości][znacznik].
    /// </summary>
    internal static class AgentPackage
    {
        public const string DownloadName = "Agent-Straznika-Pracowni.exe";
        private static readonly byte[] Marker = Encoding.ASCII.GetBytes("STRAZNIK-PRACOWNI-KLUCZ-KONSOLI-1");

        private static string CurrentExe => Process.GetCurrentProcess().MainModule.FileName;

        /// <summary>Plik do pobrania: program (bez ewentualnego starego klucza) + klucz tej konsoli.</summary>
        public static byte[] Build()
        {
            byte[] exe = ProgramBytes(File.ReadAllBytes(CurrentExe));
            byte[] cert = LabKeys.ConsoleCertificate().Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert);
            using (var ms = new MemoryStream(exe.Length + cert.Length + 64))
            {
                ms.Write(exe, 0, exe.Length);
                ms.Write(cert, 0, cert.Length);
                ms.Write(BitConverter.GetBytes(cert.Length), 0, 4);
                ms.Write(Marker, 0, Marker.Length);
                return ms.ToArray();
            }
        }

        /// <summary>Klucz konsoli dopisany do uruchomionego programu; null = zwykły program.</summary>
        public static byte[] EmbeddedConsoleCert()
        {
            try { return Split(File.ReadAllBytes(CurrentExe)).Cert; }
            catch { return null; }
        }

        /// <summary>Sam program – bez dopisanego klucza (taki trafia do Program Files).</summary>
        public static byte[] ProgramBytes(byte[] file) => Split(file).Exe;

        private static (byte[] Exe, byte[] Cert) Split(byte[] file)
        {
            int tail = Marker.Length + 4;
            if (file.Length > tail && Marker.SequenceEqual(file.Skip(file.Length - Marker.Length)))
            {
                int len = BitConverter.ToInt32(file, file.Length - tail);
                int start = file.Length - tail - len;
                if (len > 0 && len < 64 * 1024 && start > 0)
                    return (file.Take(start).ToArray(), file.Skip(start).Take(len).ToArray());
            }
            return (file, null);
        }
    }
}
