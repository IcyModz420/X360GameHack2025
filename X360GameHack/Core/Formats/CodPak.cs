using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Org.BouncyCastle.Utilities.Zlib;
using X360GameHack.Core.Net;
using X360GameHack.Core.Services;

namespace X360GameHack.Core.Formats
{
    internal enum CodPakKind { Unknown, GhostsSound, GhostsImage, BlackOps2Image, XMem, ModernWarfare3Image, ModernWarfare2Image }

    internal sealed class CodPakEntry
    {
        public string Name { get; }
        public long Offset { get; }
        public long Length { get; }
        public int? DecodedLength { get; }
        public string DecodedExtension { get; }
        public string DecodedDescription { get; }
        public string DecodedName => System.IO.Path.GetFileNameWithoutExtension(Name) + (DecodedExtension ?? ".bin");

        public CodPakEntry(string name, long offset, long length, int? decodedLength = null, string decodedExtension = null, string decodedDescription = null)
        {
            Name = name;
            Offset = offset;
            Length = length;
            DecodedLength = decodedLength;
            DecodedExtension = decodedExtension;
            DecodedDescription = decodedDescription;
        }
    }

    internal sealed class CodPak
    {
        private const int IpakBlockHeaderSize = 128;
        private const int XboxIpakSectionAlignment = 0x40000;
        private const int XboxIpakFrameSize = 0x7FF0;
        private const int MaxIpakImageSize = 0x1000000;
        private const int StreamedTextureWindowBits = 19;
        private const int MaxStreamedTextureSize = 64 * 1024 * 1024;
        private const int ZlibBufferSize = 0x10000;
        private static readonly int[] DeflatePaddingRemainders = { 0, 6, 7, 13, 9 };
        private const int XMemFrameSize = 0x8000;
        private const int MaxXMemPackedFrameSize = XMemFrameSize + 6155;
        public const int DefaultXMemWindowKiB = (1 << StreamedTextureWindowBits) / 1024;
        public static IReadOnlyList<int> XMemWindowSizes { get; } = Array.AsReadOnly(new[] { DefaultXMemWindowKiB, 128, 32, 64, 256, 1024, 2048 });

        private readonly List<CodPakEntry> _entries = new List<CodPakEntry>();
        public string Path { get; }
        public CodPakKind Kind { get; }
        public IReadOnlyList<CodPakEntry> Entries => _entries;
        private bool HasStreamedTextures => Kind == CodPakKind.GhostsImage || Kind == CodPakKind.ModernWarfare3Image || Kind == CodPakKind.ModernWarfare2Image;
        public bool CanReplace => Kind == CodPakKind.GhostsSound || HasStreamedTextures || Kind == CodPakKind.BlackOps2Image;
        public bool CanExtract => Kind != CodPakKind.Unknown;
        public bool CanDecode => HasStreamedTextures || Kind == CodPakKind.BlackOps2Image || Kind == CodPakKind.XMem;
        public bool CanReplaceDecoded => HasStreamedTextures || CanRebuildIpak;
        private bool CanRebuildIpak => Kind == CodPakKind.BlackOps2Image && _ipakSectionCount == 2 &&
            _ipakData.Offset % XboxIpakSectionAlignment == 0 && _ipakIndex.Offset % XboxIpakSectionAlignment == 0 &&
            _ipakData.Offset >= XboxIpakSectionAlignment && _ipakData.Offset + _ipakData.Length <= _ipakIndex.Offset;
        private uint _ipakSectionCount;
        private (int HeaderOffset, long Offset, long Length) _ipakData, _ipakIndex;

        private CodPak(string path, CodPakKind kind)
        {
            Path = path;
            Kind = kind;
        }

        public static CodPakKind Detect(string path, byte[] head)
        {
            if (head == null || head.Length < 4) return CodPakKind.Unknown;
            string magic = Encoding.ASCII.GetString(head, 0, 4);
            string ext = System.IO.Path.GetExtension(path);
            if (string.Equals(ext, ".xmem", StringComparison.OrdinalIgnoreCase) && head.Length >= 7)
            {
                int packedLength = head[0] == 0xFF ? (head[3] << 8) | head[4] : (head[0] << 8) | head[1];
                if (packedLength > 0 && packedLength <= MaxXMemPackedFrameSize) return CodPakKind.XMem;
            }
            if (string.Equals(ext, ".ipak", StringComparison.OrdinalIgnoreCase) && magic == "IPAK" &&
                head.Length >= 8 && BE.U32(head, 4) == 0x50000)
                return CodPakKind.BlackOps2Image;
            if (!string.Equals(ext, ".pak", StringComparison.OrdinalIgnoreCase)) return CodPakKind.Unknown;
            if (magic == "RIFF" && head.Length >= 22 && Encoding.ASCII.GetString(head, 8, 8) == "WAVEfmt " &&
                head[20] == 0x66 && head[21] == 1)
                return CodPakKind.GhostsSound;
            if (head.Length >= 12 && Encoding.ASCII.GetString(head, 0, 8) == "IWffu100")
            {
                uint version = BE.U32(head, 8);
                if (version == 558) return CodPakKind.GhostsImage;
                if (version == 112) return CodPakKind.ModernWarfare3Image;
                if (version == 269) return CodPakKind.ModernWarfare2Image;
            }
            return CodPakKind.Unknown;
        }

