using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using X360GameHack.Core.Services;

namespace X360GameHack.Core.Formats
{
    internal sealed class NandKernel
    {
        private const int StageHeaderSize = 0x30;
        private const int HypervisorSize = 0x40000;
        private const int MaximumImageSize = 32 * 1024 * 1024;
        private const int FrameSize = 0x8000;
        private const int WindowBits = 17;

        public int Build { get; }
        public byte[] Hypervisor { get; }
        public byte[] Kernel { get; }

        private NandKernel(int build, byte[] image)
        {
            Build = build;
            Hypervisor = new byte[HypervisorSize];
            Kernel = new byte[image.Length - HypervisorSize];
            Buffer.BlockCopy(image, 0, Hypervisor, 0, Hypervisor.Length);
            Buffer.BlockCopy(image, Hypervisor.Length, Kernel, 0, Kernel.Length);
        }

        public static NandKernel ReadBase(IReadOnlyList<NandDecryptedStage> chain)
        {
            var (build, image) = DecodeBase(chain);
            return new NandKernel(build, image);
        }

        public static NandKernel ReadPatched(NandImage nand, IReadOnlyList<NandDecryptedStage> chain, int slot)
        {
            byte[] patch = nand.ReadKernelPatch(chain, slot, out var stage);
            var (_, image) = DecodeBase(chain);
            byte[] updated = ApplyPatch(image, patch, (int)stage.Size);
            ValidateKernel(updated);
            return new NandKernel(stage.Build, updated);
        }

        private static (int Build, byte[] Image) DecodeBase(IReadOnlyList<NandDecryptedStage> chain)
        {
            var stage = chain.FirstOrDefault(s => s.Stage.Magic == "CE" || s.Stage.Magic == "SE");
            if (stage == null)
                throw Invalid("This dump does not contain a readable CE or SE base stage.");

            var parent = chain.FirstOrDefault(s => s.Stage.Magic == "CD" || s.Stage.Magic == "SD");
            if (parent?.LooksRight == false || stage.Data.Length < StageHeaderSize || Read32(stage.Data, 0x2C) != 0)
                throw Invalid("The base stage could not be decrypted. If this dump uses a CPU key, unlock it on the Keyvault tab.");

            byte[] data = stage.Data;
            uint stageSize = stage.Stage.Size;
            uint outputSize = Read32(data, 0x28);
            if (stageSize < StageHeaderSize || stageSize > data.Length ||
                outputSize <= HypervisorSize || outputSize > MaximumImageSize)
                throw Invalid("The base stage has invalid size fields.");

            using (var packed = new MemoryStream())
            {
                int offset = StageHeaderSize;
                int remaining = (int)outputSize;
                while (remaining > 0)
                {
                    if (stageSize - offset < 4)
                        throw Invalid("The base stage has a truncated LZX frame header.");
                    int compressed = Read16(data, offset);
                    int expanded = Read16(data, offset + 2);
                    offset += 4;
                    if (expanded != Math.Min(FrameSize, remaining) || compressed == 0 || compressed > stageSize - offset)
                        throw Invalid("The base stage has an invalid LZX frame.");
                    packed.Write(data, offset, compressed);
                    offset += compressed;
                    remaining -= expanded;
                }
                byte[] image;
                try { image = LzxDecoder.Decompress(packed.ToArray(), (int)outputSize, WindowBits); }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException(UiLanguage.Text("The base stage LZX data is invalid."), ex);
                }
                ValidateKernel(image);
                return (stage.Stage.Build, image);
            }
        }

