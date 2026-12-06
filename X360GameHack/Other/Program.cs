using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using X360GameHack.Core.Services;
using X360GameHack.Other;
using X360GameHack.Security;
using X360GameHack.UI;

namespace X360GameHack
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            string[] args = Environment.GetCommandLineArgs();
            bool updating = args.Length > 1 && args[1] == "--apply-update";
            bool cli = args.Length > 1 && string.Equals(args[1], "cli", StringComparison.OrdinalIgnoreCase);
            bool mcp = args.Length > 1 && string.Equals(args[1], "mcp", StringComparison.OrdinalIgnoreCase);
            bool interactive = !updating && !cli && !mcp;

            try
            {
                // Tools launched by the main application would inherit its privileges.
                if (AntiAdmin.IsRunningAsAdmin())
                {
                    // "Run as administrator" or an elevated shortcut: start again through Explorer, which uses the
                    // signed-in user's standard rights. A marker stops a loop where Explorer itself is elevated (UAC off).
                    if (interactive && RelaunchUnelevated()) return;
                    StartupFailure("X360GameHack runs with standard user rights only, and Windows started it as administrator.\n\n" +
                        "Untick \"Run this program as an administrator\" in the shortcut's Compatibility settings and open it normally. " +
                        "If User Account Control is turned off on this PC, turn it back on (Control Panel > User Accounts > Change User Account Control settings) and restart.", null, interactive);
                    Environment.ExitCode = 5;
                    return;
                }
                try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "X360GameHack", "relaunch-unelevated.marker")); } catch (Exception) { }
                Run(args, updating, cli, mcp);
            }
            catch (Exception ex)
            {
                StartupFailure(ex.Message, ex, interactive);
                Environment.ExitCode = 1;
            }
        }

        // Enter the application's dependency-loading code inside Main's error handler.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Run(string[] args, bool updating, bool cli, bool mcp)
        {
            // the update helper (a copy of this program in the user's Updates folder): applies a checked download
            if (updating)
            {
                var rest = new string[args.Length - 1];
                Array.Copy(args, 1, rest, 0, rest.Length);
                AppUpdater.ShowMessage = UI.UpdateMessage.Show;           // its messages in the saved theme too
                Environment.Exit(AppUpdater.RunApply(rest));
            }
            // "X360GameHack.exe cli <command> ...": one JSON answer on standard output
            if (cli)
            {
                var rest = new string[args.Length - 2];
                Array.Copy(args, 2, rest, 0, rest.Length);
                Environment.Exit(RunCli(rest));
            }
            // "X360GameHack.exe mcp": the same commands as a Model Context Protocol server on standard input / output
            if (mcp)
            {
                var utf8 = new System.Text.UTF8Encoding(false);
                using (var stdin = new System.IO.StreamReader(Console.OpenStandardInput(), utf8))
                using (var stdout = new System.IO.StreamWriter(Console.OpenStandardOutput(), utf8))
                    Environment.Exit(AgentCli.Serve(stdin, stdout));
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Report(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Report(e.ExceptionObject as Exception);

            AppSettings.Load();
            new MultiExecutionFix().CheckForMultiExecution();
            Application.Run(new Shell());
        }

        private static bool RelaunchUnelevated()
        {
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "X360GameHack");
                string marker = Path.Combine(folder, "relaunch-unelevated.marker");
                if (File.Exists(marker) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(marker)).TotalSeconds < 30)
                {
                    File.Delete(marker);
                    return false;       // already tried: Explorer gave us an elevated copy again
                }
                Directory.CreateDirectory(folder);
                File.WriteAllText(marker, DateTime.UtcNow.ToString("O"));
                string exe = System.Reflection.Assembly.GetEntryAssembly().Location;
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                if (!File.Exists(explorer)) return false;
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer, "\"" + exe + "\"") { UseShellExecute = false });
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void StartupFailure(string reason, Exception exception, bool interactive)
        {
            string record = DateTimeOffset.Now.ToString("O") + Environment.NewLine + (exception?.ToString() ?? reason) + Environment.NewLine;
            foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Path.GetTempPath() })
            {
                if (string.IsNullOrEmpty(root)) continue;
                string log = Path.Combine(root, "X360GameHack", "startup-error.log");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(log));
                    File.AppendAllText(log, record);
                    reason += "\n\nStartup log: " + log;
                    break;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (interactive)
                MessageBox.Show(reason, "X360GameHack could not start", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else
                Console.Error.WriteLine(reason);
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int processId);

        private static int RunCli(string[] args)
        {
            // a windowed program has no console of its own: when the output is not captured, borrow the caller's
            bool captured;
            try { captured = Console.IsOutputRedirected; } catch { captured = false; }
            if (!captured) { try { AttachConsole(-1); } catch { } }
            using (var stdout = new System.IO.StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)))
                return AgentCli.Run(args, stdout);
        }

        private static void Report(Exception ex)
        {
            if (ex == null) return;
            while ((ex is System.Reflection.TargetInvocationException || ex is AggregateException) && ex.InnerException != null)
                ex = ex.InnerException;
            Log.Write(LogLevel.Error, "Unexpected error: " + ex);
            try { Dlg.Error("Unexpected error", ex.Message + "\n\nThe details were written to the activity log."); }
            catch { MessageBox.Show(ex.ToString(), "X360GameHack"); }
        }
    }
}
