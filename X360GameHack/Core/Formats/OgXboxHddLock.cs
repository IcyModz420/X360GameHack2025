using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace X360GameHack.Core.Formats
{
    /// <summary>
    /// Original Xbox ATA hard-drive password derivation (HMAC-SHA1 of drive model + serial keyed by the 16-byte HDDKey)
    /// and unencrypted EEPROM metadata reader.
    /// </summary>
    internal static class OgXboxHddLock
    {
        public sealed class EepromInfo
        {
            public string Serial { get; set; }
            public string MacAddress { get; set; }
            public uint VideoStandard { get; set; }
        }

        /// <summary>Reads the unencrypted hardware fields from a 256-byte Original Xbox EEPROM dump.</summary>
        public static EepromInfo ReadEepromInfo(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length != 256)
                throw new InvalidDataException("An Original Xbox EEPROM dump must be exactly 256 bytes.");
            string serial = Encoding.ASCII.GetString(data, 0x34, 12).TrimEnd('\0', ' ');
            string mac = BitConverter.ToString(data, 0x40, 6).Replace('-', ':');
            uint video = BitConverter.ToUInt32(data, 0x58);
            return new EepromInfo { Serial = serial, MacAddress = mac, VideoStandard = video };
        }

        /// <summary>Parses a 16-byte (32-hex-digit) HDD key, ignoring spaces, hyphens, or colons.</summary>
        public static byte[] ParseHddKey(string hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) throw new ArgumentException("Enter the 16-byte (32 hex character) HDD key.");
            string clean = hex.Trim().Replace(" ", "").Replace("-", "").Replace(":", "");
            if (clean.Length != 32) throw new ArgumentException("The HDD key must be 32 hex characters (16 bytes).");
            var key = new byte[16];
            for (int i = 0; i < 16; i++)
                key[i] = Convert.ToByte(clean.Substring(i * 2, 2), 16);
            return key;
        }

        /// <summary>
        /// Computes the 32-byte ATA Security password for an Original Xbox drive:
        /// HMAC-SHA1(HDDKey, Model.TrimEnd() + Serial.TrimEnd()), zero-padded to 32 bytes.
        /// </summary>
        public static byte[] ComputeAtaPassword(byte[] hddKey, string model, string serial)
        {
            if (hddKey == null || hddKey.Length != 16)
                throw new ArgumentException("HDD key must be 16 bytes.");
            if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(serial))
                throw new ArgumentException("Both the drive model and serial number are required.");
            string m = model.TrimEnd();
            string s = serial.TrimEnd();
            byte[] msg = Encoding.ASCII.GetBytes(m + s);
            byte[] pwd = new byte[32];
            using (var hmac = new HMACSHA1(hddKey))
            {
                byte[] hash = hmac.ComputeHash(msg);
                Buffer.BlockCopy(hash, 0, pwd, 0, 20);
            }
            return pwd;
        }

        /// <summary>Formats the 20-byte significant ATA password (or full 32 bytes) as uppercase hex.</summary>
        public static string FormatPasswordHex(byte[] password32, bool full32 = false)
        {
            int len = full32 ? 32 : 20;
            var sb = new StringBuilder(len * 2);
            for (int i = 0; i < len && i < password32.Length; i++) sb.Append(password32[i].ToString("X2"));
            return sb.ToString();
        }
    }
}
