using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace X360GameHack.Core.Formats
{
    public sealed partial class FatxVolume
    {
        private const long Xbox360UsbData = 0x20000000;

        internal static FatxVolume OpenXbox360Usb(string directory)
        {
            var segments = Directory.EnumerateFiles(directory)
                .Select(path => (Path: path, Index: UsbSegmentIndex(Path.GetFileName(path))))
                .Where(file => file.Index >= 0)
                .OrderBy(file => file.Index)
                .ToList();
            if (segments.Count < 2 || segments.Where((file, index) => file.Index != index).Any())
                throw new InvalidDataException("Choose the complete Xbox360 folder with its numbered Data files.");

            var stream = new Xbox360UsbStream(segments.Select(file => file.Path));
            try
            {
                // The legacy USB layout puts its XTAF content partition at this byte offset across the numbered files.
                // Reference: Velocity, XboxInternals/Fatx/FatxConstants.h and FatxDrive.cpp.
                long size = stream.Length - Xbox360UsbData;
                if (size <= 0x2000) throw new InvalidDataException("The Xbox 360 USB content partition is incomplete.");
                stream.Position = Xbox360UsbData;
                var magic = new byte[4];
                if (ReadFull(stream, magic, 0, magic.Length) != magic.Length || Encoding.ASCII.GetString(magic) != "XTAF")
                    throw new InvalidDataException("The numbered USB files do not contain an Xbox 360 XTAF content partition.");
                var volume = new FatxVolume(stream, true, "Xbox 360 USB content", Xbox360UsbData, size, true);
                if (!volume.InitValidated(new[] { size }))
                    throw new InvalidDataException("The Xbox 360 USB content partition has an invalid file system.");
                return volume;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        private static int UsbSegmentIndex(string name)
        {
            if (name.Length != 8 || !name.StartsWith("Data", StringComparison.OrdinalIgnoreCase)) return -1;
            return int.TryParse(name.Substring(4), NumberStyles.None, CultureInfo.InvariantCulture, out int index) ? index : -1;
        }

        private sealed class Xbox360UsbStream : Stream
        {
            private readonly List<FileStream> _files = new List<FileStream>();
            private readonly List<long> _starts = new List<long>();
            private readonly long _length;
            private long _position;
            private bool _disposed;

            public Xbox360UsbStream(IEnumerable<string> paths)
            {
                try
                {
                    foreach (string path in paths)
                    {
                        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        _files.Add(file);
                        if (file.Length == 0) throw new InvalidDataException(Path.GetFileName(path) + " is empty.");
                        _starts.Add(_length);
                        _length = checked(_length + file.Length);
                    }
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            public override bool CanRead => !_disposed;
            public override bool CanSeek => !_disposed;
            public override bool CanWrite => false;
            public override long Length => _length;
            public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(Xbox360UsbStream));
                if (buffer == null) throw new ArgumentNullException(nameof(buffer));
                if (offset < 0 || count < 0 || count > buffer.Length - offset) throw new ArgumentOutOfRangeException();
                int total = 0;
                while (count > 0 && _position < _length)
                {
                    int index = _starts.BinarySearch(_position);
                    if (index < 0) index = ~index - 1;
                    var file = _files[index];
                    file.Position = _position - _starts[index];
                    int read = file.Read(buffer, offset, (int)Math.Min(count, file.Length - file.Position));
                    if (read == 0) throw new EndOfStreamException("A numbered Xbox 360 USB file ended early.");
                    _position += read;
                    offset += read;
                    count -= read;
                    total += read;
                }
                return total;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(Xbox360UsbStream));
                long target;
                switch (origin)
                {
                    case SeekOrigin.Begin: target = offset; break;
                    case SeekOrigin.Current: target = checked(_position + offset); break;
                    case SeekOrigin.End: target = checked(_length + offset); break;
                    default: throw new ArgumentOutOfRangeException(nameof(origin));
                }
                if (target < 0) throw new IOException("Cannot seek before the first Xbox 360 USB file.");
                return _position = target;
            }

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_disposed) foreach (var file in _files) file.Dispose();
                _disposed = true;
                base.Dispose(disposing);
            }
        }
    }
}
