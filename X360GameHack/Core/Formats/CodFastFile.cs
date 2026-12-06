using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using X360GameHack.Core.Services;

namespace X360GameHack.Core.Formats
{
    public enum CodGame { Unknown, CoD4, WaW, MW2, BO1, MW3, BO2, Ghosts }

    /// <summary>What a fastfile's first bytes say it is (works for every Call of Duty fastfile, read or not).</summary>
    public sealed class FastFileKind
    {
        public CodGame Game;
        public string Magic = "";
        public uint Version;
        public bool Signed;
        public string Platform = "";
        /// <summary>True when this version can open the file's contents (so far: World at War on Xbox 360).</summary>
        public bool Readable;
        public string GameName => CodFastFile.GameName(Game);
        public override string ToString() => GameName + " (" + Platform + ", " + (Signed ? "signed" : "unsigned") + ", version 0x" + Version.ToString("X") + ")";
    }

    /// <summary>A raw file in a zone: a script (.gsc / .csc), config, animtree, rumble, vision, Bink video...</summary>
    public sealed class CodRawFile
    {
        public string Name = "";
        /// <summary>Bytes the game reads (the stored length).</summary>
        public int Length;
        /// <summary>Where the 12-byte record starts in the zone.</summary>
        public int RecordOffset;
        /// <summary>Where the contents start in the zone (-1 for a reference).</summary>
        public int DataOffset = -1;
        /// <summary>A ",name" placeholder for a raw file that another zone holds - no contents here.</summary>
        public bool IsReference;
        /// <summary>
        /// The contents are text: no zero byte before the zero bytes that may pad the end (mod tools leave spare room as
        /// zeros, e.g. PXv2's maps/_HiddenGSC.gsc ends in 52), and no control characters but tab / line breaks.
        /// </summary>
        public bool IsText;
        /// <summary>Zero bytes at the end of the contents - spare room the game never reads (it reads text up to the first zero).</summary>
        public int TrailingZeros;
        /// <summary>Ghosts: the contents are stored zlib-compressed in a slot of <see cref="CompressedLength"/> bytes (Length = unpacked size).</summary>
        public bool Compressed;
        public int CompressedLength;
        internal int PackedTerminatorBytes;
        /// <summary>The declared script bytes could be read, but their stored zlib checksum failed.</summary>
        public bool BadScriptChecksum { get; internal set; }
        /// <summary>A compiled script (Ghosts script file): a zlib part and bytecode; shown, not editable as text yet.</summary>
        public bool IsCompiledScript;
        /// <summary>The path a numbered Ghosts script stands for (from the published name table), shown beside its number.</summary>
        public string Alias;
        public string Shown => Alias != null ? Alias + "  (" + Name + ")" : Name;
        public int BytecodeLength;
        public override string ToString() => Name;
    }

    /// <summary>
    /// Call of Duty fastfile (.ff). Xbox 360 World at War is read and rebuilt in full; every other game is identified.
    ///
    /// World at War (version 0x183), measured on the 67 fastfiles of his Xbox 360 copy:
    /// - "IWffu100" (campaign / zombies): 12-byte header, then ONE zlib stream holding the zone, then zero padding.
    ///   The game does not check the zlib checksum (his modded code_post_gfx.ff / common.ff carry a wrong one and play).
    /// - "IWff0100" (multiplayer): the same zlib stream, but stored in "authed chunks": at 0x0C "IWffs100", 0x14 reserved,
    ///   0x18 SHA-256 of 0x138..0x1FDC, 0x38 RSA-2048 signature (256 bytes, Activision's), 0x138 zone name (32),
    ///   0x158 reserved, 0x15C 244 master hashes (SHA-256 of each hash chunk), data from 0x200C in groups of one 8 KB hash
    ///   chunk (256 SHA-256 of the next 256 8 KB data chunks) followed by those data chunks.
    /// - Zone: u32 size (bytes after the 36-byte header), u32 external size, 7 block sizes; then the asset list
    ///   {string count, ptr, asset count, ptr}, the script string pointers (0 = none, FFFFFFFF = text follows), the
    ///   strings, the asset entries {type, ptr} (8 bytes each), then every asset's data in that order. Big-endian.
    /// - Raw file (asset type 0x21): {name ptr, length, buffer ptr} then name\0 then length bytes then \0; a reference is
    ///   {FFFFFFFF, 0, 0} ",name\0".
    /// Edits keep every byte of the zone where it is (a replacement may not be longer than the original; shorter text is
    /// padded with spaces), so no pointer in the zone moves.
    /// </summary>
    public sealed partial class CodFastFile
    {
        public const int WawZoneHeader = 36;
        public const int WawRawFileType = 0x21;
        private const int AuthStart = 0x200C, Chunk = 0x2000, ChunksPerGroup = 256, MasterAt = 0x15C, MaxGroups = 244;

