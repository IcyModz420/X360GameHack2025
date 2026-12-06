using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace X360GameHack.Core.Formats
{
    /// <summary>
    /// Call of Duty: Black Ops II (Xbox 360, "TAffx100" / "TAff0100" / "TAffu100", version 0x92 big-endian). Layout facts
    /// from OpenAssetTools' published T6 loader (read 2026-11-27; our own code) and proven on his 172 BO2 fastfiles:
    /// - signed: 0x0C "PHEEBs71", 0x14 4 zero bytes, 0x18 zone name (32), 0x38 RSA signature (256); chunks from 0x138.
    /// - chunk = u32 BE size (at most 0x8000; 0 ends) + data; before a size, if it would cross a 512 KB boundary of the file,
    ///   the rest up to that boundary is padding. Chunk k belongs to stream k % 4.
    /// - each stream is Salsa20 (key below, 8-byte IV) whose IV comes from a 16000-byte table built from the zone name and
    ///   changed after every chunk by the SHA-1 of the decrypted chunk.
    /// - decrypted chunk: "TAffx100" = XMemCompress LZX frames (window 2^17), "TAff0100" = raw deflate; every chunk on its own.
    /// - writing: every chunk holds one short LZX frame with a stored block (valid LZX; the file gets bigger), encrypted
    ///   with the same Salsa20 chain. The RSA signature covers the final IV table, so an edited signed file needs a patched XEX.
    /// - zone: 40-byte header (size, external size, 8 blocks), then the asset list.
    /// </summary>
    public sealed partial class CodFastFile
    {
        private static readonly byte[] Bo2XenonKey = { 0x0E, 0x50, 0xF4, 0x9F, 0x41, 0x23, 0x17, 0x09, 0x60, 0x38, 0x66, 0x56, 0x22, 0xDD, 0x09, 0x13, 0x32, 0xA2, 0x09, 0xBA, 0x0A, 0x05, 0xA0, 0x0E, 0x13, 0x77, 0xCE, 0xDB, 0x0A, 0x3C, 0xB1, 0xD3 };
        public const int Bo2ZoneHeader = 40;
        // Measured on all 172 of his BO2 fastfiles: every chunk is its own LZX stream (window 2^17), not a continuation.
        private const bool Bo2IndependentChunks = true;

        private void ReadBo2(byte[] b)
        {
            bool signed = Kind.Magic != "TAffu100";
            int pos = signed ? 0x138 : 0x0C;
            if (b.Length < pos + 4) throw new InvalidDataException("The Black Ops II header is cut short.");
            _bo2Head = new byte[pos];
            Buffer.BlockCopy(b, 0, _bo2Head, 0, pos);
            if (signed)
            {
                if (Encoding.ASCII.GetString(b, 0x0C, 8) != "PHEEBs71") throw new InvalidDataException("No PHEEBs71 header where the signed layout puts it.");
                ZoneName = Encoding.ASCII.GetString(b, 0x18, 32).TrimEnd('\0');
            }
            if (ZoneName.Length == 0) throw new InvalidDataException("The zone name (needed to decrypt) is missing.");
            bool lzx = Kind.Magic == "TAffx100";

            var table = Bo2IvTable(ZoneName);
            var index = new int[4];
            // LZX keeps its state across all the chunks of one stream: each stream is one LZX stream cut into chunks. The
            // packed frames of a stream are joined and decoded at once, then cut back into the chunks' outputs, in chunk order.
            var packed = new[] { new MemoryStream(), new MemoryStream(), new MemoryStream(), new MemoryStream() };
            var outTotal = new long[4];
            var order = new List<(int Stream, int Out)>();
            var plainChunks = new List<byte[]>();
            int chunk = 0;
            using (var sha = SHA1.Create())
                while (pos + 4 <= b.Length)
                {
                    if (pos % 0x80000 + 4 > 0x80000) pos += 0x80000 - pos % 0x80000;
                    if (pos + 4 > b.Length) break;
                    int size = (int)BE.U32(b, pos); pos += 4;
                    if (size == 0) break;
                    if (size > 0x8000 || pos + size > b.Length) throw new InvalidDataException("Chunk " + chunk + " has a bad size (" + size + ").");
                    int s = chunk % 4;
                    var data = new byte[size];
                    Buffer.BlockCopy(b, pos, data, 0, size); pos += size;
                    var iv = new byte[8];
                    Buffer.BlockCopy(table, index[s] * 80 + s * 20, iv, 0, 8);
                    Salsa20(Bo2XenonKey, iv, data);
                    var h = sha.ComputeHash(data);
                    index[s] = (index[s] + 1) % 200;
                    for (int j = 0; j < 20; j++) table[index[s] * 80 + s * 20 + j] ^= h[j];
                    if (lzx && Bo2IndependentChunks)
                    {
                        var one = new MemoryStream(); int outN = CollectFrames(data, one);
                        plainChunks.Add(outN == 0 ? new byte[0] : LzxDecoder.Decompress(one.ToArray(), outN, 17, false));
                    }
                    else if (lzx)
                    {
                        int outN = CollectFrames(data, packed[s]);
                        outTotal[s] += outN;
                        order.Add((s, outN));
                    }
                    else plainChunks.Add(RawInflate(data));
                    chunk++;
                }
            var zone = new MemoryStream();
            if (lzx && !Bo2IndependentChunks)
            {
                var outs = new byte[4][];
                for (int s = 0; s < 4; s++)
                {
                    if (outTotal[s] > int.MaxValue - 0x10000) throw new InvalidDataException("A stream is larger than 2 GB.");
                    outs[s] = outTotal[s] == 0 ? new byte[0] : LzxDecoder.Decompress(packed[s].ToArray(), (int)outTotal[s], 17, false);
                }
                var at = new int[4];
                foreach (var (s, n) in order) { zone.Write(outs[s], at[s], n); at[s] += n; }
            }
            else foreach (var p in plainChunks) zone.Write(p, 0, p.Length);
            Zone = zone.ToArray();
            if (Zone.Length < Bo2ZoneHeader || BE.U32(Zone, 0) + (long)Bo2ZoneHeader != Zone.Length)
                throw new InvalidDataException("The zone size field does not match what the chunks gave (" + Zone.Length + " bytes).");
            ParseZoneBo2();
        }

        private byte[] _bo2Head;

        private byte[] Bo2ToBytes()
        {
            if (Kind.Magic != "TAffx100" && Kind.Magic != "TAff0100") throw new NotSupportedException("Saving this kind of Black Ops II fastfile (" + Kind.Magic + ") is not built yet.");
            bool lzx = Kind.Magic == "TAffx100";
            var o = new MemoryStream();
            o.Write(_bo2Head, 0, _bo2Head.Length);
            var table = Bo2IvTable(ZoneName);
            var index = new int[4];
            const int Piece = 0x7F00;                       // keeps a chunk with its frame and block headers under 0x8000
            int chunk = 0;
            using (var sha = SHA1.Create())
                for (int at = 0; at < Zone.Length; at += Piece, chunk++)
                {
                    int n = Math.Min(Piece, Zone.Length - at);
                    byte[] plain = lzx ? StoredLzxChunk(Zone, at, n) : DeflateRaw(Zone, at, n);
                    int s = chunk % 4;
                    var h = sha.ComputeHash(plain);                 // the hash is taken over the decrypted chunk
                    var iv = new byte[8];
                    Buffer.BlockCopy(table, index[s] * 80 + s * 20, iv, 0, 8);
                    var enc = (byte[])plain.Clone();
                    Salsa20(Bo2XenonKey, iv, enc);
                    index[s] = (index[s] + 1) % 200;
                    for (int j = 0; j < 20; j++) table[index[s] * 80 + s * 20 + j] ^= h[j];
                    PadTo512K(o);
                    o.WriteByte((byte)(enc.Length >> 24)); o.WriteByte((byte)(enc.Length >> 16)); o.WriteByte((byte)(enc.Length >> 8)); o.WriteByte((byte)enc.Length);
                    o.Write(enc, 0, enc.Length);
                }
            PadTo512K(o);
            o.Write(new byte[4], 0, 4);                     // size 0 = end of the chunks
            return o.ToArray();
        }

        private static void PadTo512K(MemoryStream o) { long p = o.Position; if (p % 0x80000 + 4 > 0x80000) o.Write(new byte[0x80000 - p % 0x80000], 0, (int)(0x80000 - p % 0x80000)); }

        /// <summary>One short XMemCompress frame holding an LZX stored block of <paramref name="n"/> bytes.</summary>
        internal static byte[] StoredLzxChunk(byte[] z, int at, int n)
        {
            var c = new MemoryStream();
            ulong bits = 0; int count = 0;
            void Put(uint v, int width) { bits = (bits << width) | (v & ((1u << width) - 1)); count += width; }
            Put(0, 1); Put(3, 3); Put((uint)(n >> 8), 16); Put((uint)(n & 0xFF), 8);
            Put(0, (16 - count % 16) % 16);
            for (int k = count - 16; k >= 0; k -= 16) { uint w = (uint)(bits >> k) & 0xFFFF; c.WriteByte((byte)w); c.WriteByte((byte)(w >> 8)); }
            for (int r = 0; r < 3; r++) { c.WriteByte(1); c.WriteByte(0); c.WriteByte(0); c.WriteByte(0); }
            c.Write(z, at, n);
            var frame = new MemoryStream();
            frame.WriteByte(0xFF); frame.WriteByte((byte)(n >> 8)); frame.WriteByte((byte)n); frame.WriteByte((byte)(c.Length >> 8)); frame.WriteByte((byte)c.Length);
            c.Position = 0; c.CopyTo(frame);
            return frame.ToArray();
        }

        private static byte[] DeflateRaw(byte[] z, int at, int n)
        {
            var ms = new MemoryStream();
            using (var d = new DeflateStream(ms, CompressionLevel.Optimal, true)) d.Write(z, at, n);
            return ms.ToArray();
        }

        /// <summary>The IV table: the zone name's characters (31 at most), each 4 times, round and round, 16000 bytes.</summary>
        private static byte[] Bo2IvTable(string name)
        {
            var t = new byte[16000];
            int n = Math.Min(name.Length, 31), k = 0;
            for (int i = 0; i < t.Length; i += 4) { for (int j = 0; j < 4; j++) t[i + j] = (byte)name[k]; k = (k + 1) % n; }
            return t;
        }

        /// <summary>Strips the XMemCompress frame headers of one chunk, adding its packed bytes to <paramref name="into"/>. Returns the output size.</summary>
        private static int CollectFrames(byte[] p, MemoryStream into)
        {
            int q = 0, total = 0;
            while (q + 2 <= p.Length)
            {
                int outSize = 0x8000, cSize;
                if (p[q] == 0xFF) { if (q + 5 > p.Length) break; outSize = (p[q + 1] << 8) | p[q + 2]; cSize = (p[q + 3] << 8) | p[q + 4]; q += 5; }
                else { cSize = (p[q] << 8) | p[q + 1]; q += 2; }
                if (cSize == 0) break;
                if (q + cSize > p.Length) throw new InvalidDataException("An LZX frame runs past the end of its chunk.");
                into.Write(p, q, cSize); q += cSize; total += outSize;
            }
            return total;
        }

        private static byte[] RawInflate(byte[] data)
        {
            using (var d = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress))
            using (var o = new MemoryStream()) { d.CopyTo(o); return o.ToArray(); }
        }

        private static uint Rotl(uint v, int c) => (v << c) | (v >> (32 - c));

        /// <summary>Salsa20/20 with a 32-byte key, 8-byte nonce and a block counter from 0 - XORs <paramref name="data"/> in place.</summary>
        internal static void Salsa20(byte[] key, byte[] iv, byte[] data)
        {
            uint U(byte[] a, int o) => (uint)(a[o] | a[o + 1] << 8 | a[o + 2] << 16 | a[o + 3] << 24);
            const uint c0 = 0x61707865, c1 = 0x3320646E, c2 = 0x79622D32, c3 = 0x6B206574;   // "expand 32-byte k"
            var s = new uint[] { c0, U(key, 0), U(key, 4), U(key, 8), U(key, 12), c1, U(iv, 0), U(iv, 4), 0, 0, c2, U(key, 16), U(key, 20), U(key, 24), U(key, 28), c3 };
            var x = new uint[16];
            for (int pos = 0; pos < data.Length; pos += 64)
            {
                Array.Copy(s, x, 16);
                for (int r = 0; r < 10; r++)
                {
                    x[4] ^= Rotl(x[0] + x[12], 7); x[8] ^= Rotl(x[4] + x[0], 9); x[12] ^= Rotl(x[8] + x[4], 13); x[0] ^= Rotl(x[12] + x[8], 18);
                    x[9] ^= Rotl(x[5] + x[1], 7); x[13] ^= Rotl(x[9] + x[5], 9); x[1] ^= Rotl(x[13] + x[9], 13); x[5] ^= Rotl(x[1] + x[13], 18);
                    x[14] ^= Rotl(x[10] + x[6], 7); x[2] ^= Rotl(x[14] + x[10], 9); x[6] ^= Rotl(x[2] + x[14], 13); x[10] ^= Rotl(x[6] + x[2], 18);
                    x[3] ^= Rotl(x[15] + x[11], 7); x[7] ^= Rotl(x[3] + x[15], 9); x[11] ^= Rotl(x[7] + x[3], 13); x[15] ^= Rotl(x[11] + x[7], 18);
                    x[1] ^= Rotl(x[0] + x[3], 7); x[2] ^= Rotl(x[1] + x[0], 9); x[3] ^= Rotl(x[2] + x[1], 13); x[0] ^= Rotl(x[3] + x[2], 18);
                    x[6] ^= Rotl(x[5] + x[4], 7); x[7] ^= Rotl(x[6] + x[5], 9); x[4] ^= Rotl(x[7] + x[6], 13); x[5] ^= Rotl(x[4] + x[7], 18);
                    x[11] ^= Rotl(x[10] + x[9], 7); x[8] ^= Rotl(x[11] + x[10], 9); x[9] ^= Rotl(x[8] + x[11], 13); x[10] ^= Rotl(x[9] + x[8], 18);
                    x[12] ^= Rotl(x[15] + x[14], 7); x[13] ^= Rotl(x[12] + x[15], 9); x[14] ^= Rotl(x[13] + x[12], 13); x[15] ^= Rotl(x[14] + x[13], 18);
                }
                for (int i = 0; i < 16 && pos + 4 * i < data.Length; i++)
                {
                    uint v = x[i] + s[i];
                    for (int k = 0; k < 4 && pos + 4 * i + k < data.Length; k++) data[pos + 4 * i + k] ^= (byte)(v >> (8 * k));
                }
                if (++s[8] == 0) s[9]++;
            }
        }

        /// <summary>BO2 asset list: {strings, ptr, depends, ptr, assets, ptr} at 40, string pointers + strings, depend pointers + names, entries.</summary>
        private void ParseZoneBo2()
        {
            var z = Zone;
            int nstr = (int)BE.U32(z, 40), ndep = (int)BE.U32(z, 48), nass = (int)BE.U32(z, 56);
            if (nstr < 0 || ndep < 0 || nass < 0 || nstr > z.Length / 4 || ndep > z.Length / 4 || nass > z.Length / 8) throw new InvalidDataException("The asset list is damaged.");
            ScriptStringCount = nstr; AssetCount = nass;
            int p = 64;
            p = SkipStrings(z, p, nstr, BE.U32(z, 44) != 0);
            p = SkipStrings(z, p, ndep, BE.U32(z, 52) != 0);
            if (p + 8L * nass > z.Length) throw new InvalidDataException("The asset list is cut short.");
            for (int i = 0; i < nass; i++) { int t = (int)BE.U32(z, p + 8 * i); AssetTypeCounts[t] = AssetTypeCounts.TryGetValue(t, out int c) ? c + 1 : 1; }
            p += 8 * nass;
            FindRawFiles(p);   // BO2 raw files and script parse trees share the World at War record shape {name, len, buffer}
        }

        private static int SkipStrings(byte[] z, int p, int count, bool present)
        {
            if (!present || count == 0) return p;
            var ptrs = new uint[count];
            for (int i = 0; i < count; i++) ptrs[i] = BE.U32(z, p + 4 * i);
            p += 4 * count;
            foreach (uint x in ptrs)
                if (x == 0xFFFFFFFF) { int e = Array.IndexOf(z, (byte)0, p); if (e < 0) throw new InvalidDataException("A name in the asset list is cut short."); p = e + 1; }
            return p;
        }
    }
}
