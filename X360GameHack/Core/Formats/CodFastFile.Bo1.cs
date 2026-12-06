using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace X360GameHack.Core.Formats
{
    /// <summary>
    /// Call of Duty: Black Ops (BO1, Xbox 360, "IWff0100" version 0x1D9). Facts from the published BO1 decrypter notes
    /// (read 2026-11-27; our own code), proven on his BO1 fastfiles:
    /// - 0x0C u32, 0x10 "PHEEBs71", 0x18 u32, 0x1C zone name (32), 0x3C RSA signature (256); chunks from 0x13C.
    /// - chunk = u32 BE size (0 ends; no 512 KB padding, unlike Black Ops II) + data; chunk k is stream k % 4. Salsa20 (key below,
    ///   8-byte IV): IV = table[index * 80 + stream * 20], a 4000-byte table built from the zone name (its characters, each 4
    ///   times, round and round); after each chunk the SHA-1 of the decrypted chunk is XORed into that stream's next row;
    ///   the index wraps at 50 (Black Ops II: same layout, 16000 bytes, wraps at 200).
    /// - decrypted chunk = raw deflate on its own. Zone: World at War's layout (36-byte header, then the asset list).
    /// </summary>
    public sealed partial class CodFastFile
    {
        private const int Bo1RawFileType = 0x25;
        private static readonly byte[] Bo1XenonKey = { 0x1A, 0xC1, 0xD1, 0x2D, 0x52, 0x7C, 0x59, 0xB4, 0x0E, 0xCA, 0x61, 0x91, 0x20, 0xFF, 0x82, 0x17, 0xCC, 0xFF, 0x09, 0xCD, 0x16, 0x89, 0x6F, 0x81, 0xB8, 0x29, 0xC7, 0xF5, 0x27, 0x93, 0x40, 0x5D };
        private byte[] _bo1Head;


        private void ReadBo1(byte[] b)
        {
            if (b.Length < 0x140 || Encoding.ASCII.GetString(b, 0x10, 8) != "PHEEBs71") throw new InvalidDataException("No PHEEBs71 header where the Black Ops layout puts it.");
            // the name ends at the first byte that is not a printable character (patch_mp.ff has "patch_mp" then 0x02)
            int nl = 0; while (nl < 32 && b[0x1C + nl] >= 0x20 && b[0x1C + nl] < 0x7F) nl++;
            ZoneName = Encoding.ASCII.GetString(b, 0x1C, nl);
            if (ZoneName.Length == 0) throw new InvalidDataException("The zone name (needed to decrypt) is missing.");
            _bo1Head = new byte[0x13C];
            Buffer.BlockCopy(b, 0, _bo1Head, 0, 0x13C);
            // measured on his files: 4 streams round robin, table [index][stream][20] like Black Ops II but only 4000 bytes:
            // the index wraps at 50 (chunk 201 of code_post_gfx.ff = stream 1 index 50 proved it)
            var table = Bo1IvTable(ZoneName);
            var index = new int[4];
            var zone = new MemoryStream();
            int pos = 0x13C, chunk = 0;
            using (var sha = SHA1.Create())
                while (pos + 4 <= b.Length)
                {
                    if (pos + 4 > b.Length) break;                                  // Black Ops pads nothing (measured: padding broke common_zombie.ff)
                    int size = (int)BE.U32(b, pos); pos += 4;
                    if (size == 0) break;
                    if (size < 0 || pos + size > b.Length) throw new InvalidDataException("Chunk " + chunk + " has a bad size (" + size + ").");
                    int s = chunk % 4;
                    var data = new byte[size];
                    Buffer.BlockCopy(b, pos, data, 0, size); pos += size;
                    var iv = new byte[8];
                    Buffer.BlockCopy(table, index[s] * 80 + s * 20, iv, 0, 8);
                    Salsa20(Bo1XenonKey, iv, data);
                    var h = sha.ComputeHash(data);
                    index[s] = (index[s] + 1) % 50;
                    for (int j = 0; j < 20; j++) table[index[s] * 80 + s * 20 + j] ^= h[j];
                    var plain = RawInflate(data);
                    zone.Write(plain, 0, plain.Length);
                    chunk++;
                }
            Zone = zone.ToArray();
            if (Zone.Length < WawZoneHeader || BE.U32(Zone, 0) + (long)WawZoneHeader != Zone.Length)
                throw new InvalidDataException("The zone size field does not match what the chunks gave (" + Zone.Length + " bytes).");
            ParseZone();
        }

        // Xbox 360 T5 stores GSC and CSC source as a big-endian inflated size, packed size, and a
        // zlib stream. The enclosing raw-file record keeps its fixed length when the stream shrinks.
        private bool ReadBo1ScriptRecord(CodRawFile file)
        {
            const int header = 8;
            if (file.Length < header + 8) return false;
            int payload = file.DataOffset + header;
            int room = file.Length - header;
            uint size = BE.U32(Zone, file.DataOffset), packed = BE.U32(Zone, file.DataOffset + 4);
            int cmf = Zone[payload], flg = Zone[payload + 1];
            if (size == 0 || size > 0x1000000 || packed < 8 || packed > room || (cmf & 15) != 8
                || (cmf >> 4) > 7 || (flg & 0x20) != 0 || ((cmf << 8) | flg) % 31 != 0) return false;
            byte[] plain;
            try { plain = Unzlib(Zone, payload, (int)packed, (int)size, exactLength: true); }
            catch (InvalidDataException) { return false; }
            bool badChecksum = Adler32(plain) != BE.U32(Zone, payload + (int)packed - 4);
            int textLength = plain.Length;
            while (textLength > 0 && plain[textLength - 1] == 0) textLength--;
            if (!IsTextRange(plain, 0, textLength)) return false;
            if (badChecksum)
            {
                // These records can contain complete source text even though the zlib trailer fails validation.
                // Only accept a complete text payload in exactly that slot, and expose it read-only.
                if (packed != room || textLength != plain.Length || Array.IndexOf(plain, (byte)'\n') < 0) return false;
            }
            else if (textLength == plain.Length) return false;
            file.DataOffset = payload;
            file.CompressedLength = room;
            file.Length = textLength;
            file.PackedTerminatorBytes = plain.Length - textLength;
            file.TrailingZeros = 0;
            file.BadScriptChecksum = badChecksum;
            file.IsText = file.Compressed = true;
            return true;
        }

        private static byte[] Bo1IvTable(string name)
        {
            var t = new byte[4000];
            int n = Math.Min(name.Length, 32), k = 0;
            for (int i = 0; i < t.Length; i += 4) { for (int j = 0; j < 4; j++) t[i + j] = (byte)name[k]; k = (k + 1) % n; }
            return t;
        }

        /// <summary>Writes the zone back: 32 KB pieces, each raw-deflated and encrypted with the same Salsa20 chain.</summary>
        private byte[] Bo1ToBytes()
        {
            var o = new MemoryStream();
            o.Write(_bo1Head, 0, _bo1Head.Length);
            var table = Bo1IvTable(ZoneName);
            var index = new int[4];
            int chunk = 0;
            using (var sha = SHA1.Create())
                for (int at = 0; at < Zone.Length; at += 0x8000, chunk++)
                {
                    int s = chunk % 4;
                    var plain = DeflateRaw(Zone, at, Math.Min(0x8000, Zone.Length - at));
                    var h = sha.ComputeHash(plain);
                    var iv = new byte[8];
                    Buffer.BlockCopy(table, index[s] * 80 + s * 20, iv, 0, 8);
                    var enc = (byte[])plain.Clone();
                    Salsa20(Bo1XenonKey, iv, enc);
                    index[s] = (index[s] + 1) % 50;
                    for (int j = 0; j < 20; j++) table[index[s] * 80 + s * 20 + j] ^= h[j];
                    o.WriteByte((byte)(enc.Length >> 24)); o.WriteByte((byte)(enc.Length >> 16)); o.WriteByte((byte)(enc.Length >> 8)); o.WriteByte((byte)enc.Length);
                    o.Write(enc, 0, enc.Length);
                }
            o.Write(new byte[4], 0, 4);
            return o.ToArray();
        }
    }
}
