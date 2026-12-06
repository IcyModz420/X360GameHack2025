using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace X360GameHack.Core.Formats
{
    /// <summary>
    /// Call of Duty: Ghosts (Xbox 360, version 0x22E) - measured 2026-11-27 on all 374 fastfiles of his copy, every one
    /// decoding to a zone whose size field is exact:
    /// - 0x00 "IWffu100" / "IWff0100", 0x08 version, 0x0C 12 bytes (01 01 04 04 + 8 zeros), 0x18 u32 count, 0x1C count x
    ///   12-byte image streaming entries, then u32 file size and u32 second size (file size + a fixed amount; meaning not
    ///   proven - a rebuilt file keeps the difference).
    /// - Unsigned: XMemCompress LZX frames (window 2^19): u16 BE packed size per 32 KB of output, FF + u16 output size +
    ///   u16 packed size for a short last frame. A raw (stored) block of odd length is NOT followed by a pad byte.
    /// - Signed: "IWffs100" authed chunks (as World at War, at file offset table end + 8) around those same frames.
    /// - Zone: 36-byte header; asset list {string count, ptr, asset count, ptr, one more word}; raw file (type 0x27) =
    ///   {FFFFFFFF, packed size, size, FFFFFFFF} name\0 + zlib data; script file (type 0x28, compiled GSC) = {FFFFFFFF,
    ///   packed size, size, bytecode size, FFFFFFFF, FFFFFFFF} name\0 + zlib part + bytecode. Script names are paths or
    ///   numbers (the game maps numbers to paths).
    /// Writing: the zone is packed again as LZX stored blocks (valid LZX every decoder reads; the file gets bigger) - not yet
    /// tried on a console.
    /// </summary>
    public sealed partial class CodFastFile
    {
        public const int GhostsRawFileType = 0x27, GhostsScriptFileType = 0x28;
        /// <summary>Xbox 360 MW2 / MW3 asset types: the PC list without the vertex shader and vertex declaration types (measured on his copies).</summary>
        public const int Mw2RawFileType = 0x22, Mw3RawFileType = 0x24, Mw3ScriptFileType = 0x25;
        private byte[] _ghostsHead;      // magic .. the two sizes (unsigned) / .. the two sizes (signed, auth header kept apart)
        private int _ghostsSizesAt;      // offset of the two u32 sizes

        private bool _iwZlib;            // MW2: the zone is one zlib stream; Ghosts / MW3: XMemCompress LZX frames
        private int _zoneHeaderSize = 36, _zoneListSize = 16;

        private void ReadGhosts(byte[] b) => ReadIwStreamed(b, 0x18, false);

        /// <summary>
        /// The header family of Modern Warfare 2 (0x10D), Modern Warfare 3 (0x70) and Ghosts (0x22E) on Xbox 360: a count at
        /// <paramref name="countAt"/> (0x19 for MW2 / MW3 after a byte, a FILETIME and a region; 0x18 for Ghosts), that many
        /// 12-byte streaming entries, u32 file size + u32 second size, then the data (or IWffs100 authed chunks around it).
        /// </summary>
        private void ReadIwStreamed(byte[] b, int countAt, bool zlib)
        {
            if (b.Length < countAt + 12) throw new InvalidDataException("The header is cut short.");
            _iwZlib = zlib;
            long count = BE.U32(b, countAt);
            long sizesAt = countAt + 4 + 12 * count;
            if (sizesAt + 8 > b.Length) throw new InvalidDataException("The image streaming table runs past the end of the file.");
            _ghostsSizesAt = (int)sizesAt;
            _ghostsHead = new byte[_ghostsSizesAt + 8];
            Buffer.BlockCopy(b, 0, _ghostsHead, 0, _ghostsHead.Length);
            byte[] frames; int start;
            if (Kind.Signed)
            {
                int auth = _ghostsSizesAt + 8;
                if (b.Length < auth + 0x2000 || Encoding.ASCII.GetString(b, auth, 8) != "IWffs100") throw new InvalidDataException("No IWffs100 header where the signed layout puts it.");
                frames = ReadAuthedAt(b, auth);
                start = 0;
            }
            else { frames = b; start = _ghostsSizesAt + 8; }
            Zone = zlib ? InflateAll(frames, start) : DecodeFrames(frames, start);
            // zone header: MW2 32 bytes (6 blocks), Ghosts 36 (7 blocks); found from the size field
            _zoneHeaderSize = 0;
            foreach (int h in new[] { 32, 36, 40 }) if (BE.U32(Zone, 0) + (long)h == Zone.Length) { _zoneHeaderSize = h; break; }
            if (_zoneHeaderSize == 0) throw new InvalidDataException("The zone size field does not match what the data gave (" + Zone.Length + " bytes).");
            // asset list: {strings, ptr, assets, ptr} (MW2) or one more word after it (Ghosts) - chosen by which one reads cleanly
            _zoneListSize = Kind.Game == CodGame.Ghosts ? 20 : ListSizeThatFits();
            ParseZone();
        }

        /// <summary>16 or 20: the asset-list size after which the string table and the asset entries read cleanly.</summary>
        private int ListSizeThatFits()
        {
            foreach (int l in new[] { 16, 20 })
            {
                try
                {
                    int h = _zoneHeaderSize, nstr = (int)BE.U32(Zone, h), nass = (int)BE.U32(Zone, h + 8);
                    int p = h + l;
                    if (nstr < 0 || nass <= 0 || nstr > Zone.Length / 4 || p + 4L * nstr > Zone.Length) continue;
                    var ptrs = new uint[nstr];
                    for (int i = 0; i < nstr; i++) ptrs[i] = BE.U32(Zone, p + 4 * i);
                    if (ptrs.Any(x => x != 0 && x != 0xFFFFFFFF)) continue;
                    p += 4 * nstr;
                    foreach (var x in ptrs) if (x == 0xFFFFFFFF) p = Array.IndexOf(Zone, (byte)0, p) + 1;
                    if (p <= 0 || p + 8L * nass > Zone.Length) continue;
                    bool ok = true;
                    for (int i = 0; i < nass && ok; i++) { uint t = BE.U32(Zone, p + 8 * i), q = BE.U32(Zone, p + 8 * i + 4); ok = t < 0x80 && (q == 0xFFFFFFFF || q == 0xFFFFFFFE); }
                    if (ok) return l;
                }
                catch (ArgumentException) { }
            }
            return 16;
        }

        /// <summary>The authed-chunk layout with its "IWffs100" at <paramref name="auth"/>; checks the hash tree like World at War's.</summary>
        private byte[] ReadAuthedAt(byte[] b, int auth)
        {
            HasHashTree = true;
            _authHeader = new byte[0x2000];
            Buffer.BlockCopy(b, auth, _authHeader, 0, 0x2000);
            ZoneName = Encoding.ASCII.GetString(b, auth + 0x12C, 32).TrimEnd('\0');
            var data = new MemoryStream();
            int pos = auth + 0x2000, group = 0;
            using (var sha = SHA256.Create())
            {
                if (!Same(sha.ComputeHash(b, auth + 0x12C, 0x1FD0 - 0x12C), b, auth + 0x0C)) HashTreeOk = false;
                while (pos < b.Length)
                {
                    int hashChunk = pos, hcLen = Math.Min(Chunk, b.Length - pos);
                    if (group < MaxGroups && hcLen == Chunk && !Same(sha.ComputeHash(b, hashChunk, Chunk), b, auth + 0x150 + 32 * group)) HashTreeOk = false;
                    pos += hcLen;
                    for (int k = 0; k < ChunksPerGroup && pos < b.Length; k++)
                    {
                        int n = Math.Min(Chunk, b.Length - pos);
                        // a short final chunk is not checked: in 3 of his 299 signed Ghosts files its stored hash matches neither its bytes, nor
                        // them zero-padded, nor a reused buffer - the rule is unknown (rebuilt files write full chunks that all check out)
                        if (n == Chunk) { CheckedChunks++; if (hcLen < Chunk || !Same(sha.ComputeHash(b, pos, n), b, hashChunk + 32 * k)) BadChunkHashes++; }
                        data.Write(b, pos, n); pos += n;
                    }
                    group++;
                }
            }
            if (BadChunkHashes > 0) HashTreeOk = false;
            return data.ToArray();
        }

        /// <summary>A zlib stream (2-byte header) inflated to its end.</summary>
        private static byte[] InflateAll(byte[] p, int start)
        {
            if (p.Length < start + 2 || (p[start] & 0x0F) != 8) throw new InvalidDataException("The zone is not a zlib stream.");
            using (var d = new DeflateStream(new MemoryStream(p, start + 2, p.Length - start - 2, false), CompressionMode.Decompress))
            using (var o = new MemoryStream()) { d.CopyTo(o); return o.ToArray(); }
        }

        private static byte[] DecodeFrames(byte[] p, int start)
        {
            var comp = new MemoryStream(); long outTotal = 0; int q = start;
            while (q + 2 <= p.Length)
            {
                int outSize = 0x8000, cSize;
                if (p[q] == 0xFF) { if (q + 5 > p.Length) break; outSize = (p[q + 1] << 8) | p[q + 2]; cSize = (p[q + 3] << 8) | p[q + 4]; q += 5; }
                else { cSize = (p[q] << 8) | p[q + 1]; q += 2; }
                if (cSize == 0) break;
                if (q + cSize > p.Length) throw new InvalidDataException("An LZX frame runs past the end of the data.");
                comp.Write(p, q, cSize); q += cSize; outTotal += outSize;
                if (outTotal > int.MaxValue - 0x10000) throw new InvalidDataException("The zone is larger than 2 GB.");
            }
            return LzxDecoder.Decompress(comp.ToArray(), (int)outTotal, 19, false);
        }

        // ---------------- raw files and scripts

        private void FindGhostsFiles(int start)
        {
            var z = Zone;
            for (int i = IndexOfFF(z, start); i >= 0 && i + 16 < z.Length; i = IndexOfFF(z, i + 1))
            {
                uint packed = BE.U32(z, i + 4), size = BE.U32(z, i + 8), f3 = BE.U32(z, i + 12);
                if (f3 == 0xFFFFFFFF && packed > 0 && packed < 0x4000000 && size < 0x4000000)
                {
                    // raw file: {FFFFFFFF, packed, size, FFFFFFFF} name\0 zlib
                    int e = NameEnd(z, i + 16);
                    if (e < 0) continue;
                    string name = Encoding.ASCII.GetString(z, i + 16, e - (i + 16));
                    int ds = e + 1;
                    if (!GoodName(name, ZoneName, true) || ds + packed > z.Length || !ZlibHeader(z, ds)) continue;
                    var rf = new CodRawFile { Name = name, Length = (int)size, CompressedLength = (int)packed, Compressed = true, RecordOffset = i, DataOffset = ds };
                    try { var text = Unzlib(z, ds, (int)packed, (int)size); rf.IsText = IsTextRange(text, 0, text.Length); }
                    catch (InvalidDataException) { continue; }
                    RawFiles.Add(rf);
                }
                else if (f3 == 0xFFFFFFFF && packed == 0 && size < 0x4000000)
                {
                    // raw file kept unpacked (MW2 / MW3): {FFFFFFFF, 0, size, FFFFFFFF} name\0 text\0 - every MW2 zone ends with an empty
                    // one named after the zone; edits work like World at War's (same size, padded)
                    int e = NameEnd(z, i + 16);
                    if (e < 0) continue;
                    string name = Encoding.ASCII.GetString(z, i + 16, e - (i + 16));
                    long ds = e + 1;
                    if (!GoodName(name, ZoneName, true) || ds + size >= z.Length || z[ds + size] != 0) continue;
                    var rf = new CodRawFile { Name = name, Length = (int)size, RecordOffset = i, DataOffset = (int)ds };
                    Classify(rf);
                    RawFiles.Add(rf);
                }
                else if (i + 24 < z.Length && BE.U32(z, i + 16) == 0xFFFFFFFF && BE.U32(z, i + 20) == 0xFFFFFFFF && packed > 0 && packed < 0x4000000 && size < 0x4000000 && f3 < 0x4000000)
                {
                    // script file: {FFFFFFFF, packed, size, bytecode, FFFFFFFF, FFFFFFFF} name\0 zlib bytecode
                    int e = NameEnd(z, i + 24);
                    if (e < 0) continue;
                    string name = Encoding.ASCII.GetString(z, i + 24, e - (i + 24));
                    int ds = e + 1;
                    bool numbered = name.Length > 0 && name.Length < 8 && IsAllDigits(name);
                    if ((!numbered && !GoodName(name, ZoneName, true)) || ds + packed + f3 > z.Length || !ZlibHeader(z, ds)) continue;
                    RawFiles.Add(new CodRawFile { Name = name, Length = (int)size, CompressedLength = (int)packed, Compressed = true, IsCompiledScript = true, BytecodeLength = (int)f3, RecordOffset = i, DataOffset = ds, Alias = numbered ? ScriptToken(name) : null });
                }
            }
            FindSharedNameFiles(start);   // MW2, MW3 and Ghosts all pool their strings
        }

        /// <summary>The script path a numbered name stands for: Ghosts and MW3 keep many script names only as token numbers.</summary>
        private string ScriptToken(string number)
        {
            if (!int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int id)) return null;
            return Kind.Game == CodGame.Ghosts ? GscNamesIw6.Token(id) : Kind.Game == CodGame.MW3 ? GscNamesIw5.Token(id) : null;
        }

        /// <summary>Empty raw files at the end of the zone that share another asset's name string - listed by the zone, not shown (they hold nothing).</summary>
        public int EmptySharedNameFiles { get; private set; }

        /// <summary>
        /// Records whose name is a pointer to a string written earlier: the zone writer keeps each string once, so a script named "16"
        /// reuses the "16" a string table already wrote. Scripts {pointer, packed, size, bytecode, FFFFFFFF, FFFFFFFF} zlib bytecode and raw
        /// files {pointer, packed, size, FFFFFFFF} zlib. The pointer holds a memory-block offset, not a file offset; the gap between the two
        /// is found per group of nearby pointers as the one shift that lands every pointer on the start of a name that fits (a script
        /// token with a path, or a path). Measured on his MW3 copy: mp_dome 20 of 20, patch_survival 5 of 5, patch_mp 8 of 9.
        /// </summary>
        private void FindSharedNameFiles(int start)
        {
            var z = Zone;
            var taken = new HashSet<int>();
            foreach (var r in RawFiles) taken.Add(r.RecordOffset);
            var shared = new List<KeyValuePair<CodRawFile, int>>();
            for (int j = IndexOfFF(z, start); j >= 0 && j + 6 <= z.Length; j = IndexOfFF(z, j + 1))
            {
                if (!ZlibHeader(z, j + 4)) continue;
                bool script = j - 20 >= start && BE.U32(z, j - 4) == 0xFFFFFFFF;
                int i = script ? j - 20 : j - 12;
                if (i < start || taken.Contains(i)) continue;
                uint ptr = BE.U32(z, i), packed = BE.U32(z, i + 4), size = BE.U32(z, i + 8), code = script ? BE.U32(z, i + 12) : 0;
                uint block = ptr >> 28;
                if (block < 1 || block > 7 || packed == 0 || packed > 0x4000000 || size > 0x4000000 || code > 0x4000000) continue;
                int ds = j + 4;
                if (ds + (long)packed + code > z.Length) continue;
                byte[] data;
                try { data = Unzlib(z, ds, (int)packed, (int)size); } catch (InvalidDataException) { continue; }
                if (!script && size == 0 && ds + packed == z.Length) { EmptySharedNameFiles = 1; continue; }   // MW3's empty zone-named last file
                var rf = new CodRawFile { Length = (int)size, CompressedLength = (int)packed, Compressed = true, RecordOffset = i, DataOffset = ds, IsCompiledScript = script, BytecodeLength = (int)code, IsText = !script && IsTextRange(data, 0, data.Length) };
                shared.Add(new KeyValuePair<CodRawFile, int>(rf, (int)(ptr & 0x0FFFFFFF)));
            }
            // MW2's empty zone-named last file, kept unpacked: {pointer, 0, 0, FFFFFFFF} 00
            int t = z.Length - 17;
            if (t > start && z[z.Length - 1] == 0 && BE.U32(z, t + 4) == 0 && BE.U32(z, t + 8) == 0 && BE.U32(z, t + 12) == 0xFFFFFFFF)
            {
                uint block = BE.U32(z, t) >> 28;
                if (block >= 1 && block <= 7) EmptySharedNameFiles = 1;
            }
            if (shared.Count == 0) return;

            var names = ResolveSharedNames(shared.Select(s => s.Value).Distinct().OrderBy(o => o).ToList(), start);
            foreach (var s in shared)
            {
                var rf = s.Key;
                if (names.TryGetValue(s.Value, out string n)) { rf.Name = n; if (rf.IsCompiledScript && IsAllDigits(n)) rf.Alias = ScriptToken(n); }
                else if (!rf.IsCompiledScript) continue;   // a nameless {pointer, packed, size, FFFFFFFF} zlib can be another asset type (Ghosts flood.ff) - only named ones count
                else rf.Name = "(name not found) script at 0x" + rf.RecordOffset.ToString("X");
                RawFiles.Add(rf);
            }
            RawFiles.Sort((a, b) => a.RecordOffset.CompareTo(b.RecordOffset));
        }

        /// <summary>Pointer offset -> name, for the groups of pointers whose shift is unique.</summary>
        private Dictionary<int, string> ResolveSharedNames(List<int> offsets, int start)
        {
            var z = Zone;
            var result = new Dictionary<int, string>();
            var groups = new List<List<int>>();
            foreach (int o in offsets)
            {
                if (groups.Count == 0 || o - groups[groups.Count - 1][groups[groups.Count - 1].Count - 1] > 0x800) groups.Add(new List<int>());
                groups[groups.Count - 1].Add(o);
            }
            foreach (var g in groups)
            {
                long found = long.MinValue; int hits = 0; string[] best = null;
                for (int s = start + 1; s < z.Length; s++)
                {
                    if (z[s - 1] != 0 || z[s] < 0x20 || z[s] > 0x7E) continue;
                    long d = (long)s - g[0];
                    var picked = new string[g.Count];
                    bool all = true;
                    for (int k = 0; k < g.Count && all; k++)
                    {
                        long at = g[k] + d;
                        string n = at > start && at < z.Length && z[at - 1] == 0 ? NameAt((int)at) : null;
                        all = n != null && SharedNameFits(n);
                        picked[k] = n;
                    }
                    if (!all) continue;
                    hits++; found = d; best = picked;
                    if (hits > 1) break;
                }
                if (hits == 1) for (int k = 0; k < g.Count; k++) result[g[k]] = best[k];
            }
            return result;
        }

        private string NameAt(int at)
        {
            var z = Zone;
            int e = at;
            while (e < z.Length && e - at < 200 && z[e] >= 0x20 && z[e] <= 0x7E) e++;
            return e < z.Length && e > at && z[e] == 0 ? Encoding.ASCII.GetString(z, at, e - at) : null;
        }

        /// <summary>A name a shared-name record can have: a script token number that stands for a path, or a path.</summary>
        private bool SharedNameFits(string n)
        {
            if (IsAllDigits(n)) { string p = n.Length < 8 && n[0] != '0' ? ScriptToken(n) : null; return p != null && p.IndexOf('/') > 0; }
            return GoodName(n, null) && n.IndexOf('/') > 0;
        }

        private static bool IsAllDigits(string s) { foreach (char c in s) if (c < '0' || c > '9') return false; return true; }
        private static bool ZlibHeader(byte[] z, int at) => at + 2 <= z.Length && (z[at] & 0x0F) == 8 && ((z[at] << 8) | z[at + 1]) % 31 == 0;

        /// <summary>The asset type a listed file has (raw file or compiled script) - used by the listed-count check.</summary>
        public int ListedScriptFiles => AssetTypeCounts.TryGetValue(Kind.Game == CodGame.Ghosts ? GhostsScriptFileType : Kind.Game == CodGame.MW3 ? Mw3ScriptFileType : -1, out int n) ? n : 0;

        private static byte[] Unzlib(byte[] z, int at, int packed, int size, bool exactLength = false)
        {
            int deflateBytes = Math.Max(0, packed - (exactLength ? 6 : 2));
            using (var d = new DeflateStream(new MemoryStream(z, at + 2, deflateBytes, false), CompressionMode.Decompress))
            {
                var o = new byte[size]; int got = 0;
                while (got < size) { int n = d.Read(o, got, size - got); if (n <= 0) throw new InvalidDataException("A compressed file ends early."); got += n; }
                if (exactLength && d.ReadByte() != -1) throw new InvalidDataException("A compressed file is longer than its stated size.");
                return o;
            }
        }

        /// <summary>zlib as tight as we can make it (raw files must fit their slot): our optimal-parse packer, which beats zlib -9 and the
        /// game's own packer (MW2 / MW3 big scripts); .NET's best only for data too big to search fully (over 16 MB).</summary>
        private static byte[] ZlibBest(byte[] data)
        {
            if (data.Length <= 16 << 20) return DeflateOptimal.Zlib(data);
            var ms = new MemoryStream();
            ms.WriteByte(0x78); ms.WriteByte(0xDA);
            using (var d = new DeflateStream(ms, CompressionLevel.Optimal, true)) d.Write(data, 0, data.Length);
            uint a = Adler32(data);
            ms.WriteByte((byte)(a >> 24)); ms.WriteByte((byte)(a >> 16)); ms.WriteByte((byte)(a >> 8)); ms.WriteByte((byte)a);
            return ms.ToArray();
        }

        /// <summary>A compiled Ghosts script taken apart: its data section unpacked and its bytecode decoded.</summary>
        /// <summary>True when this game's compiled scripts can be decoded: Ghosts (IW6) and Modern Warfare 3 (IW5) - same instruction set,
        /// other opcode numbers (Iw5Tests: all 3,049 MW3 scripts / 42,108 functions decode exactly, 98.9% decompile cleanly).</summary>
        public bool CanDecompile => Kind?.Game == CodGame.Ghosts || Kind?.Game == CodGame.MW3;

        /// <summary>The script machine of this file's game.</summary>
        public GscIw6.Dialect ScriptDialect => Kind?.Game == CodGame.MW3 ? GscIw6.Mw3 : GscIw6.Ghosts;

        /// <summary>A Black Ops II compiled script (T6 "\x80GSC" file kept as a raw file of the zone).</summary>
        public bool IsT6Script(CodRawFile r) => r != null && Kind?.Game == CodGame.BO2 && !r.IsText && !r.IsReference && CodScripts.IsScript(r.Name) && GscT6.IsT6(GetData(r));

        /// <summary>True when <paramref name="r"/> is a compiled script this version turns back into GSC (Ghosts, MW3, Black Ops II).</summary>
        public bool IsDecompilable(CodRawFile r) => r != null && ((r.IsCompiledScript && CanDecompile) || IsT6Script(r));

        /// <summary>The compiled script decompiled to GSC source (functions that do not rebuild cleanly are shown as their instructions).</summary>
        public GscIw6Decompiler.Result Decompile(CodRawFile r, bool keepOriginalFunctions = false)
        {
            if (r != null && r.IsCompiledScript && CanDecompile)
            {
                var fs = DisassembleScript(r);
                var ri = GscIw6Decompiler.Decompile(r.Shown, fs, ScriptDialect.Game, keepOriginalFunctions: keepOriginalFunctions);
                ri.Text = WithAnimTrees(ri.Text, fs);
                return ri;
            }
            if (IsT6Script(r))
                return DecompileT6(r.Name, GscT6.Disassemble(GetData(r)), keepOriginalFunctions);
            throw new InvalidDataException((r?.Name ?? "This file") + " is not a compiled script this version can decompile.");
        }

        private static GscIw6Decompiler.Result DecompileT6(string name, GscT6.Script script, bool keepOriginalFunctions)
        {
            var result = GscIw6Decompiler.Decompile(name, script.Functions, "Call of Duty: Black Ops II", true, keepOriginalFunctions);
            string text = WithAnimTrees(result.Text, script.Functions);
            if (script.Includes.Count > 0)
            {
                var includes = new StringBuilder();
                foreach (var i in script.Includes) includes.Append("#include ").Append(i.Replace('/', '\\')).Append(";\r\n");
                includes.Append("\r\n");
                int at = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                text = at >= 0 ? text.Insert(at + 4, includes.ToString()) : includes.ToString() + text;
            }
            result.Text = text;
            return result;
        }

        /// <summary>#using_animtree holds for the functions after it: written before the first function that uses a tree and wherever the tree changes.</summary>
        internal static string WithAnimTrees(string text, List<GscFunction> functions)
        {
            string cur = null;
            foreach (var f in functions)
            {
                string tree = f.Ops.Select(o => o.Name == "GetAnimation" ? o.File : o.Name == "GetAnimTree" ? o.Text : null).FirstOrDefault(x => x != null);
                if (tree == null || tree == cur) continue;
                int at = text.IndexOf("\r\n" + f.Name + "(", StringComparison.Ordinal);
                if (at < 0) at = text.IndexOf("\r\n" + GscIw6Decompiler.KeepFunction(f.Name), StringComparison.Ordinal);
                if (at < 0) continue;
                at += 2;
                int prev = text.LastIndexOf("\r\n", Math.Max(0, at - 3), StringComparison.Ordinal);
                if (prev >= 0 && text.Substring(prev + 2).StartsWith("// (not decompiled", StringComparison.Ordinal)) at = prev + 2;
                text = text.Insert(at, "#using_animtree( " + GscIw6.Quote(tree) + " );\r\n\r\n");
                cur = tree;
            }
            return text;
        }

        /// <summary>
        /// True when the Black Ops II script decodes and its original functions can be retained.
        /// </summary>
        public bool CanRecompile(CodRawFile r, out string why)
        {
            why = null;
            if (!IsT6Script(r)) { why = "only Black Ops II compiled scripts can be compiled back so far"; return false; }
            Decompile(r);
            return true;
        }

        /// <summary>Compiles GSC source for a Black Ops II script: the original's source checksum is kept. Developer blocks /# #/ (never
        /// run by the retail game) are dropped only when that is what makes it fit. Returns the compiled size; nothing is changed.</summary>
        public byte[] CompileT6(CodRawFile r, string source, out bool strippedDev)
        {
            strippedDev = false;
            var old = GetData(r);
            uint crc = old.Length >= 12 ? (uint)(old[8] << 24 | old[9] << 16 | old[10] << 8 | old[11]) : 0;
            GscT6.Script original = null;
            try { original = GscT6.Disassemble(old, retain: true); }
            catch (InvalidDataException) { } // Known source can still replace an old script that no longer decodes.
            if (original != null)
            {
                var current = DecompileT6(r.Name, original, keepOriginalFunctions: true).Text;
                if (GscCompilerT6.SameSource(source, current))
                    return old;
            }
            string name = string.IsNullOrEmpty(original?.Name) ? r.Name : original.Name;
            var bin = GscCompilerT6.Compile(source, name, crc, false, original);
            if (bin.Length > r.Length)
            {
                var lean = GscCompilerT6.Compile(source, name, crc, true, original);
                if (lean.Length < bin.Length) { bin = lean; strippedDev = true; }
            }
            if (bin.Length > r.Length && original != null)
            {
                // Older edits that fit only after rebuilding the string pool still work. Explicit
                // #keep_original_function directives remain in force in this fallback.
                try
                {
                    var compact = GscCompilerT6.Compile(source, name, crc, false, original, preserveUnchanged: false);
                    bool compactStripped = false;
                    if (compact.Length > r.Length)
                    {
                        var lean = GscCompilerT6.Compile(source, name, crc, true, original, preserveUnchanged: false);
                        if (lean.Length < compact.Length) { compact = lean; compactStripped = true; }
                    }
                    if (compact.Length <= r.Length) { bin = compact; strippedDev = compactStripped; }
                }
                catch (GscCompileException) { } // A retained function can have no equivalent in the source compiler.
            }
            return bin;
        }

        /// <summary>True when this script can be edited as GSC, retaining functions that cannot be decompiled.</summary>
        public bool CanCompileBack(CodRawFile r, out string why)
        {
            why = null;
            if (!IsDecompilable(r)) { why = "this script cannot be decompiled"; return false; }
            Decompile(r);
            return true;
        }

        /// <summary>The bytes the script's place in the zone holds for its compiled form (data section + bytecode, or the T6 file).</summary>
        public int CompiledRoom(CodRawFile r) => IsT6Script(r) ? r.Length : r.CompressedLength + r.BytecodeLength;

        /// <summary>How many bytes the compiled form of <paramref name="source"/> needs, and how many the script's place in the zone holds.
        /// Ghosts / MW3: the packed data section plus the bytecode; Black Ops II: the script file. Throws GscCompileException.</summary>
        public int CompiledSize(CodRawFile r, string source, out int room, out bool strippedDev, Func<string, ICollection<string>> includes = null)
        {
            strippedDev = false;
            if (IsT6Script(r)) { room = r.Length; return CompileT6(r, source, out strippedDev).Length; }
            if (r == null || !r.IsCompiledScript || !CanDecompile) throw new InvalidOperationException((r?.Name ?? "This file") + " is not a compiled script that can be compiled back.");
            var bin = CompileIwSource(r, source, includes);
            room = r.CompressedLength + r.BytecodeLength;
            if (bin.Unchanged) return room;
            return DeflateOptimal.Zlib(bin.Data).Length + bin.Code.Length;
        }

        /// <summary>Compiles <paramref name="source"/> for the script's game and puts it in place: Black Ops II in its slot (zero padded);
        /// Ghosts / MW3 as a new data section (packed, zero padded) and bytecode in the record's bytes - the record's packed / data / code
        /// sizes are updated and their total stays the same, so nothing else in the zone moves.</summary>
        public void ReplaceCompiledSource(CodRawFile r, string source, Func<string, ICollection<string>> includes = null)
        {
            if (IsT6Script(r)) { ReplaceT6Source(r, source); return; }
            if (r == null || !r.IsCompiledScript || !CanDecompile || !RawFiles.Contains(r)) throw new InvalidOperationException((r?.Name ?? "This file") + " is not a compiled script of this fastfile that can be compiled back.");
            var bin = CompileIwSource(r, source, includes);
            if (bin.Unchanged) return;
            var z = DeflateOptimal.Zlib(bin.Data);
            int room = r.CompressedLength + r.BytecodeLength;
            if (z.Length + bin.Code.Length > room)
                throw new InvalidOperationException(r.Shown + " compiles to " + (z.Length + bin.Code.Length).ToString("N0") + " bytes but its place in the fastfile holds " + room.ToString("N0") + ". Remove some code to make it fit (growing it needs a full zone rebuild, which is not built yet).");
            GscIw6.Disassemble(bin.Data, bin.Code, ScriptDialect);
            int packed = room - bin.Code.Length;
            Buffer.BlockCopy(z, 0, Zone, r.DataOffset, z.Length);
            Array.Clear(Zone, r.DataOffset + z.Length, packed - z.Length);          // zlib stops at its end; the rest of its share is zeros
            Buffer.BlockCopy(bin.Code, 0, Zone, r.DataOffset + packed, bin.Code.Length);
            BE.W32(Zone, r.RecordOffset + 4, (uint)packed);
            BE.W32(Zone, r.RecordOffset + 8, (uint)bin.Data.Length);
            BE.W32(Zone, r.RecordOffset + 12, (uint)bin.Code.Length);
            r.CompressedLength = packed; r.Length = bin.Data.Length; r.BytecodeLength = bin.Code.Length;
            Changed = true;
        }

        private GscCompilerT6.IwScript CompileIwSource(CodRawFile r, string source, Func<string, ICollection<string>> includes)
        {
            includes = includes ?? IncludeLookup(null);
            byte[] data, code;
            List<GscFunction> original;
            try
            {
                ReadIwScript(r, out data, out code);
                original = GscIw6.Disassemble(data, code, ScriptDialect);
            }
            catch (InvalidDataException)
            {
                // An edited source file can still compile if the old bytecode could not be decoded.
                return GscCompilerT6.CompileIw(source, ScriptDialect, includes);
            }
            return GscCompilerT6.CompileIw(source, ScriptDialect, includes, original, data, code);
        }

        /// <summary>
        /// For "#include" in Ghosts / MW3 source: the functions of the script an include names (maps/mp/_utility) - from
        /// <paramref name="gameIndex"/> (CodScripts.BuildIndex of the game folder) when it has that script, else from this fastfile's own
        /// compiled scripts (by path, or the path a numbered one stands for). Null when neither has it.
        /// </summary>
        public Func<string, ICollection<string>> IncludeLookup(Dictionary<string, Dictionary<string, int>> gameIndex)
        {
            return inc =>
            {
                string key = CodScripts.IncludeKey(inc);
                if (gameIndex != null && gameIndex.TryGetValue(key, out var known) && known.Count > 0) return known.Keys.ToList();
                if (!CanDecompile) return null;
                foreach (var r in RawFiles)
                {
                    if (!r.IsCompiledScript) continue;
                    bool same = string.Equals(CodScripts.IncludeKey(r.Name), key, StringComparison.OrdinalIgnoreCase)
                             || (!string.IsNullOrEmpty(r.Alias) && string.Equals(CodScripts.IncludeKey(r.Alias), key, StringComparison.OrdinalIgnoreCase));
                    if (!same) continue;
                    try { return DisassembleScript(r).Select(f => f.Name).ToList(); }
                    catch (InvalidDataException) { return null; }
                }
                return null;
            };
        }

        /// <summary>Compiles <paramref name="source"/> and puts it in place of the Black Ops II script (same slot, zero padded).</summary>
        public void ReplaceT6Source(CodRawFile r, string source)
        {
            if (!IsT6Script(r)) throw new InvalidOperationException(r?.Name + " is not a Black Ops II compiled script.");
            var bin = CompileT6(r, source, out bool stripped);
            if (bin.Length > r.Length)
                throw new InvalidOperationException(r.Name + " compiles to " + bin.Length.ToString("N0") + " bytes but its slot in the fastfile holds " + r.Length.ToString("N0") + (stripped ? " (even without its /# #/ developer blocks)" : "") + ". Remove some code to make it fit (growing a slot needs a full zone rebuild, which is not built yet).");
            if (bin.SequenceEqual(GetData(r))) return;
            Replace(r, bin);
        }

        public List<GscFunction> DisassembleScript(CodRawFile r)
        {
            if (r == null || !r.IsCompiledScript) throw new ArgumentException("Not a compiled script.");
            if (!CanDecompile) throw new InvalidDataException("Compiled " + Kind.GameName + " scripts use their own instruction set; their decoder is not built yet.");
            ReadIwScript(r, out var stack, out var code);
            return GscIw6.Disassemble(stack, code, ScriptDialect);
        }

        private void ReadIwScript(CodRawFile r, out byte[] stack, out byte[] code)
        {
            stack = Unzlib(Zone, r.DataOffset, r.CompressedLength, r.Length);
            code = new byte[r.BytecodeLength];
            Buffer.BlockCopy(Zone, r.DataOffset + r.CompressedLength, code, 0, code.Length);
        }

        /// <summary>How many bytes <paramref name="text"/> packs to for a compressed raw file (compare with its slot).</summary>
        public static int PackedSize(byte[] text) => ZlibBest(text).Length;

        public static int PackedSize(CodRawFile file, byte[] text) => PackedSize(PackedPayload(file, text));

        private static byte[] PackedPayload(CodRawFile file, byte[] text)
        {
            if (file.PackedTerminatorBytes == 0) return text;
            if (!IsTextRange(text, 0, text.Length)) throw new InvalidOperationException("The new script contains bytes that are not source text.");
            if (text.Length > 0x1000000 - file.PackedTerminatorBytes) throw new InvalidOperationException("The unpacked script is too large.");
            var payload = new byte[text.Length + file.PackedTerminatorBytes];
            Buffer.BlockCopy(text, 0, payload, 0, text.Length);
            return payload;
        }

        private void ReplaceCompressed(CodRawFile r, byte[] data)
        {
            if (r.IsCompiledScript) throw new InvalidOperationException(r.Name + " is a compiled script. Editing compiled Ghosts scripts needs the GSC decompiler and compiler, which come next.");
            if (data.Length == r.Length && data.SequenceEqual(Unzlib(Zone, r.DataOffset, r.CompressedLength, r.Length))) return;
            var payload = PackedPayload(r, data);
            var packed = ZlibBest(payload);
            if (packed.Length > r.CompressedLength)
                throw new InvalidOperationException(r.Name + " packs to " + packed.Length + " bytes but its slot in the fastfile holds " + r.CompressedLength + ". Remove comments or blank lines to make it fit (growing a slot needs a full zone rebuild, which is not built yet).");
            Buffer.BlockCopy(packed, 0, Zone, r.DataOffset, packed.Length);
            Array.Clear(Zone, r.DataOffset + packed.Length, r.CompressedLength - packed.Length);   // zlib stops at its end; the rest of the slot is zeros
            if (r.PackedTerminatorBytes > 0)
            {
                BE.W32(Zone, r.DataOffset - 8, (uint)payload.Length);
                BE.W32(Zone, r.DataOffset - 4, (uint)packed.Length);
            }
            else BE.W32(Zone, r.RecordOffset + 8, (uint)data.Length);
            r.Length = data.Length;
            r.IsText = IsTextRange(data, 0, data.Length);
            Changed = true;
        }

        // ---------------- writing

        private byte[] GhostsToBytes()
        {
            byte[] frames = _iwZlib ? Deflate(Zone) : EncodeStoredFrames(Zone);   // MW2: one zlib stream; MW3 / Ghosts: LZX frames
            uint oldFile = BE.U32(_ghostsHead, _ghostsSizesAt), oldSecond = BE.U32(_ghostsHead, _ghostsSizesAt + 4);
            MemoryStream o = new MemoryStream();
            o.Write(_ghostsHead, 0, _ghostsHead.Length);
            if (!Kind.Signed) o.Write(frames, 0, frames.Length);
            else WriteAuthed(o, frames);
            var bytes = o.ToArray();
            uint newFile = (uint)bytes.Length;
            BE.W32(bytes, _ghostsSizesAt, newFile);
            BE.W32(bytes, _ghostsSizesAt + 4, (uint)(oldSecond + (long)newFile - oldFile));   // keeps the second size's lead over the file size
            return bytes;
        }

        private void WriteAuthed(MemoryStream o, byte[] stream)
        {
            int chunks = (stream.Length + Chunk - 1) / Chunk, groups = (chunks + ChunksPerGroup - 1) / ChunksPerGroup;
            if (groups > MaxGroups) throw new InvalidOperationException("The zone is too large for a signed fastfile.");
            var header = (byte[])_authHeader.Clone();
            Array.Clear(header, 0x150, 32 * MaxGroups);
            long headerAt = o.Position;
            o.Write(header, 0, header.Length);
            using (var sha = SHA256.Create())
            {
                for (int g = 0; g < groups; g++)
                {
                    var hashChunk = new byte[Chunk];
                    int first = g * ChunksPerGroup, count = Math.Min(ChunksPerGroup, chunks - first);
                    var block = new byte[count * Chunk];
                    Buffer.BlockCopy(stream, first * Chunk, block, 0, Math.Min(block.Length, stream.Length - first * Chunk));
                    for (int k = 0; k < count; k++) Buffer.BlockCopy(sha.ComputeHash(block, k * Chunk, Chunk), 0, hashChunk, 32 * k, 32);
                    Buffer.BlockCopy(sha.ComputeHash(hashChunk), 0, header, 0x150 + 32 * g, 32);
                    o.Write(hashChunk, 0, Chunk);
                    o.Write(block, 0, block.Length);
                }
                Buffer.BlockCopy(sha.ComputeHash(header, 0x12C, 0x1FD0 - 0x12C), 0, header, 0x0C, 32);
            }
            long end = o.Position;
            o.Position = headerAt; o.Write(header, 0, header.Length); o.Position = end;
        }

        /// <summary>
        /// The zone as XMemCompress frames holding LZX stored blocks: per 32 KB frame one block {3-bit type 3, 24-bit size,
        /// pad to 16 bits, R0..R2 = 1, the bytes}; the first frame starts with the "no E8 translation" bit. Valid LZX that any
        /// decoder reads - it does not shrink the data.
        /// </summary>
        public static byte[] EncodeStoredFrames(byte[] zone)
        {
            var o = new MemoryStream();
            for (int at = 0, frame = 0; at < zone.Length; at += 0x8000, frame++)
            {
                int n = Math.Min(0x8000, zone.Length - at);
                var c = new MemoryStream();
                // bit header, written as 16-bit little-endian words, most significant bit first
                ulong bits = 0; int count = 0;
                void Put(uint v, int width) { bits = (bits << width) | (v & ((1u << width) - 1)); count += width; }
                if (frame == 0) Put(0, 1);                  // no E8 translation
                Put(3, 3);                                   // stored block
                Put((uint)(n >> 8), 16); Put((uint)(n & 0xFF), 8);
                int pad = (16 - count % 16) % 16; Put(0, pad);
                for (int k = count - 16; k >= 0; k -= 16) { uint w = (uint)(bits >> k) & 0xFFFF; c.WriteByte((byte)w); c.WriteByte((byte)(w >> 8)); }
                for (int r = 0; r < 3; r++) { c.WriteByte(1); c.WriteByte(0); c.WriteByte(0); c.WriteByte(0); }
                c.Write(zone, at, n);
                if (c.Length > 0xFFFF) throw new InvalidOperationException("An LZX frame is too large.");
                if (n == 0x8000) { o.WriteByte((byte)(c.Length >> 8)); o.WriteByte((byte)c.Length); }
                else { o.WriteByte(0xFF); o.WriteByte((byte)(n >> 8)); o.WriteByte((byte)n); o.WriteByte((byte)(c.Length >> 8)); o.WriteByte((byte)c.Length); }
                c.Position = 0; c.CopyTo(o);
            }
            o.WriteByte(0); o.WriteByte(0);                  // end of frames
            return o.ToArray();
        }
    }
}