        public string Path { get; private set; }
        public FastFileKind Kind { get; private set; }
        public byte[] Zone { get; private set; }
        public List<CodRawFile> RawFiles { get; } = new List<CodRawFile>();
        public int ScriptStringCount { get; private set; }
        public Dictionary<int, int> AssetTypeCounts { get; } = new Dictionary<int, int>();
        public int AssetCount { get; private set; }
        public int ListedRawFiles
        {
            get
            {
                int Count(int t) => AssetTypeCounts.TryGetValue(t, out int n) ? n : 0;
                switch (Kind?.Game)
                {
                    case CodGame.BO1: return Count(Bo1RawFileType);
                    case CodGame.BO2: return Count(0x2A) + Count(0x32);
                    case CodGame.Ghosts: return Count(GhostsRawFileType) + Count(GhostsScriptFileType) - EmptySharedNameFiles;
                    case CodGame.MW2: return Count(Mw2RawFileType) - EmptySharedNameFiles;
                    case CodGame.MW3: return Count(Mw3RawFileType) + Count(Mw3ScriptFileType) - EmptySharedNameFiles;
                    default: return Count(WawRawFileType);
                }
            }
        }
        public string ZoneName { get; private set; } = "";
        /// <summary>Signed files: chunk hashes that did not match (a short padding chunk at the very end is not counted).</summary>
        public int BadChunkHashes { get; private set; }
        public int CheckedChunks { get; private set; }
        public bool HasHashTree { get; private set; }
        public bool HashTreeOk { get; private set; } = true;
        public bool Changed { get; private set; }
        private byte[] _authHeader;   // signed files: bytes 0..0x200C as read
        private byte[] _sourceHash;

        public static string GameName(CodGame g)
        {
            switch (g)
            {
                case CodGame.CoD4: return "Call of Duty 4: Modern Warfare";
                case CodGame.WaW: return "Call of Duty: World at War";
                case CodGame.MW2: return "Call of Duty: Modern Warfare 2";
                case CodGame.BO1: return "Call of Duty: Black Ops";
                case CodGame.MW3: return "Call of Duty: Modern Warfare 3";
                case CodGame.BO2: return "Call of Duty: Black Ops II";
                case CodGame.Ghosts: return "Call of Duty: Ghosts";
                default: return "Unknown game";
            }
        }

        /// <summary>Reads the kind from the first 12+ bytes. Null when the bytes are not a CoD fastfile.</summary>
        public static FastFileKind Identify(byte[] head)
        {
            if (head == null || head.Length < 12) return null;
            string magic = Encoding.ASCII.GetString(head, 0, 8);
            if (!magic.StartsWith("IWff", StringComparison.Ordinal) && !magic.StartsWith("TAff", StringComparison.Ordinal)) return null;
            uint be = BE.U32(head, 8), le = BitConverter.ToUInt32(head, 8);
            var k = new FastFileKind { Magic = magic, Version = be, Signed = magic[4] != 'u' };
            if (magic.StartsWith("TAff", StringComparison.Ordinal))
            {
                k.Game = CodGame.BO2;
                if (be == 0x92) { k.Platform = "Xbox 360 / PS3"; k.Readable = true; }   // Black Ops II: see CodFastFile.Bo2.cs
                else if (le == 0x93) { k.Platform = "PC"; k.Version = le; }
                else if (be == 0x94) k.Platform = "Wii U";
                else k.Platform = "unknown platform";
                return k;
            }
            switch (be)
            {
                case 0x1: k.Game = CodGame.CoD4; k.Platform = "Xbox 360 / PS3"; break;
                case 0x183: k.Game = CodGame.WaW; k.Platform = "Xbox 360 / PS3"; break;
                case 0x10D: k.Game = CodGame.MW2; k.Platform = "Xbox 360 / PS3"; k.Readable = true; break;   // IW streamed header, zlib zone (CodFastFile.Ghosts.cs)
                case 0x1D9: k.Game = CodGame.BO1; k.Platform = "Xbox 360"; k.Readable = head.Length >= 0x18 && Encoding.ASCII.GetString(head, 0x10, 8) == "PHEEBs71"; break;   // see CodFastFile.Bo1.cs
                case 0x70: k.Game = CodGame.MW3; k.Platform = "Xbox 360"; k.Readable = true; break;      // IW streamed header, LZX frames
                case 0x22E: k.Game = CodGame.Ghosts; k.Platform = "Xbox 360"; break;
                default:
                    if (le == 0x5) { k.Game = CodGame.CoD4; k.Platform = "PC"; k.Version = le; }
                    else if (le == 0x114) { k.Game = CodGame.MW2; k.Platform = "PC"; k.Version = le; }
                    else k.Platform = "unknown version";
                    break;
            }
            // readable = World at War stored big-endian with the layout measured above (unsigned, or IWffs100 at 0x0C)
            k.Readable = k.Readable || (k.Game == CodGame.WaW && (!k.Signed || (head.Length >= 20 && Encoding.ASCII.GetString(head, 12, 8) == "IWffs100")))
                      || (k.Game == CodGame.Ghosts && be == 0x22E);              // Ghosts Xbox 360: see CodFastFile.Ghosts.cs
            return k;
        }

        public static FastFileKind IdentifyFile(string path)
        {
            var head = new byte[32];
            using (var s = File.OpenRead(path)) { int n = s.Read(head, 0, head.Length); if (n < 12) return null; if (n < head.Length) Array.Resize(ref head, n); }
            return Identify(head);
        }

        public static CodFastFile Open(string path)
        {
            path = System.IO.Path.GetFullPath(path);
            var bytes = File.ReadAllBytes(path);
            var ff = FromBytes(bytes, System.IO.Path.GetFileNameWithoutExtension(path));
            ff.Path = path;
            using (var sha = SHA256.Create()) ff._sourceHash = sha.ComputeHash(bytes);
            return ff;
        }

