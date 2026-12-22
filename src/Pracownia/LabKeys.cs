using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace StraznikPracowni
{
    /// <summary>
    /// Klucze pracowni.
    /// Konsola (komputer nauczyciela): certyfikat z kluczem prywatnym zaszyfrowanym przez Windows (DPAPI)
    ///   na koncie nauczyciela – %APPDATA%\StraznikPracowni\konsola.key. Publiczna część („nauczyciel.cer”)
    ///   trafia do instalatora agenta.
    /// Agent (komputer ucznia): własny certyfikat w magazynie komputera + lista zaufanych konsol w HKLM
    ///   (zmienić może je tylko administrator).
    /// </summary>
    internal static class LabKeys
    {
        public const string AgentRegKey = @"SOFTWARE\StraznikPracowni\Agent";
        private const string TrustedValue = "ZaufaneKonsole"; // odciski SHA-256 certyfikatów konsol
        private const string CertValue = "Certyfikat";        // odcisk (thumbprint) certyfikatu agenta w LocalMachine\My

        public static readonly string ConsoleFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StraznikPracowni");

        private static readonly byte[] Entropy = { 0x53, 0x50, 0x2D, 0x6B, 0x6F, 0x6E, 0x73, 0x6F, 0x6C, 0x61 };

        // ---------- Wspólne ----------

        /// <summary>Odcisk SHA-256 certyfikatu (szesnastkowo) – po nim rozpoznajemy konsolę i agentów.</summary>
        public static string Fingerprint(X509Certificate cert)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(cert.GetRawCertData())).Replace("-", "");
        }

        /// <summary>Krótka, czytelna postać odcisku do porównania „na oko”, np. „3F9A-12C4-77B0-E1D2”.</summary>
        public static string ShortFingerprint(string fingerprint) =>
            string.IsNullOrEmpty(fingerprint) || fingerprint.Length < 16 ? fingerprint ?? ""
                : string.Join("-", Enumerable.Range(0, 4).Select(i => fingerprint.Substring(i * 4, 4)));

        /// <summary>Nowy certyfikat z własnym podpisem (RSA 2048, ważny 30 lat) jako PFX bez hasła.</summary>
        public static byte[] CreateSelfSignedPfx(string commonName, bool server)
        {
            using (var rsa = RSA.Create(2048))
            {
                var req = new CertificateRequest("CN=" + commonName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
                req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
                {
                    new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2"), // serverAuth / clientAuth
                }, false));
                using (var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-2), DateTimeOffset.Now.AddYears(30)))
                    return cert.Export(X509ContentType.Pfx, "");
            }
        }

        // ---------- Konsola nauczyciela ----------

        private static X509Certificate2 _console;

        /// <summary>Certyfikat konsoli (tworzony przy pierwszym użyciu).</summary>
        public static X509Certificate2 ConsoleCertificate(string folder = null)
        {
            if (_console != null && folder == null) return _console;
            folder = folder ?? ConsoleFolder;
            string file = Path.Combine(folder, "konsola.key");

            byte[] pfx;
            if (File.Exists(file))
                pfx = ProtectedData.Unprotect(File.ReadAllBytes(file), Entropy, DataProtectionScope.CurrentUser);
            else
            {
                pfx = CreateSelfSignedPfx("Straznik Pracowni - konsola " + Environment.MachineName, server: false);
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(file, ProtectedData.Protect(pfx, Entropy, DataProtectionScope.CurrentUser));
            }

            var cert = new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet);
            if (folder == ConsoleFolder) _console = cert;
            return cert;
        }

        // ---------- Agent ----------

        private static RegistryKey OpenHklm() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        public static HashSet<string> TrustedConsoles()
        {
            using (var hklm = OpenHklm())
            using (var key = hklm.OpenSubKey(AgentRegKey))
                return new HashSet<string>((key?.GetValue(TrustedValue) as string[]) ?? new string[0], StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Dopisuje konsolę do zaufanych (kilku nauczycieli może mieć własne konsole).</summary>
        public static void TrustConsole(string fingerprint)
        {
            var list = TrustedConsoles();
            list.Add(fingerprint.ToUpperInvariant());
            using (var hklm = OpenHklm())
            using (var key = hklm.CreateSubKey(AgentRegKey))
                key.SetValue(TrustedValue, list.ToArray(), RegistryValueKind.MultiString);
        }

        /// <summary>Certyfikat agenta z magazynu komputera; przy pierwszej instalacji – nowy.</summary>
        public static X509Certificate2 AgentCertificate(bool create)
        {
            using (var hklm = OpenHklm())
            using (var key = hklm.CreateSubKey(AgentRegKey))
            using (var store = new X509Store(StoreName.My, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadWrite);
                if (key.GetValue(CertValue) is string thumb)
                {
                    var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumb, false);
                    if (found.Count > 0 && found[0].HasPrivateKey) return found[0];
                }
                if (!create) throw new InvalidOperationException("Brak certyfikatu agenta – zainstaluj agenta ponownie.");

                byte[] pfx = CreateSelfSignedPfx("Straznik Pracowni - agent " + Environment.MachineName, server: true);
                var cert = new X509Certificate2(pfx, "", X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet);
                store.Add(cert);
                key.SetValue(CertValue, cert.Thumbprint, RegistryValueKind.String);
                return cert;
            }
        }

        /// <summary>Usuwa certyfikat agenta i jego ustawienia (odinstalowanie).</summary>
        public static void RemoveAgentKeys()
        {
            using (var hklm = OpenHklm())
            {
                using (var key = hklm.OpenSubKey(AgentRegKey))
                    if (key?.GetValue(CertValue) is string thumb)
                        using (var store = new X509Store(StoreName.My, StoreLocation.LocalMachine))
                        {
                            store.Open(OpenFlags.ReadWrite);
                            foreach (var c in store.Certificates.Find(X509FindType.FindByThumbprint, thumb, false))
                                store.Remove(c);
                        }
                hklm.DeleteSubKeyTree(AgentRegKey, false);
            }
        }
    }
}
