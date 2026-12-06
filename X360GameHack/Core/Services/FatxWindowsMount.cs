using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Fsp;
using X360GameHack.Core.Formats;
using MountFileInfo = Fsp.Interop.FileInfo;
using MountVolumeInfo = Fsp.Interop.VolumeInfo;

namespace X360GameHack.Core.Services
{
    /// <summary>One Windows drive letter backed by an open Drive Explorer session.</summary>
    internal sealed class FatxWindowsMount : IDisposable
    {
        private FileSystemHost _host;
        public string Root { get; }

        private FatxWindowsMount(FileSystemHost host, string root)
        {
            _host = host;
            Root = root;
        }

        public static FatxWindowsMount Start(IReadOnlyList<FatxVolume> volumes)
        {
            if (volumes.Count == 0) throw new ArgumentException(nameof(volumes));
            FileSystemHost host = null;
            try
            {
                host = new FileSystemHost(new FatxMountFileSystem(volumes))
                {
                    SectorSize = 512,
                    SectorsPerAllocationUnit = 8,
                    MaxComponentLength = 255,
                    CasePreservedNames = true,
                    PersistentAcls = true,
                    FileSystemName = "FATX",
                    FileInfoTimeout = 1000
                };
                int status = host.Mount(null);
                if (status < 0)
                    throw new IOException(UiLanguage.Format("Windows could not mount the Xbox drive (0x{0:X8}).", status));

                string letter = host.MountPoint();
                if (letter == null || letter.Length != 2 || letter[1] != ':' || letter[0] < 'A' || letter[0] > 'Z')
                    throw new IOException(UiLanguage.Text("Windows did not assign a drive letter."));
                var mount = new FatxWindowsMount(host, letter + "\\");
                host = null;
                return mount;
            }
            catch (Exception ex) when (MissingRuntime(ex))
            {
                throw new InvalidOperationException(UiLanguage.Text(
                    "Install WinFsp 2026 (2.2) from winfsp.dev, then reopen X360GameHack to mount Xbox drives."), ex);
            }
            finally { host?.Dispose(); }
        }

        private static bool MissingRuntime(Exception ex)
        {
            for (; ex != null; ex = ex.InnerException)
                if (ex is DllNotFoundException || ex is EntryPointNotFoundException ||
                    ex is FileNotFoundException || ex is BadImageFormatException || ex is TypeLoadException)
                    return true;
            return false;
        }

        public void Dispose()
        {
            var host = _host;
            _host = null;
            host?.Dispose();
        }
    }

    /// <summary>Exposes the existing FATX reader through the WinFsp read-only file operations.</summary>
    internal sealed class FatxMountFileSystem : FileSystemBase
    {
        private const uint DirectoryOnly = 0x00000001, FileOnly = 0x00000040, DeleteOnClose = 0x00001000;
        private const uint WriteAccess = 0x500D0156; // write data, append, EA, attributes, delete, DACL, owner and generic write/all
        private const int MaxDepth = 65; // FATX reader limit plus the virtual partition directory
        private readonly Node _root;
        private readonly List<Node> _partitions;
        private readonly ulong _capacity;
        private readonly byte[] _security;

        public FatxMountFileSystem(IReadOnlyList<FatxVolume> volumes)
        {
            using (var user = WindowsIdentity.GetCurrent())
            {
                string sid = user.User.Value;
                var descriptor = new RawSecurityDescriptor($"O:{sid}G:{sid}D:P(A;;GRGX;;;{sid})(A;;GRGX;;;SY)");
                _security = new byte[descriptor.BinaryLength];
                descriptor.GetBinaryForm(_security, 0);
            }
            _capacity = (ulong)volumes.Sum(v => v.Length);
            _root = new Node(volumes.Count == 1 ? volumes[0] : null, null, "", null);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _partitions = volumes.Select(v => new Node(v, null, UniqueName(v.Name, names), _root)).ToList();
        }

        private sealed class Node
        {
            public readonly FatxVolume Volume;
            public readonly FatxEntry Entry;
            public readonly string Name;
            public readonly Node Parent;
            public bool IsDirectory => Entry == null || Entry.IsDirectory;
            public string FullName => Parent == null ? "" : Parent.FullName + "\\" + Name;

            public Node(FatxVolume volume, FatxEntry entry, string name, Node parent)
            {
                Volume = volume;
                Entry = entry;
                Name = name;
                Parent = parent;
            }
        }

        private static string UniqueName(string source, HashSet<string> names)
        {
            string candidate = PathSafety.SafeName(source);
            if (names.Add(candidate)) return candidate;

            string stem = Path.GetFileNameWithoutExtension(candidate);
            string extension = Path.GetExtension(candidate);
            for (int i = 2; ; i++)
            {
                string numbered = stem + " (" + i + ")" + extension;
                if (names.Add(numbered)) return numbered;
            }
        }

        private IEnumerable<Node> Children(Node node)
        {
            if (node.Volume == null) return _partitions;
            uint cluster = node.Entry?.FirstCluster ?? node.Volume.RootCluster;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return node.Volume.ListDirectory(cluster)
                .Select(e => new Node(node.Volume, e, UniqueName(e.Name, names), node));
        }

        private int Lookup(string path, out Node node)
        {
            node = _root;
            string[] components = path.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (components.Length > MaxDepth) return STATUS_OBJECT_PATH_NOT_FOUND;
            for (int i = 0; i < components.Length; i++)
            {
                if (!node.IsDirectory) return STATUS_NOT_A_DIRECTORY;
                string name = components[i];
                node = Children(node).FirstOrDefault(child => string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase));
                if (node == null)
                    return i == components.Length - 1 ? STATUS_OBJECT_NAME_NOT_FOUND : STATUS_OBJECT_PATH_NOT_FOUND;
            }
            return STATUS_SUCCESS;
        }