        /// <param name="zoneName">The zone's name (the file name without .ff); signed files carry their own.</param>
        public static CodFastFile FromBytes(byte[] bytes, string zoneName)
        {
            var kind = Identify(bytes) ?? throw new InvalidDataException("This is not a Call of Duty fastfile (it does not start with IWff / TAff).");
            if (!kind.Readable)
                throw new NotSupportedException(kind + ": this fastfile layout has no reader.");
            var ff = new CodFastFile { Kind = kind, ZoneName = zoneName ?? "" };
            if (kind.Game == CodGame.Ghosts) { ff.ReadGhosts(bytes); return ff; }
            if (kind.Game == CodGame.BO2) { ff.ReadBo2(bytes); return ff; }
            if (kind.Game == CodGame.BO1) { ff.ReadBo1(bytes); return ff; }
            if (kind.Game == CodGame.MW2) { ff.ReadIwStreamed(bytes, 0x19, true); return ff; }
            if (kind.Game == CodGame.MW3) { ff.ReadIwStreamed(bytes, 0x19, false); return ff; }
            Stream payload;
            if (!kind.Signed) payload = new MemoryStream(bytes, 12, bytes.Length - 12, false);
            else payload = new MemoryStream(ff.ReadAuthed(bytes), false);
            ff.Zone = Inflate(payload);
            ff.ParseZone();
            return ff;
        }

        // ---------- container ----------

        private byte[] ReadAuthed(byte[] b)
        {
            if (b.Length < AuthStart) throw new InvalidDataException("The signed header is cut short.");
            HasHashTree = true;
            _authHeader = new byte[AuthStart];
            Buffer.BlockCopy(b, 0, _authHeader, 0, AuthStart);
            ZoneName = Encoding.ASCII.GetString(b, 0x138, 32).TrimEnd('\0');
            var data = new MemoryStream();
            int pos = AuthStart, group = 0;
            using (var sha = SHA256.Create())
            {
                if (!Same(sha.ComputeHash(b, 0x138, 0x1FDC - 0x138), b, 0x18)) HashTreeOk = false;
                while (pos < b.Length)
                {
                    int hashChunk = pos;
                    int hcLen = Math.Min(Chunk, b.Length - pos);
                    if (group < MaxGroups && hcLen == Chunk && !Same(sha.ComputeHash(b, hashChunk, Chunk), b, MasterAt + 32 * group)) HashTreeOk = false;
                    pos += hcLen;
                    for (int k = 0; k < ChunksPerGroup && pos < b.Length; k++)
                    {
                        int n = Math.Min(Chunk, b.Length - pos);
                        if (n == Chunk || !AllZero(b, pos, n))
                        {
                            CheckedChunks++;
                            if (hcLen < Chunk || !Same(sha.ComputeHash(b, pos, n), b, hashChunk + 32 * k)) BadChunkHashes++;
                        }
                        data.Write(b, pos, n);
                        pos += n;
                    }
                    group++;
                }
            }
            if (BadChunkHashes > 0) HashTreeOk = false;
            return data.ToArray();
        }

        /// <summary>Inflates the zlib stream; reads exactly the zone (36-byte header + the size it gives) and stops there.</summary>
        private static byte[] Inflate(Stream payload)
        {
            int h0 = payload.ReadByte(), h1 = payload.ReadByte();
            if (h0 < 0 || (h0 & 0x0F) != 8 || ((h0 << 8) | h1) % 31 != 0) throw new InvalidDataException("The zone is not a zlib stream.");
            using (var d = new DeflateStream(payload, CompressionMode.Decompress, true))
            {
                var head = ReadExactly(d, WawZoneHeader, "zone header");
                long size = BE.U32(head, 0);
                if (size > int.MaxValue - WawZoneHeader - 64)
                {
                    // Some mod tools write FFFFFFFF here (his PXv2 common.ff): then the zone is the whole stream. The header is
                    // kept exactly as it is when the file is written again.
                    var all = new MemoryStream();
                    all.Write(head, 0, head.Length);
                    d.CopyTo(all);
                    return all.ToArray();
                }
                var zone = new byte[WawZoneHeader + size];
                Buffer.BlockCopy(head, 0, zone, 0, WawZoneHeader);
                int got = WawZoneHeader;
                while (got < zone.Length)
                {
                    int n = d.Read(zone, got, zone.Length - got);
                    if (n <= 0) throw new InvalidDataException("The zone ends early (" + got + " of " + zone.Length + " bytes).");
                    got += n;
                }
                return zone;
            }
        }

        private static byte[] ReadExactly(Stream s, int n, string what)
        {
            var b = new byte[n]; int got = 0;
            while (got < n) { int r = s.Read(b, got, n - got); if (r <= 0) throw new InvalidDataException("The " + what + " is cut short."); got += r; }
            return b;
        }

        // ---------- zone ----------

        private void ParseZone()
        {
            var z = Zone;
            if (z.Length < 52) throw new InvalidDataException("The zone is too small.");
            int nstr = (int)BE.U32(z, _zoneHeaderSize), nass = (int)BE.U32(z, _zoneHeaderSize + 8);
            if (nstr < 0 || nass < 0 || nstr > z.Length / 4 || nass > z.Length / 8) throw new InvalidDataException("The asset list is damaged.");
            ScriptStringCount = nstr;
            AssetCount = nass;
            int p = _zoneHeaderSize + _zoneListSize;             // WaW / BO1 36 + 16, MW2 32 + 16, Ghosts 36 + 20 (one more word)
            var ptrs = new uint[nstr];
            for (int i = 0; i < nstr; i++) ptrs[i] = BE.U32(z, p + 4 * i);
            p += 4 * nstr;
            foreach (uint x in ptrs)
                if (x == 0xFFFFFFFF) { int e = Array.IndexOf(z, (byte)0, p); if (e < 0) throw new InvalidDataException("A script string is cut short."); p = e + 1; }
            if (p + 8L * nass > z.Length) throw new InvalidDataException("The asset list is cut short.");
            for (int i = 0; i < nass; i++)
            {
                int t = (int)BE.U32(z, p + 8 * i);
                AssetTypeCounts[t] = AssetTypeCounts.TryGetValue(t, out int c) ? c + 1 : 1;
            }
            p += 8 * nass;
            if (Kind.Game == CodGame.Ghosts || Kind.Game == CodGame.MW2 || Kind.Game == CodGame.MW3) FindGhostsFiles(p); else FindRawFiles(p);
        }