        public static CodPak Open(string path, CancellationToken ct)
        {
            using (var input = OpenSource(path))
            {
                var archive = new CodPak(path, Detect(path, Read(input, (int)Math.Min(input.Length, 24))));
                switch (archive.Kind)
                {
                    case CodPakKind.GhostsSound:
                        archive.ReadSounds(input, ct);
                        break;
                    case CodPakKind.BlackOps2Image:
                        archive.ReadIpakIndex(input, ct);
                        break;
                    case CodPakKind.GhostsImage:
                    case CodPakKind.ModernWarfare3Image:
                    case CodPakKind.ModernWarfare2Image:
                        archive.ReadStreamedImages(input, ct);
                        break;
                    case CodPakKind.XMem:
                        input.Position = 0;
                        int decodedLength = ReadXMem(input, input.Length, ct, standalone: true);
                        if (input.Position != input.Length)
                            throw new InvalidDataException(UiLanguage.Text("The file must contain one complete XMem stream."));
                        string xext = ".bin", xdesc = "Decompressed XMem data";
                        try
                        {
                            input.Position = 0;
                            using (var preview = new MemoryStream())
                            {
                                DecodeXMem(input, input.Length, preview, StreamedTextureWindowBits, ct, standalone: true);
                                var bytes = preview.ToArray();
                                (xext, xdesc) = SniffDecoded(bytes, bytes.Length, "Decompressed XMem data");
                            }
                        }
                        catch { }
                        archive._entries.Add(new CodPakEntry(System.IO.Path.GetFileName(path), 0, input.Length, decodedLength, xext, xdesc));
                        break;
                    default:
                        throw new InvalidDataException("This file does not contain a supported Call of Duty pack header.");
                }
                return archive;
            }
        }

        private void ReadStreamedImages(Stream input, CancellationToken ct)
        {
            input.Position = 0;
            if (Detect(Path, Read(input, 12)) != Kind)
                throw new InvalidDataException(UiLanguage.Text("The pack changed since it was opened. Reopen it and select the texture again."));
            bool zlib = Kind == CodPakKind.ModernWarfare2Image;
            byte[] incoming = zlib ? new byte[ZlibBufferSize] : null;
            byte[] outgoing = zlib ? new byte[ZlibBufferSize] : null;
            while (input.Position < input.Length)
            {
                long start = input.Position;
                int? decodedLength = null;
                string ext = ".bin", desc = "Texture stream (raw GPU data; metadata in .ff)";
                if (zlib)
                {
                    byte[] head = new byte[64];
                    int got = ReadZlib(input, input.Length, null, incoming, outgoing, ct, head);
                    (ext, desc) = SniffDecoded(head, got, desc);
                }
                else
                {
                    decodedLength = ReadXMem(input, input.Length, ct);
                }
                _entries.Add(new CodPakEntry($"{start:X8}" + (zlib ? ".zlib" : ".xmem"), start, input.Position - start, decodedLength, ext, desc));
            }
        }

        private void ReadSounds(Stream input, CancellationToken ct)
        {
            for (long start = 0; start < input.Length;)
            {
                ct.ThrowIfCancellationRequested();
                var wave = ReadWave(input, start, input.Length);
                _entries.Add(new CodPakEntry($"{start:X8}.wav", start, wave.Length));
                start += wave.Length;
            }
        }

        private static (long Length, byte[] Format) ReadWave(Stream input, long start, long fileEnd)
        {
            input.Position = start;
            var header = Read(input, 12);
            long length = (long)Le32(header, 4) + 8;
            if (Encoding.ASCII.GetString(header, 0, 4) != "RIFF" ||
                Encoding.ASCII.GetString(header, 8, 4) != "WAVE" || length < 12 || length > fileEnd - start)
                throw new InvalidDataException($"Invalid RIFF/WAVE record at 0x{start:X}.");
            byte[] format = null;
            bool data = false;
            long end = start + length;
            while (input.Position < end)
            {
                if (end - input.Position < 8) throw new InvalidDataException($"Truncated WAVE chunk at 0x{input.Position:X}.");
                var chunk = Read(input, 8);
                string id = Encoding.ASCII.GetString(chunk, 0, 4);
                uint size = Le32(chunk, 4);
                long next = input.Position + size + (size & 1);
                if (next > end) throw new InvalidDataException($"WAVE chunk extends beyond the record at 0x{start:X}.");
                if (id == "fmt " && format == null && size >= 16 && size <= 4096) format = Read(input, (int)size);
                if (id == "data") data = true;
                input.Position = next;
            }
            if (format == null || !data || format[0] != 0x66 || format[1] != 1)
                throw new InvalidDataException($"WAVE record at 0x{start:X} does not contain XMA2 audio.");
            return (length, format);
        }