        private static MountFileInfo Info(Node node)
        {
            const ulong allocation = 4096;
            ulong size = node.IsDirectory ? 0 : node.Entry.Size;
            var modified = node.Entry?.Modified ?? DateTime.MinValue;
            ulong time = modified == DateTime.MinValue ? 0 : (ulong)modified.ToFileTime();
            return new MountFileInfo
            {
                FileAttributes = (uint)(FileAttributes.ReadOnly | (node.IsDirectory ? FileAttributes.Directory : FileAttributes.Archive)),
                FileSize = size,
                AllocationSize = (size + allocation - 1) / allocation * allocation,
                CreationTime = time,
                LastAccessTime = time,
                LastWriteTime = time,
                ChangeTime = time
            };
        }

        public override int GetVolumeInfo(out MountVolumeInfo volumeInfo)
        {
            volumeInfo = new MountVolumeInfo { TotalSize = _capacity };
            volumeInfo.SetVolumeLabel("Xbox Drive");
            return STATUS_SUCCESS;
        }

        public override int GetSecurityByName(string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
        {
            fileAttributes = 0;
            int status = Lookup(fileName, out var node);
            if (status < 0) return status;
            fileAttributes = Info(node).FileAttributes;
            return GetSecurity(node, null, ref securityDescriptor);
        }

        public override int GetSecurity(object fileNode, object fileDesc, ref byte[] securityDescriptor)
        {
            if (securityDescriptor != null) securityDescriptor = _security;
            return STATUS_SUCCESS;
        }

        public override int Open(string fileName, uint createOptions, uint grantedAccess,
            out object fileNode, out object fileDesc, out MountFileInfo fileInfo, out string normalizedName)
        {
            fileNode = fileDesc = null;
            fileInfo = default;
            normalizedName = null;
            if ((grantedAccess & WriteAccess) != 0 || (createOptions & DeleteOnClose) != 0)
                return STATUS_MEDIA_WRITE_PROTECTED;
            int status = Lookup(fileName, out var node);
            if (status < 0) return status;
            if ((createOptions & DirectoryOnly) != 0 && !node.IsDirectory) return STATUS_NOT_A_DIRECTORY;
            if ((createOptions & FileOnly) != 0 && node.IsDirectory) return STATUS_FILE_IS_A_DIRECTORY;
            fileNode = node;
            if (!node.IsDirectory) fileDesc = node.Volume.OpenRead(node.Entry);
            fileInfo = Info(node);
            normalizedName = node.Parent == null ? "\\" : node.FullName;
            return STATUS_SUCCESS;
        }

        public override void Close(object fileNode, object fileDesc) => (fileDesc as Stream)?.Dispose();

        public override int GetFileInfo(object fileNode, object fileDesc, out MountFileInfo fileInfo)
        {
            fileInfo = Info((Node)fileNode);
            return STATUS_SUCCESS;
        }

        public override int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
        {
            bytesTransferred = 0;
            if (!(fileDesc is Stream stream)) return STATUS_FILE_IS_A_DIRECTORY;
            if (length == 0) return STATUS_SUCCESS;
            if (offset >= (ulong)stream.Length) return STATUS_END_OF_FILE;
            ulong available = Math.Min(length, (ulong)stream.Length - offset);
            if (available > int.MaxValue) return STATUS_INVALID_PARAMETER;
            int requested = (int)available;

            byte[] chunk = ArrayPool<byte>.Shared.Rent(Math.Min(requested, 128 * 1024));
            try
            {
                lock (stream)
                {
                    stream.Position = (long)offset;
                    int transferred = 0;
                    while (transferred < requested)
                    {
                        int read = stream.Read(chunk, 0, Math.Min(chunk.Length, requested - transferred));
                        if (read == 0) break;
                        Marshal.Copy(chunk, 0, IntPtr.Add(buffer, transferred), read);
                        transferred += read;
                    }
                    bytesTransferred = (uint)transferred;
                }
                return STATUS_SUCCESS;
            }
            finally { ArrayPool<byte>.Shared.Return(chunk); }
        }

        public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern, string marker,
            ref object context, out string fileName, out MountFileInfo fileInfo)
        {
            if (context == null)
            {
                var node = (Node)fileNode;
                IEnumerable<(string Name, Node Node)> entries = Children(node).Select(child => (child.Name, child));
                if (node.Parent != null)
                    entries = entries.Concat(new[] { (".", node), ("..", node.Parent) });
                var comparer = StringComparer.OrdinalIgnoreCase;
                context = entries.OrderBy(e => e.Name, comparer)
                    .Where(e => marker == null || comparer.Compare(e.Name, marker) > 0).GetEnumerator();
            }
            var next = (IEnumerator<(string Name, Node Node)>)context;
            if (!next.MoveNext())
            {
                fileName = null;
                fileInfo = default;
                next.Dispose();
                return false;
            }
            fileName = next.Current.Name;
            fileInfo = Info(next.Current.Node);
            return true;
        }

        public override int Create(string fileName, uint createOptions, uint grantedAccess, uint fileAttributes,
            byte[] securityDescriptor, ulong allocationSize, out object fileNode, out object fileDesc,
            out MountFileInfo fileInfo, out string normalizedName)
        {
            fileNode = fileDesc = null;
            fileInfo = default;
            normalizedName = null;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override int CanDelete(object fileNode, object fileDesc, string fileName) => STATUS_MEDIA_WRITE_PROTECTED;

        public override int ExceptionHandler(Exception ex) => ex is IOException ? STATUS_IO_DEVICE_ERROR :
            ex is UnauthorizedAccessException ? STATUS_ACCESS_DENIED : base.ExceptionHandler(ex);
    }
}
