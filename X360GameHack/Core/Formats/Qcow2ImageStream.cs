using System;
using System.IO;
using System.IO.Compression;

namespace X360GameHack.Core.Formats
{
    /// <summary>Read-only mapping of a standalone QCOW2 v2/v3 image to the virtual disk seen by FATX.</summary>
    internal sealed class Qcow2ImageStream : Stream
    {
        private const ulong OffsetMask = 0x00FFFFFFFFFFFE00UL;
        private const ulong Compressed = 1UL << 62;
        private readonly FileStream _file;
        private readonly byte[] _l1, _l2;
        private readonly int _clusterBits, _clusterSize, _entriesPerCluster;
        private readonly long _length;
        private long _position, _l2Offset = -1;
        private ulong _compressedDescriptor;
        private byte[] _decoded;

        internal static bool HasMagic(byte[] header) =>
            header != null && header.Length >= 4 && BE.U32(header, 0) == 0x514649FB;

        internal static bool IsImage(string path) => HasMagic(BE.ReadHead(path, 4));

        internal Qcow2ImageStream(string path)
        {
            _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                var header = new byte[104];
                ReadHost(0, header, 0, 72);
                uint version = BE.U32(header, 4);
                if (!HasMagic(header) || (version != 2 && version != 3))
                    throw new InvalidDataException("This is not a QCOW2 v2 or v3 disk image.");
                if (BE.U64(header, 8) != 0 || BE.U32(header, 32) != 0)
                    throw new NotSupportedException("Select an unencrypted, standalone QCOW2 disk without a backing file.");
                if (version == 3)
                {
                    ReadHost(72, header, 72, 32);
                    if (BE.U64(header, 72) != 0)
                        throw new NotSupportedException("This QCOW2 disk has incompatible features set. Open it in xemu or export a raw image first.");
                }
                uint bits = BE.U32(header, 20);
                ulong length = BE.U64(header, 24);
                if (bits < 9 || bits > 21 || length == 0 || length > long.MaxValue)
                    throw new InvalidDataException("Invalid QCOW2 cluster size or virtual disk length.");
                _clusterBits = (int)bits;
                _clusterSize = 1 << _clusterBits;
                _entriesPerCluster = _clusterSize / 8;
                _length = (long)length;
                uint l1Count = BE.U32(header, 36);
                ulong l1Offset = BE.U64(header, 40);
                if (l1Count == 0 || l1Count > (32 << 20) / 8 || l1Offset < (uint)_clusterSize ||
                    l1Offset > long.MaxValue || l1Offset % (uint)_clusterSize != 0 ||
                    length > (ulong)l1Count * (uint)_entriesPerCluster * (uint)_clusterSize)
                    throw new InvalidDataException("Invalid QCOW2 virtual disk mapping.");
                _l1 = new byte[checked((int)l1Count * 8)];
                _l2 = new byte[_clusterSize];
                ReadHost((long)l1Offset, _l1, 0, _l1.Length);
            }
            catch
            {
                _file.Dispose();
                throw;
            }
        }

        public override bool CanRead => _file.CanRead;
        public override bool CanSeek => _file.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long start;
            switch (origin)
            {
                case SeekOrigin.Begin: start = 0; break;
                case SeekOrigin.Current: start = _position; break;
                case SeekOrigin.End: start = _length; break;
                default: throw new ArgumentOutOfRangeException(nameof(origin));
            }
            long target = checked(start + offset);
            if (target < 0) throw new IOException("Cannot seek before the start of the disk.");
            return _position = target;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || count > buffer.Length - offset) throw new ArgumentOutOfRangeException(nameof(count));
            if (!_file.CanRead) throw new ObjectDisposedException(nameof(Qcow2ImageStream));
            int total = (int)Math.Min(count, Math.Max(0, _length - _position));
            for (int done = 0; done < total;)
            {
                long sector = _position >> _clusterBits;
                int within = (int)(_position & (_clusterSize - 1));
                int length = Math.Min(total - done, _clusterSize - within);
                ulong entry = ClusterEntry(sector);
                if ((entry & Compressed) != 0)
                {
                    DecodeCluster(entry);
                    Buffer.BlockCopy(_decoded, within, buffer, offset + done, length);
                }
                else
                {
                    long host = (long)(entry & OffsetMask);
                    if (host == 0 || (entry & 1) != 0) Array.Clear(buffer, offset + done, length);
                    else
                    {
                        CheckClusterAlignment(host);
                        ReadHost(host + within, buffer, offset + done, length);
                    }
                }
                _position += length;
                done += length;
            }
            return total;
        }

        private ulong ClusterEntry(long cluster)
        {
            long offset = (long)(BE.U64(_l1, checked((int)(cluster / _entriesPerCluster) * 8)) & OffsetMask);
            if (offset == 0) return 0;
            if (offset != _l2Offset)
            {
                CheckClusterAlignment(offset);
                ReadHost(offset, _l2, 0, _l2.Length);
                _l2Offset = offset;
            }
            return BE.U64(_l2, (int)(cluster % _entriesPerCluster) * 8);
        }

        private void CheckClusterAlignment(long offset)
        {
            if (offset < _clusterSize || offset % _clusterSize != 0)
                throw new InvalidDataException("QCOW2 cluster offset is invalid.");
        }

        private void DecodeCluster(ulong descriptor)
        {
            if (_decoded != null && descriptor == _compressedDescriptor) return;
            int shift = 62 - (_clusterBits - 8);
            long offset = (long)(descriptor & ((1UL << shift) - 1));
            int sectors = (int)((descriptor & (Compressed - 1)) >> shift) + 1;
            int length = sectors * 512 - (int)(offset & 511);
            var source = new byte[length];
            ReadHost(offset, source, 0, source.Length);
            var decoded = new byte[_clusterSize];
            using (var inflate = new DeflateStream(new MemoryStream(source), CompressionMode.Decompress))
            {
                ReadFully(inflate, decoded, 0, decoded.Length);
                if (inflate.ReadByte() != -1) throw new InvalidDataException("A QCOW2 cluster expands beyond its declared size.");
            }
            _compressedDescriptor = descriptor;
            _decoded = decoded;
        }

        private void ReadHost(long position, byte[] bytes, int offset, int count)
        {
            if (position < 0 || position > _file.Length - count)
                throw new InvalidDataException("QCOW2 data extends beyond the image file.");
            _file.Position = position;
            ReadFully(_file, bytes, offset, count);
        }

        private static void ReadFully(Stream stream, byte[] bytes, int offset, int count)
        {
            while (count > 0)
            {
                int read = stream.Read(bytes, offset, count);
                if (read == 0) throw new InvalidDataException("The QCOW2 data ended early.");
                offset += read;
                count -= read;
            }
        }

        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _file.Dispose();
            base.Dispose(disposing);
        }
    }
}