        private void ReadIpakIndex(Stream input, CancellationToken ct)
        {
            // Layout reference: OpenAssetTools IPak documentation. Xbox 360 writes these fields big-endian.
            input.Position = 0;
            var header = Read(input, 16);
            uint count = BE.U32(header, 12);
            if (Encoding.ASCII.GetString(header, 0, 4) != "IPAK" || BE.U32(header, 4) != 0x50000 ||
                count > 2047 || 16L + 16L * count > input.Length)
                throw new InvalidDataException("Invalid or unsupported Xbox 360 IPAK header.");
            _ipakSectionCount = count;

            long dataStart = -1, dataSize = 0, indexStart = -1, indexSize = 0;
            uint indexCount = 0;
            for (int i = 0; i < count; i++)
            {
                var section = Read(input, 16);
                uint type = BE.U32(section, 0), offset = BE.U32(section, 4), size = BE.U32(section, 8);
                if ((long)offset + size > input.Length) throw new InvalidDataException("An IPAK section extends beyond the file.");
                if (type == 1 && indexStart < 0)
                {
                    indexStart = offset;
                    indexSize = size;
                    indexCount = BE.U32(section, 12);
                    _ipakIndex = (16 + i * 16, offset, size);
                }
                if (type == 2 && dataStart < 0)
                {
                    dataStart = offset;
                    dataSize = size;
                    _ipakData = (16 + i * 16, offset, size);
                }
            }
            if (dataStart < 0 || indexStart < 0 || 16L * indexCount > indexSize)
                throw new InvalidDataException("The IPAK data or index section is missing or truncated.");

            input.Position = indexStart;
            for (uint i = 0; i < indexCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = Read(input, 16);
                uint hash = BE.U32(entry, 0), name = BE.U32(entry, 4), offset = BE.U32(entry, 8), size = BE.U32(entry, 12);
                if ((long)offset + size > dataSize) throw new InvalidDataException($"IPAK entry {i} extends beyond the data section.");
                _entries.Add(new CodPakEntry($"{name:X8}_{hash:X8}_{offset:X8}.ipak-blocks", dataStart + offset, size, null, ".bin", "BO2 IPAK texture stream (raw GPU data)"));
            }
        }

        public void Extract(CodPakEntry entry, string output, CancellationToken ct)
        {
            if (!CanExtract || !_entries.Contains(entry)) throw new ArgumentException("Select a pack entry.");
            EnsureDifferentPath(output);
            using (var input = OpenSource(Path))
                WriteFile(output, target => WriteEntry(entry, input, target, false, ct));
        }

        public void ExtractDecoded(CodPakEntry entry, string output, CancellationToken ct, int xmemWindowKiB = DefaultXMemWindowKiB)
        {
            if (!CanDecode || !_entries.Contains(entry)) throw new ArgumentException("Select a decodable image entry.");
            EnsureDifferentPath(output);
            using (var input = OpenSource(Path))
                WriteFile(output, target => WriteEntry(entry, input, target, true, ct, xmemWindowKiB));
        }

        public int ExtractAll(string folder, bool decoded, IProgress<TransferProgress> progress, CancellationToken ct,
            int xmemWindowKiB = DefaultXMemWindowKiB)
        {
            if (!CanExtract || (decoded && !CanDecode)) throw new ArgumentException("This pack does not support the selected extraction format.");
            if (Directory.Exists(folder) || File.Exists(folder))
                throw new IOException("The extraction folder already exists. Choose another location.");

            Directory.CreateDirectory(folder);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = _entries.Sum(entry => entry.Length), done = 0;
            using (var input = OpenSource(Path))
            {
                foreach (var entry in _entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string baseName = decoded ? entry.DecodedName : entry.Name;
                    string name = baseName;
                    for (int suffix = 2; !names.Add(name); suffix++)
                        name = System.IO.Path.GetFileNameWithoutExtension(baseName) + "-" + suffix + System.IO.Path.GetExtension(baseName);
                    string output = PathSafety.CombineUnder(folder, name);
                    progress?.Report(new TransferProgress { File = name, Done = done, Total = total });
                    WriteFile(output, target => WriteEntry(entry, input, target, decoded, ct, xmemWindowKiB), replaceExisting: false);
                    done += entry.Length;
                }
            }
            progress?.Report(new TransferProgress { File = System.IO.Path.GetFileName(folder), Done = done, Total = total });
            return _entries.Count;
        }

        private void WriteEntry(CodPakEntry entry, Stream input, Stream target, bool decoded, CancellationToken ct,
            int xmemWindowKiB = DefaultXMemWindowKiB)
        {
            input.Position = entry.Offset;
            long end = entry.Offset + entry.Length;
            if (!decoded) Copy(input, target, entry.Length, ct);
            else if (HasStreamedTextures) DecodeStreamedTexture(input, end, target, ct);
            else if (Kind == CodPakKind.XMem)
            {
                if (!XMemWindowSizes.Contains(xmemWindowKiB))
                    throw new ArgumentException(UiLanguage.Text("Choose a supported XMem window size."));
                int windowBits = 10;
                for (int size = xmemWindowKiB; size > 1; size >>= 1) windowBits++;
                DecodeXMem(input, end, target, windowBits, ct, standalone: true);
            }
            else DecodeXboxIpak(input, end, target, ct);
        }

        private static void DecodeXboxIpak(Stream input, long end, Stream output, CancellationToken ct)
        {
            while (input.Position + IpakBlockHeaderSize <= end)
            {
                ct.ThrowIfCancellationRequested();
                var block = Read(input, IpakBlockHeaderSize);
                int count = block[0];
                if (count > 31) throw new InvalidDataException("An IPAK block has too many commands.");
                int outputOffset = (block[1] << 16) | (block[2] << 8) | block[3];
                for (int i = 0; i < count; i++)
                {
                    uint command = BE.U32(block, 4 + 4 * i);
                    uint type = command >> 24, length = command & 0xFFFFFF;
                    long commandEnd = input.Position + length;
                    if (commandEnd > end) throw new InvalidDataException("An IPAK command extends beyond the image entry.");
                    if (type == 0 || type == 2)
                    {
                        if (i == 0 && output.Position != outputOffset)
                            throw new InvalidDataException("IPAK block output offset does not match the decoded data.");
                        if (type == 0) Copy(input, output, length, ct);
                        else DecodeXMem(input, commandEnd, output, 17, ct);
                    }
                    else if (type != 0xCF)
                        throw new InvalidDataException($"Unsupported Xbox IPAK command 0x{type:X2}.");
                    input.Position = commandEnd;
                }
                input.Position = Align(input.Position, IpakBlockHeaderSize);
            }
            if (output.Position == 0) throw new InvalidDataException("The IPAK image entry contains no decoded data.");
        }