        private static byte[] ApplyPatch(byte[] image, byte[] patch, int end)
        {
            const int headerSize = 0x50, recordSize = 12, hashSize = 20;
            uint inputSize = Read32(patch, 0x20), targetSize = Read32(patch, 0x38);
            if (inputSize != image.Length || targetSize <= HypervisorSize || targetSize > MaximumImageSize)
                throw Invalid("The dashboard update does not match the base kernel.");

            int targetLength = (int)targetSize;
            using (var sha = SHA1.Create())
            {
                if (!sha.ComputeHash(image).SequenceEqual(patch.Skip(0x24).Take(hashSize)))
                    throw Invalid("The dashboard update does not match the base kernel.");

                // Keep the original tail available as reference data if an update shrinks the image.
                var updated = new byte[Math.Max(image.Length, targetLength)];
                Buffer.BlockCopy(image, 0, updated, 0, image.Length);
                for (int at = headerSize; at < end;)
                {
                    if (end - at < recordSize)
                        throw Invalid("The dashboard update contains a truncated patch record.");
                    uint oldPosition = Read32(patch, at), newPosition = Read32(patch, at + 4);
                    int length = Read16(patch, at + 8), compressed = Read16(patch, at + 10);
                    at += recordSize;
                    if (length == 0 && compressed == 0 && oldPosition == 0 && newPosition == 0) break;

                    if (length == 0 || newPosition + (long)length > targetLength ||
                        compressed != 0 && oldPosition + (long)length > updated.Length)
                        throw Invalid("The dashboard update contains an out-of-bounds patch record.");

                    int destination = (int)newPosition;
                    if (compressed == 0) Array.Clear(updated, destination, length);
                    else if (compressed == 1) Buffer.BlockCopy(updated, (int)oldPosition, updated, destination, length);
                    else
                    {
                        if (compressed > end - at)
                            throw Invalid("The dashboard update contains a truncated patch record.");
                        var packed = new byte[compressed];
                        Buffer.BlockCopy(patch, at, packed, 0, compressed);
                        byte[] decoded;
                        try { decoded = LzxDecoder.DecompressWithReference(packed, updated, (int)oldPosition, length); }
                        catch (InvalidDataException ex)
                        {
                            throw new InvalidDataException(UiLanguage.Text("The dashboard update contains invalid LZX data."), ex);
                        }
                        Buffer.BlockCopy(decoded, 0, updated, destination, length);
                        at += compressed;
                    }
                }
                if (!sha.ComputeHash(updated, 0, targetLength).SequenceEqual(patch.Skip(0x3C).Take(hashSize)))
                    throw Invalid("The reconstructed dashboard image failed its SHA-1 check.");
                if (updated.Length != targetLength) Array.Resize(ref updated, targetLength);
                return updated;
            }
        }

        private static void ValidateKernel(byte[] image)
        {
            const int dosHeaderSize = 0x40;
            const int peHeaderSize = 24;
            int size = image.Length - HypervisorSize;
            if (size >= dosHeaderSize && image[HypervisorSize] == 'M' && image[HypervisorSize + 1] == 'Z')
            {
                int field = HypervisorSize + 0x3C;
                uint offset = (uint)(image[field] | image[field + 1] << 8 | image[field + 2] << 16 | image[field + 3] << 24);
                if (offset >= dosHeaderSize && offset <= size - peHeaderSize)
                {
                    int pe = HypervisorSize + (int)offset;
                    if (Read32(image, pe) == 0x50450000 && Read16(image, pe + 4) == 0xF201)
                        return;
                }
            }
            throw Invalid("The decompressed image does not contain an Xbox 360 kernel executable.");
        }

        public void Save(string folder)
        {
            string destination = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (File.Exists(destination) || Directory.Exists(destination))
                throw new IOException(UiLanguage.Text("The destination already exists. Choose a new folder."));

            string parent = Path.GetDirectoryName(destination);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                throw new DirectoryNotFoundException(UiLanguage.Text("Choose an existing parent folder."));

            string staging = Path.Combine(parent, ".nand-kernel-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                File.WriteAllBytes(Path.Combine(staging, "xboxkrnl.exe"), Kernel);
                File.WriteAllBytes(Path.Combine(staging, "hypervisor.bin"), Hypervisor);
                Directory.Move(staging, destination);
            }
            finally
            {
                // Delete only the two files we created if the export did not commit.
                if (Directory.Exists(staging))
                {
                    File.Delete(Path.Combine(staging, "xboxkrnl.exe"));
                    File.Delete(Path.Combine(staging, "hypervisor.bin"));
                    Directory.Delete(staging);
                }
            }
        }

        private static InvalidDataException Invalid(string message) => new InvalidDataException(UiLanguage.Text(message));
        private static int Read16(byte[] data, int offset) => data[offset] << 8 | data[offset + 1];
        private static uint Read32(byte[] data, int offset) => (uint)(Read16(data, offset) << 16 | Read16(data, offset + 2));
    }
}