        private void FindRawFiles(int start)
        {
            var z = Zone;
            string own = ZoneName;
            for (int i = IndexOfFF(z, start); i >= 0 && i + 12 < z.Length; i = IndexOfFF(z, i + 1))
            {
                uint len = BE.U32(z, i + 4), tail = BE.U32(z, i + 8);
                if (tail == 0xFFFFFFFF && len < 0x1000000)
                {
                    int e = NameEnd(z, i + 12);
                    if (e < 0) continue;
                    string name = Encoding.ASCII.GetString(z, i + 12, e - (i + 12));
                    if (!GoodName(name, own)) continue;
                    long ds = e + 1;
                    if (ds + len > z.Length) continue;
                    bool hasTerminator = ds + len < z.Length && z[ds + len] == 0;
                    var rf = new CodRawFile { Name = name, Length = (int)len, RecordOffset = i, DataOffset = (int)ds };
                    if (hasTerminator) Classify(rf);
                    // Packed T5 scripts can be followed immediately by the next asset without a zone terminator.
                    bool packedBo1Script = Kind.Game == CodGame.BO1 && !rf.IsText && CodScripts.IsScript(name) && ReadBo1ScriptRecord(rf);
                    if (hasTerminator || packedBo1Script) RawFiles.Add(rf);
                }
                else if (tail == 0 && len == 0 && i + 13 < z.Length && z[i + 12] == (byte)',')
                {
                    int e = NameEnd(z, i + 13);
                    if (e < 0) continue;
                    string name = Encoding.ASCII.GetString(z, i + 13, e - (i + 13));
                    if (!GoodName(name, null)) continue;
                    RawFiles.Add(new CodRawFile { Name = name, RecordOffset = i, IsReference = true });
                }
            }
        }

        private static int IndexOfFF(byte[] z, int from)
        {
            for (int i = Math.Max(0, from); i + 4 <= z.Length; i++)
            {
                if (z[i] != 0xFF) continue;
                if (z[i + 1] == 0xFF && z[i + 2] == 0xFF && z[i + 3] == 0xFF) return i;
            }
            return -1;
        }

        private static int NameEnd(byte[] z, int from)
        {
            int max = Math.Min(z.Length, from + 256);
            for (int i = from; i < max; i++) if (z[i] == 0) return i > from ? i : -1;
            return -1;
        }

        /// <summary>A real raw file name: a path of letters, digits and _-./\ space, 3+ long, starting with a letter or digit, with a
        /// folder or extension (or the zone's own name). This keeps out look-alike bytes inside images and sounds.
        /// <paramref name="dollar"/> also allows '$' (MW2's empty "codescripts/$default").</summary>
        private static bool GoodName(string n, string own, bool dollar = false)
        {
            if (n.Length < 2) return false;
            bool letter = false;
            foreach (char c in n)
            {
                if (char.IsLetter(c) && c < 128) letter = true;
                else if (!(char.IsDigit(c) || c == '_' || c == '-' || c == '.' || c == '/' || c == '\\' || c == ' ' || (dollar && c == '$'))) return false;
            }
            if (!letter || !char.IsLetterOrDigit(n[0])) return false;
            if (own != null && n == own) return true;
            return n.Length >= 3 && (n.IndexOf('/') > 0 || n.IndexOf('\\') > 0 || n.IndexOf('.') > 0);
        }

        private static bool IsTextRange(byte[] z, int at, int len)
        {
            for (int i = at; i < at + len; i++) { byte c = z[i]; if (c < 0x20 && c != 9 && c != 10 && c != 13) return false; }
            return true;
        }

        public byte[] GetData(CodRawFile r)
        {
            if (r.IsReference || r.DataOffset < 0) return new byte[0];
            if (r.IsCompiledScript)
            {
                // a compiled Ghosts script as stored: its zlib part then its bytecode (decompiling it comes next)
                var s = new byte[r.CompressedLength + r.BytecodeLength];
                Buffer.BlockCopy(Zone, r.DataOffset, s, 0, s.Length);
                return s;
            }
            if (r.Compressed) return Unzlib(Zone, r.DataOffset, r.CompressedLength, r.Length);
            var d = new byte[r.Length];
            Buffer.BlockCopy(Zone, r.DataOffset, d, 0, r.Length);
            return d;
        }

        /// <summary>The contents as text (Windows-1252, as the games store it).</summary>
        public string GetText(CodRawFile r) => r.IsReference || r.DataOffset < 0 ? "" : r.Compressed ? Latin.GetString(GetData(r)) : Latin.GetString(Zone, r.DataOffset, r.Length - r.TrailingZeros);

        /// <summary>Sets IsText and TrailingZeros from the bytes in the zone.</summary>
        private void Classify(CodRawFile r)
        {
            int end = r.DataOffset + r.Length, z = 0;
            while (z < r.Length && Zone[end - 1 - z] == 0) z++;
            r.TrailingZeros = z;
            r.IsText = z < r.Length && IsTextRange(Zone, r.DataOffset, r.Length - z);
            if (z == r.Length) { r.IsText = true; }                        // all zeros = an emptied file: text with all its room free
        }

        public static readonly Encoding Latin = Encoding.GetEncoding(1252);

        /// <summary>How many bytes a replacement may have.</summary>
        public static int Room(CodRawFile r) => r.IsReference || r.BadScriptChecksum ? 0 : r.Compressed ? r.CompressedLength : r.Length;