        private static void DecodeXMem(Stream input, long end, Stream output, int windowBits, CancellationToken ct, bool standalone = false)
        {
            using (var frames = new MemoryStream())
            {
                int length = ReadXMem(input, end, ct, frames, standalone: standalone);
                if (standalone && input.Position != end)
                    throw new InvalidDataException(UiLanguage.Text("The file must contain one complete XMem stream."));
                byte[] decoded = LzxDecoder.Decompress(frames.ToArray(), length, windowBits, false);
                ct.ThrowIfCancellationRequested();
                output.Write(decoded, 0, decoded.Length);
            }
        }

        private static int ReadXMem(Stream input, long end, CancellationToken ct, Stream frames = null,
            Action<long, int> frameRead = null, bool standalone = false)
        {
            int total = 0;
            while (end - input.Position >= 2)
            {
                ct.ThrowIfCancellationRequested();
                long frameHeader = input.Position;
                var header = Read(input, 2);
                int decodedLength = XMemFrameSize, packedLength = (header[0] << 8) | header[1];
                if (header[0] == 0xFF)
                {
                    if (end - input.Position < 3) throw new InvalidDataException("Truncated XMem frame header.");
                    var extra = Read(input, 3);
                    decodedLength = (header[1] << 8) | extra[0];
                    packedLength = (extra[1] << 8) | extra[2];
                }
                if (packedLength == 0)
                {
                    if (total == 0 || end - input.Position < 3 || Read(input, 3).Any(b => b != 0))
                        throw new InvalidDataException("Invalid XMem stream terminator.");
                    return total;
                }
                if (standalone && (total % XMemFrameSize != 0 || packedLength > MaxXMemPackedFrameSize))
                    throw new InvalidDataException(UiLanguage.Text("The file must contain one complete XMem stream."));
                if (decodedLength <= 0 || decodedLength > XMemFrameSize || packedLength > end - input.Position)
                    throw new InvalidDataException("XMem frame extends outside its entry.");
                total = checked(total + decodedLength);
                if (total > MaxStreamedTextureSize) throw new InvalidDataException("The decoded texture is larger than 64 MB.");
                frameRead?.Invoke(frameHeader, packedLength);
                if (frames == null) input.Position += packedLength;
                else Copy(input, frames, packedLength, ct);
            }
            if (standalone && input.Position == end && total > 0) return total;
            throw new InvalidDataException("The XMem stream has no terminator.");
        }

        private void DecodeStreamedTexture(Stream input, long end, Stream output, CancellationToken ct)
        {
            if (Kind == CodPakKind.ModernWarfare2Image)
                ReadZlib(input, end, output, new byte[ZlibBufferSize], new byte[ZlibBufferSize], ct);
            else DecodeXMem(input, end, output, StreamedTextureWindowBits, ct);
            if (input.Position != end)
                throw InvalidTextureStream();
        }

