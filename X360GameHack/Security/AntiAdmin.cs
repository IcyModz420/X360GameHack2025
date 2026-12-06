using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace X360GameHack.Security
{
    internal static class AntiAdmin
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr GetModuleHandleW(string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport("kernel32.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern IntPtr wine_get_dos_file_name([MarshalAs(UnmanagedType.LPStr)] string path);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetProcessHeap();

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool HeapFree(IntPtr heap, uint flags, IntPtr memory);

        /// <summary>True when running inside Wine on Linux/macOS.</summary>
        public static bool IsWine()
        {
            try
            {
                IntPtr ntdll = GetModuleHandleW("ntdll.dll");
                return ntdll != IntPtr.Zero && GetProcAddress(ntdll, "wine_get_version") != IntPtr.Zero;
            }
            catch { return false; }
        }

        /// <summary>
        /// Evaluates the current process's host privileges.
        /// </summary>
        public static bool IsRunningAsAdmin()
        {
            if (IsWine())
                return !IsUnprivilegedLinuxProcess();

            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch (Exception)
            {         
                return false;
            }
        }

        private static bool IsUnprivilegedLinuxProcess()
        {
            IntPtr path = IntPtr.Zero;
            try
            {
                // Wine can report Administrator membership for an ordinary Linux user.
                path = wine_get_dos_file_name("/proc/self/status");
                if (path == IntPtr.Zero) return false;
                using (var status = File.OpenText(Marshal.PtrToStringUni(path)))
                {
                    bool foundUsers = false, foundPermitted = false, foundEffective = false;
                    string line;
                    while ((line = status.ReadLine()) != null)
                    {
                        if (line.StartsWith("Uid:\t", StringComparison.Ordinal))
                        {
                            string[] ids = line.Substring(5).Split('\t');
                            if (ids.Length != 4) return false;
                            foreach (string id in ids)
                                if (!uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out uint uid) || uid == 0)
                                    return false;
                            foundUsers = true;
                        }
                        else if (line.StartsWith("CapPrm:\t", StringComparison.Ordinal))
                            foundPermitted = HasZeroCapabilities(line);
                        else if (line.StartsWith("CapEff:\t", StringComparison.Ordinal))
                            foundEffective = HasZeroCapabilities(line);
                    }
                    return foundUsers && foundPermitted && foundEffective;
                }
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            finally
            {
                if (path != IntPtr.Zero) HeapFree(GetProcessHeap(), 0, path);
            }
        }

        private static bool HasZeroCapabilities(string line) =>
            ulong.TryParse(line.Substring(8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong capabilities) && capabilities == 0;
    }
}
