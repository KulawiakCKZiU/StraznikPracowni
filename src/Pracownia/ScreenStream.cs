using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace StraznikPracowni
{
    /// <summary>
    /// Podgląd ekranu na żywo (wersja testowa). Wspólne elementy agenta i konsoli:
    /// pakiet = [u32 BE długość (typ + dane)][u8 typ][dane], dokładnie jak w PodgladEkranu\StraznikScreen.cpp.
    /// Przechwytywanie i kodowanie robi natywny StraznikScreen.exe (wbudowany w program).
    /// </summary>
    internal static class ScreenProtocol
    {
        public const byte Video = 1, Ping = 2, Pong = 3, Info = 4, Stat = 5, KeyFrame = 6, Input = 7, Display = 11, Jpeg = 12;
        public const string Op = "screen.stream", ShowOp = "screen.show";

        /// <summary>Czyta jeden pakiet; null = koniec strumienia.</summary>
        public static byte[] ReadPacket(Stream s, out byte type)
        {
            type = 0;
            var head = new byte[4];
            if (!ReadAll(s, head, 4)) return null;
            int len = head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3];
            if (len < 1 || len > 64 * 1024 * 1024) throw new IOException("Uszkodzony pakiet podglądu.");
            var body = new byte[len];
            if (!ReadAll(s, body, len)) return null;
            type = body[0];
            return body;
        }

        /// <summary>Pakiet w postaci gotowej do wysłania (z nagłówkiem długości).</summary>
        public static byte[] Build(byte type, byte[] data)
        {
            int len = 1 + (data?.Length ?? 0);
            var p = new byte[4 + len];
            p[0] = (byte)(len >> 24); p[1] = (byte)(len >> 16); p[2] = (byte)(len >> 8); p[3] = (byte)len;
            p[4] = type;
            if (data != null) Buffer.BlockCopy(data, 0, p, 5, data.Length);
            return p;
        }

        /// <summary>Zapisuje pakiet (body = typ + dane, tak jak zwraca ReadPacket).</summary>
        public static void WriteBody(Stream s, byte[] body)
        {
            int len = body.Length;
            s.Write(new[] { (byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len }, 0, 4);
            s.Write(body, 0, len);
        }

        private static bool ReadAll(Stream s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(buf, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        /// <summary>Rozpakowuje wbudowany StraznikScreen.exe do folderu (nazwa z skrótem – nowa wersja = nowy plik).</summary>
        public static string Extract(string folder)
        {
            byte[] exe;
            using (var s = typeof(ScreenProtocol).Assembly.GetManifestResourceStream("StraznikScreen.exe"))
            {
                if (s == null) throw new FileNotFoundException("Program nie zawiera modułu podglądu ekranu.");
                exe = new byte[s.Length];
                s.Read(exe, 0, exe.Length);
            }
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(exe), 0, 6).Replace("-", "").ToLowerInvariant();
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "StraznikScreen-" + hash + ".exe");
            if (!File.Exists(path) || new FileInfo(path).Length != exe.Length) File.WriteAllBytes(path, exe);
            foreach (string old in Directory.GetFiles(folder, "StraznikScreen-*.exe"))
                if (!string.Equals(old, path, StringComparison.OrdinalIgnoreCase))
                    try { File.Delete(old); } catch { /* jeszcze działa – usuniemy następnym razem */ }
            return path;
        }
    }

    /// <summary>Agent: obsługa jednego połączenia „screen.stream” (połączenie służy już tylko podglądowi).</summary>
    internal static class ScreenStream
    {
        /// <summary>Wbudowany StraznikScreen.exe rozpakowany obok agenta (agent uruchomiony ręcznie: folder tymczasowy).</summary>
        internal static string HelperExe()
        {
            bool service = System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem;
            return ScreenProtocol.Extract(service ? AgentInstaller.InstallFolder : Path.Combine(Path.GetTempPath(), "StraznikPracowni"));
        }

        internal static uint ConsoleSession() => WTSGetActiveConsoleSessionId();

        public static void Serve(Stream ssl, TcpClient client, Dictionary<string, object> request, string remote)
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 15000; // konsola wysyła PING co sekundę
            Helper helper;
            // mode "snaps" = obrazki JPEG do kafelków konsoli (480×270, tylko gdy ekran się zmienił, najwyżej co „interval” ms)
            bool snaps = request.Str("mode") == "snaps";
            string what = snaps ? "Obrazki ekranu" : "Podgląd ekranu";
            try
            {
                string exe = HelperExe();
                // mode "thumb" = miniatura do podglądu całej pracowni (480×270, do 10 kl/s)
                helper = snaps
                    ? Helper.Start(exe, "snap loop " + Math.Max(250, Math.Min(10000, request.Long("interval") > 0 ? request.Long("interval") : 1000)))
                    : Helper.Start(exe, "capture" + (request.Str("encoder") == "hw" ? " hw" : "") + (request.Str("mode") == "thumb" ? " thumb" : ""));
            }
            catch (Exception ex)
            {
                LabProtocol.Write(ssl, new Dictionary<string, object> { ["ok"] = false, ["error"] = "Nie udało się uruchomić podglądu: " + ex.Message });
                return;
            }
            AgentLog.Write($"{what}: start ({remote})");
            var writeLock = new object();
            using (helper)
            {
                LabProtocol.Write(ssl, new Dictionary<string, object> { ["ok"] = true });

                // Pomocnik -> konsola: pakiety przekazujemy bez zmian.
                var pump = new Thread(() =>
                {
                    try
                    {
                        for (;;)
                        {
                            var body = ScreenProtocol.ReadPacket(helper.Output, out _);
                            if (body == null) break;
                            lock (writeLock) ScreenProtocol.WriteBody(ssl, body);
                        }
                    }
                    catch { }
                    try { client.Close(); } catch { } // pomocnik się zakończył – kończymy też połączenie
                }) { IsBackground = true, Name = "Podgląd: wysyłanie" };
                pump.Start();

                // Konsola -> agent: PING (odpowiadamy od razu) i prośba o klatkę kluczową.
                try
                {
                    for (;;)
                    {
                        var body = ScreenProtocol.ReadPacket(ssl, out byte type);
                        if (body == null) break;
                        if (type == ScreenProtocol.Ping)
                        {
                            body[0] = ScreenProtocol.Pong;
                            lock (writeLock) ScreenProtocol.WriteBody(ssl, body);
                        }
                        else if (type == ScreenProtocol.KeyFrame || type == ScreenProtocol.Input)
                        {
                            // Prośba o klatkę kluczową albo mysz/klawiatura nauczyciela – pomocnik wykona u ucznia.
                            ScreenProtocol.WriteBody(helper.Input, body);
                            helper.Input.Flush();
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is SocketException) { }
            }
            AgentLog.Write($"{what}: koniec ({remote})");
        }

        /// <summary>
        /// StraznikScreen.exe na koncie systemowym w sesji przy monitorze (pulpit użytkownika; ekran logowania
        /// i okna UAC pomocnik obsługuje sam, przełączając się na pulpit aktywny). Kończy się, gdy zamkniemy mu wejście.
        /// </summary>
        internal sealed class Helper : IDisposable
        {
            public Stream Input, Output;
            public uint Session;                 // sesja przy monitorze, w której działa
            private IntPtr _process;
            private Process _child;

            public bool HasExited =>
                _child != null ? _child.HasExited : _process == IntPtr.Zero || WaitForSingleObject(_process, 0) == 0;

            public static Helper Start(string exe, string args)
            {
                // Agent uruchomiony ręcznie (nie jako usługa systemowa) – zwykły proces potomny, na tym samym pulpicie.
                if (!System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem)
                {
                    var p = Process.Start(new ProcessStartInfo(exe, args)
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                    });
                    return new Helper { Input = p.StandardInput.BaseStream, Output = p.StandardOutput.BaseStream, _child = p,
                                        Session = (uint)Process.GetCurrentProcess().SessionId };
                }
                uint session = WTSGetActiveConsoleSessionId();
                if (session == 0xFFFFFFFF) throw new InvalidOperationException("brak sesji przy monitorze");

                var toChild = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
                var fromChild = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                IntPtr own = IntPtr.Zero, token = IntPtr.Zero;
                var pi = new PROCESS_INFORMATION();
                try
                {
                    if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x01EB, out own)) throw new Win32Exception();
                    if (!DuplicateTokenEx(own, 0x02000000, IntPtr.Zero, 2, 1, out token)) throw new Win32Exception();
                    if (!SetTokenInformation(token, 12 /* TokenSessionId */, ref session, 4)) throw new Win32Exception();
                    var si = new STARTUPINFO
                    {
                        cb = Marshal.SizeOf<STARTUPINFO>(),
                        lpDesktop = @"winsta0\default",
                        dwFlags = 0x100, // STARTF_USESTDHANDLES
                        hStdInput = toChild.ClientSafePipeHandle.DangerousGetHandle(),
                        hStdOutput = fromChild.ClientSafePipeHandle.DangerousGetHandle(),
                        hStdError = IntPtr.Zero,
                    };
                    if (!CreateProcessAsUser(token, null, new StringBuilder("\"" + exe + "\" " + args), IntPtr.Zero, IntPtr.Zero, true,
                            0x08000000 /* CREATE_NO_WINDOW */, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out pi))
                        throw new Win32Exception();
                    toChild.DisposeLocalCopyOfClientHandle();
                    fromChild.DisposeLocalCopyOfClientHandle();
                    CloseHandle(pi.hThread);
                    return new Helper { Input = toChild, Output = fromChild, _process = pi.hProcess, Session = session };
                }
                catch
                {
                    toChild.Dispose(); fromChild.Dispose();
                    if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                    if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                    throw;
                }
                finally
                {
                    if (token != IntPtr.Zero) CloseHandle(token);
                    if (own != IntPtr.Zero) CloseHandle(own);
                }
            }

            public void Dispose()
            {
                try { Input.Dispose(); } catch { } // pomocnik kończy się po zamknięciu wejścia
                if (_process != IntPtr.Zero)
                {
                    if (WaitForSingleObject(_process, 2000) != 0) TerminateProcess(_process, 1);
                    CloseHandle(_process);
                    _process = IntPtr.Zero;
                }
                if (_child != null)
                {
                    if (!_child.WaitForExit(2000)) try { _child.Kill(); } catch { }
                    _child.Dispose();
                }
                try { Output.Dispose(); } catch { }
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }
        private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr newToken);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetTokenInformation(IntPtr token, int infoClass, ref uint info, int length);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder cmd, IntPtr procAttr, IntPtr threadAttr,
            bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
        [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    }
}
