using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace StraznikPracowni
{
    /// <summary>Włączanie komputerów „magicznym pakietem” (Wake-on-LAN) – wysyła konsola, agent jest wtedy wyłączony.</summary>
    internal static class WakeOnLan
    {
        /// <summary>„E4-54-E8-D0-2C-F6” / „E4:54:…” → 6 bajtów; null, gdy adres jest niepoprawny.</summary>
        public static byte[] ParseMac(string mac)
        {
            if (string.IsNullOrWhiteSpace(mac)) return null;
            string hex = new string(mac.Where(Uri.IsHexDigit).ToArray());
            if (hex.Length != 12) return null;
            var bytes = Enumerable.Range(0, 6).Select(i => byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber)).ToArray();
            return bytes.All(b => b == 0) || bytes.All(b => b == 0xFF) ? null : bytes;
        }

        /// <summary>Pakiet: 6 × 0xFF, potem 16 × adres MAC.</summary>
        public static byte[] MagicPacket(byte[] mac)
        {
            var packet = new byte[6 + 16 * 6];
            for (int i = 0; i < 6; i++) packet[i] = 0xFF;
            for (int i = 0; i < 16; i++) Buffer.BlockCopy(mac, 0, packet, 6 + i * 6, 6);
            return packet;
        }

        /// <summary>
        /// Wysyła pakiet kilka razy na adresy rozgłoszeniowe wszystkich kart (porty 9 i 7) oraz na ostatni znany
        /// adres komputera w jego podsieci /24. Zwraca false, gdy MAC jest niepoprawny.
        /// </summary>
        public static bool Send(string mac, string lastAddress = null)
        {
            var bytes = ParseMac(mac);
            if (bytes == null) return false;
            byte[] packet = MagicPacket(bytes);

            var targets = new HashSet<IPAddress>(LabClient.BroadcastAddresses());
            if (IPAddress.TryParse(lastAddress, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                b[3] = 255;
                targets.Add(new IPAddress(b));
            }

            using (var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true })
            {
                for (int round = 0; round < 3; round++)
                    foreach (var target in targets)
                        foreach (int port in new[] { 9, 7 })
                            try { udp.Send(packet, packet.Length, new IPEndPoint(target, port)); } catch { /* karta bez sieci */ }
            }
            return true;
        }
    }
}