        /// <summary>
        /// Puts new contents in place. Text may be shorter (padded with spaces, which every CoD text parser skips); other
        /// files must keep their exact size. Nothing else in the zone moves. Throws with a plain reason when it cannot.
        /// </summary>
        public void Replace(CodRawFile r, byte[] data)
        {
            if (r == null || !RawFiles.Contains(r)) throw new ArgumentException("That raw file is not in this fastfile.");
            if (r.BadScriptChecksum) throw new InvalidOperationException("This script is read-only because its stored checksum failed.");
            if (r.Compressed) { ReplaceCompressed(r, data); return; }
            if (r.IsReference) throw new InvalidOperationException(r.Name + " is only a reference here - its contents live in another fastfile.");
            if (data.Length > r.Length)
                throw new InvalidOperationException(r.Name + " is " + (data.Length - r.Length) + " bytes too long: it has room for " + r.Length + " bytes and the new one has " + data.Length + ". Remove comments or blank lines to make it fit (growing a file needs a full zone rebuild, which is not built yet).");
            if (data.Length == r.Length && data.SequenceEqual(new ArraySegment<byte>(Zone, r.DataOffset, r.Length))) return;
            // a Black Ops II compiled script may be swapped for a smaller one: the game finds everything through the script's own header
            // offsets, so zeros after it are never read (checked: the new file must decode completely as a T6 script)
            bool t6Swap = !r.IsText && GscT6.IsT6(data) && IsT6Script(r);
            if (t6Swap)
            {
                try { GscT6.Disassemble(data); }
                catch (InvalidDataException ex) { throw new InvalidOperationException("The new file for " + r.Name + " does not read as a Black Ops II compiled script: " + ex.Message); }
            }
            if (data.Length < r.Length && !r.IsText && !t6Swap)
                throw new InvalidOperationException(r.Name + " is not a text file, so its replacement must be exactly " + r.Length + " bytes (it is " + data.Length + ").");
            if (r.IsText) foreach (byte c in data) if (c == 0) throw new InvalidOperationException("The new text holds a zero byte, which would cut the script short in the game.");
            // spare room: zeros when the file already ended in zeros (as mod tools leave it) or after a compiled script, else spaces
            byte pad = r.TrailingZeros > 0 || t6Swap ? (byte)0 : (byte)' ';
            if (data.Length < r.Length && data.SequenceEqual(new ArraySegment<byte>(Zone, r.DataOffset, data.Length))
                && new ArraySegment<byte>(Zone, r.DataOffset + data.Length, r.Length - data.Length).All(b => b == pad)) return;
            Buffer.BlockCopy(data, 0, Zone, r.DataOffset, data.Length);
            for (int i = r.DataOffset + data.Length; i < r.DataOffset + r.Length; i++) Zone[i] = pad;
            bool wasText = r.IsText;
            Classify(r);
            if (wasText) r.IsText = true;
            Changed = true;
        }

        public void ReplaceText(CodRawFile r, string text) => Replace(r, Latin.GetBytes(text));

        // ---------- writing ----------

        /// <summary>The whole fastfile with the current zone. Unsigned files: header + zlib. Signed files: the same authed-chunk
        /// layout with fresh chunk hashes. The original RSA signature only authenticates the original content.</summary>
        public byte[] ToBytes()
        {
            if (Kind.Game == CodGame.Ghosts || Kind.Game == CodGame.MW2 || Kind.Game == CodGame.MW3) return GhostsToBytes();
            if (Kind.Game == CodGame.BO2) return Bo2ToBytes();
            if (Kind.Game == CodGame.BO1) return Bo1ToBytes();
            byte[] stream = Deflate(Zone);
            if (!Kind.Signed)
            {
                var o = new byte[12 + stream.Length];
                Buffer.BlockCopy(Encoding.ASCII.GetBytes(Kind.Magic), 0, o, 0, 8);
                BE.W32(o, 8, Kind.Version);
                Buffer.BlockCopy(stream, 0, o, 12, stream.Length);
                return o;
            }
            int chunks = (stream.Length + Chunk - 1) / Chunk;
            int groups = (chunks + ChunksPerGroup - 1) / ChunksPerGroup;
            if (groups > MaxGroups) throw new InvalidOperationException("The zone is too large for a signed fastfile (" + MaxGroups + " groups of 2 MB).");
            var outp = new MemoryStream();
            var header = (byte[])_authHeader.Clone();
            Array.Clear(header, MasterAt, 32 * MaxGroups);
            outp.Write(header, 0, header.Length);
            using (var sha = SHA256.Create())
            {
                for (int g = 0; g < groups; g++)
                {
                    var hashChunk = new byte[Chunk];
                    int first = g * ChunksPerGroup, count = Math.Min(ChunksPerGroup, chunks - first);
                    var block = new byte[count * Chunk];
                    int take = Math.Min(block.Length, stream.Length - first * Chunk);
                    Buffer.BlockCopy(stream, first * Chunk, block, 0, take);   // the last chunk is zero-padded to 8 KB
                    for (int k = 0; k < count; k++) Buffer.BlockCopy(sha.ComputeHash(block, k * Chunk, Chunk), 0, hashChunk, 32 * k, 32);
                    Buffer.BlockCopy(sha.ComputeHash(hashChunk), 0, header, MasterAt + 32 * g, 32);
                    outp.Write(hashChunk, 0, Chunk);
                    outp.Write(block, 0, block.Length);
                }
                Buffer.BlockCopy(sha.ComputeHash(header, 0x138, 0x1FDC - 0x138), 0, header, 0x18, 32);
            }
            var bytes = outp.ToArray();
            Buffer.BlockCopy(header, 0, bytes, 0, header.Length);
            return bytes;
        }