        private static int ReadZlib(Stream input, long end, Stream output, byte[] incoming, byte[] outgoing, CancellationToken ct, byte[] sniffHead = null)
        {
            var zlib = new ZStream { next_in = incoming, next_out = outgoing };
            if (zlib.inflateInit() != JZlib.Z_OK) throw InvalidTextureStream();
            int headLen = 0;
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (zlib.avail_in == 0 && input.Position < end)
                    {
                        zlib.next_in_index = 0;
                        zlib.avail_in = input.Read(incoming, 0, (int)Math.Min(incoming.Length, end - input.Position));
                        if (zlib.avail_in == 0) throw InvalidTextureStream();
                    }

                    zlib.next_out_index = 0;
                    zlib.avail_out = outgoing.Length;
                    int available = zlib.avail_in;
                    int result = zlib.inflate(JZlib.Z_NO_FLUSH);
                    if (zlib.total_out > MaxStreamedTextureSize || zlib.total_in > MaxStreamedTextureSize + ZlibBufferSize)
                        throw InvalidTextureStream();
                    if (sniffHead != null && zlib.next_out_index > 0 && headLen < sniffHead.Length)
                    {
                        int copy = Math.Min(zlib.next_out_index, sniffHead.Length - headLen);
                        Buffer.BlockCopy(outgoing, 0, sniffHead, headLen, copy);
                        headLen += copy;
                    }
                    output?.Write(outgoing, 0, zlib.next_out_index);
                    if (result == JZlib.Z_STREAM_END && zlib.total_out > 0)
                    {
                        // Keep look-ahead bytes available for the next independently compressed texture.
                        input.Position -= zlib.avail_in;
                        return headLen;
                    }
                    if (result != JZlib.Z_OK || (available == zlib.avail_in && zlib.next_out_index == 0))
                        throw InvalidTextureStream();
                }
            }
            finally { zlib.inflateEnd(); }
        }

        internal static (string Ext, string Desc) SniffDecoded(byte[] data, int length, string fallbackDesc)
        {
            if (data == null || length < 4) return (".bin", fallbackDesc);
            string m4 = Encoding.ASCII.GetString(data, 0, 4);
            if (m4 == "DDS ") return (".dds", "DirectDraw Surface texture (DDS)");
            if (m4.StartsWith("IWi", StringComparison.Ordinal)) return (".iwi", "Infinity Ward image (IWI)");
            if (m4 == "RIFF" && length >= 12 && Encoding.ASCII.GetString(data, 8, 4) == "WAVE") return (".wav", "WAVE audio");
            if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return (".png", "PNG image");
            if (data[0] == 'B' && data[1] == 'M' && length >= 14) return (".bmp", "Bitmap image");
            if (m4 == "IWff" || m4 == "TAff") return (".ff", "Call of Duty FastFile");
            if (m4 == "XEX2") return (".xex", "Xbox 360 executable (XEX2)");
            if (m4 == "XBEH") return (".xbe", "Original Xbox executable (XBE)");
            if (m4.StartsWith("BIK", StringComparison.Ordinal) || m4.StartsWith("KB2", StringComparison.Ordinal)) return (".bik", "Bink video");
            if (m4 == "OggS") return (".ogg", "Ogg Vorbis audio");
            int check = Math.Min(length, 64), textChars = 0;
            for (int i = 0; i < check; i++)
            {
                byte b = data[i];
                if ((b >= 32 && b < 127) || b == '\r' || b == '\n' || b == '\t') textChars++;
            }
            if (check >= 8 && textChars == check) return (".txt", "Plain text / script");
            return (".bin", fallbackDesc);
        }

        private static InvalidDataException InvalidTextureStream() =>
            new InvalidDataException(UiLanguage.Text("The entry must contain one complete compressed texture stream."));

        public void ReplaceEntry(CodPakEntry entry, string replacement, string output, CancellationToken ct, bool replaceExisting = true)
        {
            if (!CanReplace || !_entries.Contains(entry)) throw new ArgumentException("Select a replaceable pack entry.");
            EnsureDifferentPath(output);
            if (SamePath(replacement, output)) throw new IOException("Choose an output separate from the replacement file.");
            using (var input = OpenSource(Path))
            using (var source = OpenSource(replacement))
            {
                if (entry.Length != source.Length) throw new InvalidDataException("The replacement must have the same stored size as the selected entry.");
                if (Kind == CodPakKind.GhostsSound)
                {
                    var old = ReadWave(input, entry.Offset, input.Length);
                    var next = ReadWave(source, 0, source.Length);
                    if (old.Length != entry.Length || next.Length != source.Length || !old.Format.SequenceEqual(next.Format))
                        throw new InvalidDataException("Use one XMA2 WAVE file with the same format as the selected sound.");
                }
                else if (DecodedLength(input, entry.Offset, entry.Length, ct) != DecodedLength(source, 0, source.Length, ct))
                    throw new InvalidDataException("The replacement must decode to the same size as the selected texture.");
                WriteFile(output, target =>
                {
                    input.Position = source.Position = 0;
                    Copy(input, target, entry.Offset, ct);
                    Copy(source, target, source.Length, ct);
                    input.Position = entry.Offset + entry.Length;
                    Copy(input, target, input.Length - input.Position, ct);
                }, replaceExisting);
            }
        }

        public void ReplaceDecodedTexture(CodPakEntry entry, string replacement, string output, CancellationToken ct, bool replaceExisting = true)
        {
            if (SamePath(replacement, output)) throw new IOException("Choose an output separate from the replacement file.");
            using (var source = OpenSource(replacement))
                ReplaceDecodedTexture(entry, source, null, output, ct, replaceExisting);
        }

        public byte[] ReadGhostsTexture(CodPakEntry entry, CancellationToken ct)
        {
            if (Kind != CodPakKind.GhostsImage || !_entries.Contains(entry))
                throw new ArgumentException(UiLanguage.Text("Select a texture in a supported Xbox 360 pack."));
            using (var input = OpenSource(Path))
            using (var decoded = new MemoryStream())
            {
                WriteEntry(entry, input, decoded, true, ct);
                return decoded.ToArray();
            }
        }

        public IReadOnlyList<int> FindGhostsTextureReferences(CodPakEntry entry, uint packIndex, string fastFile, CancellationToken ct)
        {
            if (Kind != CodPakKind.GhostsImage || !_entries.Contains(entry) || packIndex == 0)
                throw new ArgumentException(UiLanguage.Text("Select a texture in a supported Xbox 360 pack."));
            const int headerSize = 0x1C, rowSize = 12;
            using (var input = OpenSource(fastFile))
            {
                var header = Read(input, (int)Math.Min(headerSize, input.Length));
                if (header.Length != headerSize || CodFastFile.Identify(header)?.Game != CodGame.Ghosts ||
                    !string.Equals(System.IO.Path.GetExtension(fastFile), ".ff", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(UiLanguage.Text("Choose an Xbox 360 Ghosts FastFile."));

                uint count = BE.U32(header, 0x18);
                if (count > int.MaxValue || count * (long)rowSize + 8 > input.Length - headerSize)
                    throw new InvalidDataException(UiLanguage.Text("The FastFile stream table is truncated."));

                var rows = new List<int>();
                var record = new byte[rowSize];
                for (int index = 0; index < count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    ReadExactly(input, record, record.Length);
                    if (BE.U32(record, 0) == packIndex && BE.U32(record, 4) == entry.Offset &&
                        BE.U32(record, 8) == entry.Offset + entry.Length)
                        rows.Add(index + 1);
                }
                return rows;
            }
        }

        public void ReplaceDecodedTexture(CodPakEntry entry, byte[] original, byte[] edited, string output, CancellationToken ct)
        {
            if (original == null) throw new ArgumentNullException(nameof(original));
            using (var source = new MemoryStream(edited, writable: false))
                ReplaceDecodedTexture(entry, source, original, output, ct, replaceExisting: true);
        }

        private void ReplaceDecodedTexture(CodPakEntry entry, Stream source, byte[] expected, string output, CancellationToken ct, bool replaceExisting)
        {
            int ordinal = _entries.IndexOf(entry);
            if (!CanReplaceDecoded || ordinal < 0)
                throw new ArgumentException(UiLanguage.Text("Select a texture in a supported Xbox 360 pack."));
            EnsureDifferentPath(output);
            using (var input = OpenSource(Path))
            {
                if (HasStreamedTextures)
                {
                    ReplaceStreamedTexture(input, source, expected, entry, ordinal, output, ct, replaceExisting);
                    return;
                }
                if (source.Length <= 0 || source.Length > MaxIpakImageSize)
                    throw new InvalidDataException("A replacement texture must contain between 1 byte and 16 MB of decoded data.");

                var current = new CodPak(Path, Kind);
                current.ReadIpakIndex(input, ct);
                if (!current.CanRebuildIpak || ordinal >= current.Entries.Count || !SameEntry(entry, current.Entries[ordinal]))
                    throw new InvalidDataException("The pack changed since it was opened. Reopen it and select the texture again.");

                byte[] texture = Read(source, (int)source.Length);
                byte[] original = ReadIpakTexture(input, entry, ct);
                CheckOriginalTexture(expected, original);
                if (texture.Length != original.Length)
                    throw new InvalidDataException("The replacement must have the same decoded size as the selected texture.");

                WriteFile(output, target =>
                {
                    input.Position = 0;
                    if (texture.SequenceEqual(original))
                    {
                        Copy(input, target, input.Length, ct);
                        return;
                    }
                    current.AppendIpakTexture(input, target, ordinal, texture, ct);
                }, replaceExisting);
            }
        }

        private static void CheckOriginalTexture(byte[] expected, byte[] current)
        {
            if (expected != null && !expected.SequenceEqual(current))
                throw new InvalidDataException(UiLanguage.Text("The texture changed while the editor was open. Reopen the texture before saving."));
        }

        private void ReplaceStreamedTexture(Stream input, Stream source, byte[] expected, CodPakEntry entry, int ordinal, string output,
            CancellationToken ct, bool replaceExisting)
        {
            var current = new CodPak(Path, Kind);
            current.ReadStreamedImages(input, ct);
            if (ordinal >= current.Entries.Count || !SameEntry(entry, current.Entries[ordinal]))
                throw new InvalidDataException(UiLanguage.Text("The pack changed since it was opened. Reopen it and select the texture again."));

            input.Position = entry.Offset;
            using (var decoded = new MemoryStream())
            {
                DecodeStreamedTexture(input, entry.Offset + entry.Length, decoded, ct);
                byte[] original = decoded.ToArray();
                CheckOriginalTexture(expected, original);
                if (source.Length != decoded.Length)
                    throw new InvalidDataException(UiLanguage.Text("The replacement must have the same decoded size as the selected texture."));

                byte[] texture = Read(source, (int)source.Length);
                if (texture.SequenceEqual(original))
                {
                    input.Position = 0;
                    WriteFile(output, target => Copy(input, target, input.Length, ct), replaceExisting);
                    return;
                }

                byte[] packed = Kind == CodPakKind.ModernWarfare2Image
                    ? CompressZlibTexture(texture, checked((int)entry.Length), ct)
                    : CompressXMemTexture(texture, entry.Length, ct);
                using (var stream = new MemoryStream(packed, writable: false))
                {
                    decoded.SetLength(0);
                    DecodeStreamedTexture(stream, stream.Length, decoded, ct);
                    if (!texture.SequenceEqual(decoded.ToArray()))
                        throw new InvalidDataException(UiLanguage.Text("The repacked texture failed its readback check."));
                }
                WriteFile(output, target =>
                {
                    input.Position = 0;
                    Copy(input, target, entry.Offset, ct);
                    target.Write(packed, 0, packed.Length);
                    input.Position = entry.Offset + entry.Length;
                    Copy(input, target, input.Length - input.Position, ct);
                }, replaceExisting);
            }
        }

        private static byte[] CompressZlibTexture(byte[] texture, int slotSize, CancellationToken ct)
        {
            for (int level = JZlib.Z_BEST_COMPRESSION; level >= JZlib.Z_NO_COMPRESSION; level--)
            {
                ct.ThrowIfCancellationRequested();
                byte[] packed;
                using (var output = new MemoryStream())
                {
                    using (var zlib = new ZOutputStreamLeaveOpen(output, level))
                        zlib.Write(texture, 0, texture.Length);
                    packed = output.ToArray();
                }
                int padding = slotSize - packed.Length;
                if (padding < 0) continue;
                if (padding == 0) return packed;

                // Empty non-final DEFLATE blocks leave the decoded bytes and Adler-32 intact.
                // A fixed block before the empty stored block lets padding fit individual bytes.
                int tail = DeflatePaddingRemainders[padding % 5];
                if (padding < tail) continue;
                var result = new byte[slotSize];
                Buffer.BlockCopy(packed, 0, result, 0, 2);
                int offset = 2;
                for (int count = (padding - tail) / 5; count > 0; count--)
                    offset = WriteEmptyDeflateBlocks(result, offset, 0);
                if (tail == 6 || tail == 13) offset = WriteEmptyDeflateBlocks(result, offset, 1);
                if (tail == 7 || tail == 13) offset = WriteEmptyDeflateBlocks(result, offset, 2);
                if (tail == 9) offset = WriteEmptyDeflateBlocks(result, offset, 3);
                Buffer.BlockCopy(packed, 2, result, offset, packed.Length - 2);
                return result;
            }
            throw new InvalidDataException(UiLanguage.Text("The edited zlib texture does not fit its original packed slot."));
        }

        private static int WriteEmptyDeflateBlocks(byte[] target, int offset, int fixedBlocks)
        {
            // BFINAL=0, BTYPE=01, and the seven zero bits of the fixed end-of-block code.
            for (int bit = 1; bit < 10 * fixedBlocks; bit += 10)
                target[offset + bit / 8] |= (byte)(1 << (bit % 8));
            // BFINAL=0 and BTYPE=00, followed by a zero LEN and its one's complement.
            int length = offset + (10 * fixedBlocks + 3 + 7) / 8;
            target[length + 2] = target[length + 3] = 0xFF;
            return length + 4;
        }

        private static byte[] CompressXMemTexture(byte[] texture, long slotSize, CancellationToken ct)
        {
            const int nativeFileHeader = 48, nativeBlockHeader = 4;
            const int payloadOffset = nativeFileHeader + nativeBlockHeader;
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string encoder = System.IO.Path.Combine(programFiles, "Microsoft Xbox 360 SDK", "bin", "win32", "xbcompress.exe");
            if (string.IsNullOrEmpty(programFiles) || !File.Exists(encoder))
                throw new FileNotFoundException(UiLanguage.Text("XMem texture edits require xbcompress.exe from the installed Xbox 360 SDK."));

            string work = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "X360GameHack", "xmem", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            string source = System.IO.Path.Combine(work, "texture.bin"), compressed = System.IO.Path.Combine(work, "texture.xbc");
            try
            {
                File.WriteAllBytes(source, texture);
                int nativeBlockKb = checked((int)(Align(texture.Length, XMemFrameSize) / 1024));
                string args = "/Q /N:" + nativeBlockKb.ToString(CultureInfo.InvariantCulture) + " /W:512 /P:512 " +
                    ToolRunner.Q(source) + " " + ToolRunner.Q(compressed);
                var result = ToolRunner.RunAsync(encoder, args, work, quiet: true, ct: ct).GetAwaiter().GetResult();
                ct.ThrowIfCancellationRequested();
                if (result.ExitCode != 0 || !File.Exists(compressed))
                    throw new IOException(UiLanguage.Text("The Xbox 360 SDK could not compress the XMem texture."));

                using (var native = OpenSource(compressed))
                {
                    if (native.Length < payloadOffset)
                        throw new InvalidDataException(UiLanguage.Text("The SDK returned an invalid XMem texture stream."));
                    byte[] header = Read(native, payloadOffset);
                    long length = native.Length - payloadOffset;
                    // xbcompress /N wraps the XMem stream in one big-endian native file block.
                    if (BE.U32(header, 0) != 0x0FF512EE || BE.U32(header, 0x10) != (1 << StreamedTextureWindowBits) ||
                        BE.U32(header, 0x18) != 0 || BE.U32(header, 0x1C) != texture.Length ||
                        BE.U32(header, 0x20) != 0 || BE.U32(header, 0x24) != length + nativeBlockHeader ||
                        BE.U32(header, nativeFileHeader) != length)
                        throw new InvalidDataException(UiLanguage.Text("The SDK returned an invalid XMem texture stream."));
                    if (length > slotSize)
                        throw XMemTextureDoesNotFit();
                    return FitXMemTexture(Read(native, checked((int)length)), slotSize, ct);
                }
            }
            finally
            {
                File.Delete(source);
                File.Delete(compressed);
                Directory.Delete(work);
            }
        }

        private static byte[] FitXMemTexture(byte[] packed, long size, CancellationToken ct)
        {
            const int terminator = 5;
            if (size == packed.Length) return packed;
            long last = 0;
            int stored = 0;
            using (var stream = new MemoryStream(packed, writable: false))
            {
                ReadXMem(stream, stream.Length, ct, frameRead: (header, length) =>
                {
                    last = header;
                    stored = length;
                });
                if (stream.Position != packed.Length)
                    throw new InvalidDataException(UiLanguage.Text("The SDK returned an invalid XMem texture stream."));
            }

            int pos = (int)last;
            int headerLength = packed[pos] == 0xFF ? 5 : 2;
            long expanded = size - last - headerLength - terminator;
            if (expanded < stored || expanded > MaxXMemPackedFrameSize)
                throw XMemTextureDoesNotFit();

            // Keep the padding inside the final frame. The Xbox SDK decoder accepts the padded frame
            // and the next texture starts at exactly its original offset.
            var fitted = new byte[checked((int)size)];
            Buffer.BlockCopy(packed, 0, fitted, 0, pos + headerLength + stored);
            fitted[pos + headerLength - 2] = (byte)(expanded >> 8);
            fitted[pos + headerLength - 1] = (byte)expanded;
            return fitted;
        }

        private static InvalidDataException XMemTextureDoesNotFit() =>
            new InvalidDataException(UiLanguage.Text("The edited XMem texture does not fit its original packed slot."));

        private void AppendIpakTexture(Stream input, Stream target, int ordinal, byte[] texture, CancellationToken ct)
        {
            // Keep the original data section and every other index entry byte for byte. The replacement starts a
            // fresh reader window, and the original index moves intact apart from its reference to the replaced data.
            Copy(input, target, _ipakIndex.Offset, ct);
            long start = target.Position;
            WriteIpakTextureBlocks(target, texture, ct);
            long end = target.Position;
            long newIndex = Align(end, XboxIpakSectionAlignment);
            long newLength = newIndex + (input.Length - _ipakIndex.Offset);
            if (newLength > uint.MaxValue) throw new IOException("The rebuilt pack exceeds the IPAK file size field.");
            target.Position = newIndex;
            Copy(input, target, input.Length - _ipakIndex.Offset, ct);

            WriteIpakUInt32(target, 8, newLength);
            WriteIpakUInt32(target, _ipakData.HeaderOffset + 8, end - _ipakData.Offset);
            WriteIpakUInt32(target, _ipakIndex.HeaderOffset + 4, newIndex);
            long entry = newIndex + ordinal * 16L;
            WriteIpakUInt32(target, entry + 8, start - _ipakData.Offset);
            WriteIpakUInt32(target, entry + 12, end - start);

            var check = new CodPak(Path, Kind);
            check.ReadIpakIndex(target, ct);
            if (check.Entries.Count != Entries.Count || !ReadIpakTexture(target, check.Entries[ordinal], ct).SequenceEqual(texture))
                throw new InvalidDataException("The rebuilt texture did not read back correctly.");
        }

        private static void WriteIpakTextureBlocks(Stream output, byte[] texture, CancellationToken ct)
        {
            const int framesPerBlock = 7;
            int address = 0;
            while (address < texture.Length)
            {
                ct.ThrowIfCancellationRequested();
                long start = output.Position;
                var header = new byte[IpakBlockHeaderSize];
                int blockOffset = address;
                int commands = 0;
                output.Position += header.Length;
                while (commands < framesPerBlock && address < texture.Length)
                {
                    int length = Math.Min(XboxIpakFrameSize, texture.Length - address);
                    byte[] frame = CodFastFile.StoredLzxChunk(texture, address, length);
                    output.Write(frame, 0, frame.Length);
                    output.Write(new byte[5], 0, 5);
                    BE.W32(header, 4 + commands * 4, 0x02000000u | (uint)(frame.Length + 5));
                    commands++;
                    address += length;
                }
                long end = Align(output.Position, IpakBlockHeaderSize);
                if (address < texture.Length)
                {
                    end = start + XboxIpakSectionAlignment;
                    BE.W32(header, 4 + commands * 4, 0xCF000000u | (uint)(end - output.Position));
                    commands++;
                }
                BE.W32(header, 0, ((uint)commands << 24) | (uint)blockOffset);
                output.Position = start;
                output.Write(header, 0, header.Length);
                output.SetLength(end);
                output.Position = end;
            }
        }

        private static byte[] ReadIpakTexture(Stream input, CodPakEntry entry, CancellationToken ct)
        {
            input.Position = entry.Offset;
            using (var decoded = new MemoryStream())
            {
                DecodeXboxIpak(input, entry.Offset + entry.Length, decoded, ct);
                return decoded.ToArray();
            }
        }

        private static bool SameEntry(CodPakEntry first, CodPakEntry second) =>
            first.Name == second.Name && first.Offset == second.Offset && first.Length == second.Length;

        private static long Align(long value, int boundary) => (value + boundary - 1) & ~(boundary - 1L);

        private static void WriteIpakUInt32(Stream output, long offset, long value)
        {
            var field = new byte[4];
            BE.W32(field, 0, checked((uint)value));
            output.Position = offset;
            output.Write(field, 0, field.Length);
        }

        private long DecodedLength(Stream input, long offset, long length, CancellationToken ct)
        {
            input.Position = offset;
            long end = offset + length;
            using (var output = new MemoryStream())
            {
                if (HasStreamedTextures)
                {
                    DecodeStreamedTexture(input, end, output, ct);
                }
                else DecodeXboxIpak(input, end, output, ct);
                return output.Length;
            }
        }

        private void EnsureDifferentPath(string output)
        {
            if (SamePath(output, Path)) throw new IOException("Choose an output separate from the opened pack.");
        }

        private static bool SamePath(string a, string b) =>
            string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        private static FileStream OpenSource(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        private static void WriteFile(string output, Action<Stream> write, bool replaceExisting = true)
        {
            string temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    write(target);
                if (replaceExisting && File.Exists(output)) File.Replace(temp, output, null);
                else File.Move(temp, output);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private static uint Le32(byte[] bytes, int at) =>
            (uint)bytes[at] | (uint)bytes[at + 1] << 8 | (uint)bytes[at + 2] << 16 | (uint)bytes[at + 3] << 24;

        private static byte[] Read(Stream input, int count)
        {
            var bytes = new byte[count];
            ReadExactly(input, bytes, count);
            return bytes;
        }

        private static void Copy(Stream input, Stream output, long size, CancellationToken ct)
        {
            var buffer = new byte[65536];
            while (size > 0)
            {
                ct.ThrowIfCancellationRequested();
                int count = (int)Math.Min(size, buffer.Length);
                ReadExactly(input, buffer, count);
                output.Write(buffer, 0, count);
                size -= count;
            }
        }

        private static void ReadExactly(Stream input, byte[] bytes, int count)
        {
            for (int offset = 0; offset < count;)
            {
                int n = input.Read(bytes, offset, count - offset);
                if (n == 0) throw new EndOfStreamException("The pack ended before the expected data.");
                offset += n;
            }
        }
    }
}