        /// <summary>Writes a copy at another path. An existing destination is replaced only when requested.</summary>
        public void SaveAs(string path, bool overwrite = false)
        {
            if (Path != null && string.Equals(System.IO.Path.GetFullPath(path), System.IO.Path.GetFullPath(Path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("To write into the opened fastfile use Save; Save a copy writes a different file.");
            WriteChecked(path, replace: overwrite && File.Exists(path));
        }

        /// <summary>
        /// Writes the changes INTO the opened fastfile. The new bytes are built, read back and checked first, written beside
        /// it, and only then swapped in (one rename), so a failure leaves the old file whole. A backup is the caller's job.
        /// </summary>
        public void Save()
        {
            if (Path == null) throw new InvalidOperationException("This fastfile was not opened from a file.");
            if ((File.GetAttributes(Path) & FileAttributes.ReadOnly) != 0) throw new IOException(System.IO.Path.GetFileName(Path) + " is read-only.");
            byte[] written = WriteChecked(Path, replace: true, checkSource: true);
            using (var sha = SHA256.Create()) _sourceHash = sha.ComputeHash(written);
            Changed = false;
        }

        /// <summary>Verifies the rebuilt zone before writing and publishes it from a temporary file beside the destination.</summary>
        private byte[] WriteChecked(string path, bool replace, bool checkSource = false)
        {
            var bytes = ReadUnchangedCopy();
            if (bytes == null)
            {
                bytes = ToBytes();
                var check = FromBytes(bytes, ZoneName);
                if (!check.Zone.SequenceEqual(Zone)) throw new InvalidDataException("The rebuilt fastfile did not read back the same - nothing was written.");
                if (Kind.Signed && !check.HashTreeOk) throw new InvalidDataException("The rebuilt hashes did not check out - nothing was written.");
            }
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(bytes, 0, bytes.Length);
                if (checkSource)
                {
                    // Keep ordinary writers out between checking the opened bytes and replacing them.
                    using (var source = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    using (var sha = SHA256.Create())
                    {
                        EnsureSource(sha.ComputeHash(source));
                        File.Replace(tmp, path, null);
                    }
                }
                else if (replace) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally
            {
                File.Delete(tmp);
            }
            return bytes;
        }

        private byte[] ReadUnchangedCopy()
        {
            if (Changed || Path == null) return null;
            byte[] bytes = File.ReadAllBytes(Path);
            using (var sha = SHA256.Create()) EnsureSource(sha.ComputeHash(bytes));
            return bytes;
        }

        private void EnsureSource(byte[] hash)
        {
            if (!_sourceHash.SequenceEqual(hash))
                throw new IOException("The source fastfile changed on disk after it was opened: " + Path);
        }

        /// <summary>zlib (RFC 1950) around .NET's deflate at its fast level - header 78 01 like Activision's own files - then Adler-32 big-endian.</summary>
        public static byte[] Deflate(byte[] data)
        {
            var ms = new MemoryStream();
            ms.WriteByte(0x78); ms.WriteByte(0x01);
            using (var d = new DeflateStream(ms, CompressionLevel.Fastest, true)) d.Write(data, 0, data.Length);
            uint a = Adler32(data);
            ms.WriteByte((byte)(a >> 24)); ms.WriteByte((byte)(a >> 16)); ms.WriteByte((byte)(a >> 8)); ms.WriteByte((byte)a);
            return ms.ToArray();
        }

        public static uint Adler32(byte[] d)
        {
            uint a = 1, b = 0;
            int i = 0;
            while (i < d.Length)
            {
                int n = Math.Min(5552, d.Length - i);
                for (int k = 0; k < n; k++) { a += d[i++]; b += a; }
                a %= 65521; b %= 65521;
            }
            return (b << 16) | a;
        }

        /// <summary>Copies every raw file (not references) under <paramref name="folder"/>, keeping their folders. Returns the count.</summary>
        public int ExtractAll(string folder)
        {
            int n = 0;
            foreach (var r in RawFiles)
            {
                if (r.IsReference) continue;
                string rel = r.Name.Replace('/', '\\');
                string target = PathSafety.CombineUnder(folder, rel);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target));
                File.WriteAllBytes(target, GetData(r));
                n++;
            }
            return n;
        }

        private static bool Same(byte[] h, byte[] b, int at)
        {
            if (at + h.Length > b.Length) return false;
            for (int i = 0; i < h.Length; i++) if (h[i] != b[at + i]) return false;
            return true;
        }

        private static bool AllZero(byte[] b, int at, int n)
        {
            for (int i = at; i < at + n; i++) if (b[i] != 0) return false;
            return true;
        }

        /// <summary>
        /// Asset type label. Only "raw file" (0x21 on Xbox 360 World at War) is proven by the records themselves; the
        /// Xbox 360 numbering differs from the PC game's, so the other types are shown by number until they are proven.
        /// </summary>
        public static string WawTypeName(int t) => t == WawRawFileType ? "raw file" : "type 0x" + t.ToString("X2");

        /// <summary>Asset type label for this file's game (only the proven ones are named).</summary>
        public string TypeName(int t)
        {
            switch (Kind?.Game)
            {
                case CodGame.BO1: return t == Bo1RawFileType ? "raw file" : "type 0x" + t.ToString("X2");
                case CodGame.BO2: return t == 0x2A ? "raw file" : t == 0x32 ? "script parse tree" : "type 0x" + t.ToString("X2");
                case CodGame.Ghosts: return t == GhostsRawFileType ? "raw file" : t == GhostsScriptFileType ? "script file (compiled)" : t == 0x31 ? "lua file" : "type 0x" + t.ToString("X2");
                case CodGame.MW2: return t == Mw2RawFileType ? "raw file" : t == Mw2RawFileType + 1 ? "string table" : "type 0x" + t.ToString("X2");
                case CodGame.MW3: return t == Mw3RawFileType ? "raw file" : t == Mw3ScriptFileType ? "script file (compiled)" : t == Mw3ScriptFileType + 1 ? "string table" : "type 0x" + t.ToString("X2");
                default: return WawTypeName(t);
            }
        }
    }

    /// <summary>What <see cref="CodScripts.ExtractGame"/> did.</summary>
    public sealed class ScriptExtractReport
    {
        public string Folder = "";
        public int FastFiles, ReadFastFiles, Scripts, Unique, Duplicates, Variants;
        public List<string> Skipped { get; } = new List<string>();
    }

    /// <summary>
    /// Every script (.gsc / .csc) of a whole game at once: each fastfile in the game folder is opened in turn and its
    /// scripts written under one folder, keeping their paths. A script many zones carry (maps/_utility.gsc...) is written
    /// once; a zone whose copy differs gets its own "name.zone.gsc" beside it. _scripts-index.txt lists every copy found.
    /// World at War stores its scripts as source, so they come out readable as they are; games that store compiled
    /// scripts (Black Ops II and later) will be decompiled here once their fastfiles can be read.
    /// </summary>
    public static class CodScripts
    {
        public static bool IsScript(string name)
        {
            string ext = System.IO.Path.GetExtension(name ?? "").ToLowerInvariant();
            return ext == ".gsc" || ext == ".csc";
        }

        /// <summary>Script path without extension, backslashes - the form #include and path::name calls use.</summary>
        public static string IncludeKey(string rawName)
        {
            string n = rawName.Replace('/', '\\');
            string ext = System.IO.Path.GetExtension(n);
            return ext.Length > 0 ? n.Substring(0, n.Length - ext.Length) : n;
        }

        /// <summary>Adds the functions of every script in <paramref name="ff"/> to an index (all copies of a script merged): source
        /// scripts by their text, Ghosts / MW3 compiled scripts by their functions (under their path and, for a numbered one, the path
        /// its number stands for) - the latter is what #include in Ghosts / MW3 source compiles against.</summary>
        public static void AddToIndex(Dictionary<string, Dictionary<string, int>> index, CodFastFile ff)
        {
            foreach (var r in ff.RawFiles)
            {
                if (r.IsReference) continue;
                if (r.IsText && IsScript(r.Name))
                {
                    string key = IncludeKey(r.Name);
                    if (!index.TryGetValue(key, out var have)) index[key] = have = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in GscChecker.DefinedFunctions(ff.GetText(r)))
                        if (!have.TryGetValue(kv.Key, out int n) || n < kv.Value) have[kv.Key] = kv.Value;
                }
                else if (r.IsCompiledScript && ff.CanDecompile)
                {
                    List<GscFunction> fs;
                    try { fs = ff.DisassembleScript(r); } catch (InvalidDataException) { continue; }
                    foreach (var name in new[] { r.Name, r.Alias })
                    {
                        if (string.IsNullOrEmpty(name) || name.StartsWith("(", StringComparison.Ordinal)) continue;   // "(name not found) ..."
                        string key = IncludeKey(name);
                        if (!index.TryGetValue(key, out var have)) index[key] = have = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        foreach (var f in fs)
                        {
                            int args = f.Ops.TakeWhile(o => o.Name == "SafeCreateVariableFieldCached").Count();   // its parameters
                            if (!have.TryGetValue(f.Name, out int n) || n < args) have[f.Name] = args;
                        }
                    }
                }
            }
        }

        /// <summary>The functions of every script in a game folder's readable fastfiles - what the checker uses to judge
        /// #include and path::name calls. World at War: 67 fastfiles in about half a minute.</summary>
        public static Dictionary<string, Dictionary<string, int>> BuildIndex(string gameFolder, Action<string, int, int> progress, System.Threading.CancellationToken ct)
        {
            var index = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            var files = FastFilesIn(gameFolder);
            for (int i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(System.IO.Path.GetFileName(files[i]), i, files.Count);
                try
                {
                    var kind = CodFastFile.IdentifyFile(files[i]);
                    if (kind == null || !kind.Readable) continue;
                    AddToIndex(index, CodFastFile.Open(files[i]));
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is NotSupportedException || ex is IOException || ex is UnauthorizedAccessException) { }
            }
            return index;
        }

        /// <summary>The fastfiles of a game folder (sub-folders too, e.g. "english"), in name order.</summary>
        public static List<string> FastFilesIn(string gameFolder) =>
            Directory.GetFiles(gameFolder, "*.ff", SearchOption.AllDirectories)
                     .Where(p => string.Equals(System.IO.Path.GetExtension(p), ".ff", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>
        /// Writes the scripts into a NEW folder "&lt;game folder name&gt; scripts" (numbered when it exists) under
        /// <paramref name="outRoot"/>; nothing that is already there is ever overwritten.
        /// </summary>
        public static ScriptExtractReport ExtractGame(string gameFolder, string outRoot, Action<string, int, int> progress, System.Threading.CancellationToken ct)
        {
            string gameRoot = System.IO.Path.GetFullPath(gameFolder).TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
            var files = FastFilesIn(gameRoot);
            if (files.Count == 0) throw new FileNotFoundException("There are no .ff files in " + gameFolder + ".");
            string staging = PathSafety.CombineUnder(outRoot, ".x360gamehack-scripts-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                var rep = ExtractScripts(gameRoot, files, staging, progress, ct);
                ct.ThrowIfCancellationRequested();
                string baseName = new DirectoryInfo(gameFolder).Name + " scripts";
                for (int number = 1; ; number++)
                {
                    string suffix = number == 1 ? "" : " (" + number + ")";
                    string folderName = baseName.Substring(0, Math.Min(baseName.Length, 240 - suffix.Length)) + suffix;
                    string destination = PathSafety.CombineUnder(outRoot, folderName);
                    if (Directory.Exists(destination) || File.Exists(destination)) continue;
                    try { Directory.Move(staging, destination); }
                    catch (IOException) when (Directory.Exists(destination) || File.Exists(destination)) { continue; }
                    rep.Folder = destination;
                    return rep;
                }
            }
            finally
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
                catch (IOException ex) { Log.Warn("Could not remove incomplete script export: " + ex.Message); }
                catch (UnauthorizedAccessException ex) { Log.Warn("Could not remove incomplete script export: " + ex.Message); }
            }
        }

        private static ScriptExtractReport ExtractScripts(string gameRoot, List<string> files, string outFolder, Action<string, int, int> progress, System.Threading.CancellationToken ct)
        {
            var rep = new ScriptExtractReport { FastFiles = files.Count };
            var versions = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var index = new StringBuilder("script\tsize\tsha1\tfastfile\tsaved as\r\n");
            using (var sha = SHA1.Create())
            {
                for (int i = 0; i < files.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string path = files[i], source = path.Substring(gameRoot.Length), zone = System.IO.Path.GetFileNameWithoutExtension(path);
                    progress?.Invoke(System.IO.Path.GetFileName(path), i, files.Count);
                    FastFileKind kind;
                    try { kind = CodFastFile.IdentifyFile(path); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { rep.Skipped.Add(source + ": " + ex.Message); continue; }
                    if (kind == null) { rep.Skipped.Add(source + ": not a Call of Duty fastfile"); continue; }
                    if (!kind.Readable) { rep.Skipped.Add(source + ": " + kind + " - not readable yet"); continue; }
                    CodFastFile ff;
                    try { ff = CodFastFile.Open(path); }
                    catch (Exception ex) when (ex is InvalidDataException || ex is NotSupportedException || ex is IOException || ex is UnauthorizedAccessException)
                    { rep.Skipped.Add(source + ": " + ex.Message); continue; }
                    rep.ReadFastFiles++;
                    foreach (var r in ff.RawFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (r.IsReference || !(IsScript(r.Name) || r.IsCompiledScript)) continue;
                        bool decompiled = ff.IsDecompilable(r);
                        byte[] data;
                        try
                        {
                            // Functions that do not decompile are listed with a directive to keep their bytecode when editing this script.
                            data = decompiled ? Encoding.UTF8.GetBytes(ff.Decompile(r, keepOriginalFunctions: true).Text) : ff.GetData(r);
                        }
                        catch (InvalidDataException ex) { rep.Skipped.Add(source + " " + r.Shown + ": " + ex.Message); continue; }
                        string h = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
                        // compiled scripts of Ghosts / MW3 / BO2 are written decompiled; anything else compiled stays .gscbin (as stored)
                        string relBase = (r.Alias ?? r.Name).Replace('/', '\\');
                        string rel = relBase + (decompiled ? (IsScript(relBase) ? "" : ".gsc") : r.IsCompiledScript ? ".gscbin" : !r.IsText ? "bin" : "");
                        string preferred = PathSafety.CombineUnder(outFolder, rel);
                        if (!versions.TryGetValue(rel, out var hashes))
                        {
                            hashes = new Dictionary<string, string>(StringComparer.Ordinal);
                            versions.Add(rel, hashes);
                        }
                        rep.Scripts++;
                        bool duplicate = hashes.TryGetValue(h, out string saved);
                        if (duplicate) rep.Duplicates++;
                        else
                        {
                            string target = ScriptPath(preferred, zone, hashes.Count > 0);
                            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target));
                            using (var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                                stream.Write(data, 0, data.Length);
                            saved = target.Substring(outFolder.Length + 1);
                            if (hashes.Count == 0) rep.Unique++;
                            else rep.Variants++;
                            hashes.Add(h, saved);
                        }
                        index.Append(r.Name).Append('\t').Append(data.Length).Append('\t').Append(h).Append('\t').Append(source).Append('\t');
                        if (duplicate) index.Append("same as ");
                        index.Append(saved).Append("\r\n");
                    }
                }
            }
            if (rep.Skipped.Count > 0) index.Append("\r\nnot read:\r\n").Append(string.Join("\r\n", rep.Skipped)).Append("\r\n");
            File.WriteAllText(System.IO.Path.Combine(outFolder, "_scripts-index.txt"), index.ToString());
            progress?.Invoke("", files.Count, files.Count);
            return rep;
        }

        private static string ScriptPath(string preferred, string zone, bool variant)
        {
            if (!variant && !File.Exists(preferred) && !Directory.Exists(preferred)) return preferred;
            string folder = System.IO.Path.GetDirectoryName(preferred);
            string stem = System.IO.Path.GetFileNameWithoutExtension(preferred);
            string ext = System.IO.Path.GetExtension(preferred);
            string variantName = stem + "." + PathSafety.SafeName(zone);
            for (int number = 1; ; number++)
            {
                string suffix = number == 1 ? "" : " (" + number + ")";
                string name = variantName.Substring(0, Math.Min(variantName.Length, Math.Max(0, 240 - suffix.Length - ext.Length)));
                string target = System.IO.Path.Combine(folder, name + suffix + ext);
                if (!File.Exists(target) && !Directory.Exists(target)) return target;
            }
        }
    }
}
