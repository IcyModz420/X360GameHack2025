using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using X360GameHack.Core.Formats;
using X360GameHack.Core.Net;
using X360GameHack.Core.Services;

namespace X360GameHack.UI
{
    /// <summary>
    /// Playing an original Xbox game in xemu: xemu boots disc images in XISO form only (xemu.app/docs/disc-images), so a
    /// game's folder - copied off an original Xbox drive, or already on this PC - gets its XISO beside it (Black -> Black.iso),
    /// made again only when the folder changed, and xemu is started with -dvd_path (xemu.app/docs/cli).
    /// </summary>
    public static class XemuPlay
    {
        private const string IsoCacheMarker = "X360GameHack xemu ISO cache";
        private static readonly object IsoBuildGate = new object();

        /// <summary>Where original Xbox games copied off a drive go: Documents\X360GameHack\Original Xbox Games, unless set.</summary>
        public static string GamesDir
        {
            get
            {
                string set = AppSettings.Current.XemuGamesDir;
                if (!string.IsNullOrWhiteSpace(set)) return set.Trim();
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "X360GameHack", "Original Xbox Games");
            }
        }

        /// <summary>xemu.exe to run: the one chosen in Settings or xemu Setup when that file exists, otherwise the bundled one.</summary>
        public static string Exe
        {
            get
            {
                string x = Tools.Xemu;
                return !string.IsNullOrWhiteSpace(x) && File.Exists(x.Trim()) ? x.Trim() : null;
            }
        }

        /// <summary>What a folder holds, file by file (path, size, time) - the image beside it is made again when this changes.</summary>
        internal static string Listing(string folder)
        {
            string root = Path.GetFullPath(folder).TrimEnd('\\');
            return string.Join("\n", Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(f => new FileInfo(f))
                .Select(f => f.FullName.Substring(root.Length + 1) + "|" + f.Length + "|" + f.LastWriteTimeUtc.Ticks)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Reuses a generated XISO when its recorded source listing still matches. A separate cache filename is
        /// used when the usual output name belongs to an existing disc image.
        /// </summary>
        public static string IsoFor(string folder, IProgress<TransferProgress> progress, CancellationToken ct)
        {
            string root = Path.GetFullPath(folder).TrimEnd('\\');
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException(UiLanguage.Format("The game folder could not be found at {0}.", root));
            if (!File.Exists(Path.Combine(root, "default.xbe")))
                throw new InvalidOperationException(UiLanguage.Format("{0} needs a default.xbe executable.", Path.GetFileName(root)));
            lock (IsoBuildGate)
            {
                ct.ThrowIfCancellationRequested();
                string listing = Listing(root);
                string stamp = IsoCacheMarker + "\n" + listing;
                string iso = root + ".iso";
                for (int suffix = 1; ; suffix++)
                {
                    string sidecar = iso + ".files";
                    string saved = File.Exists(sidecar) ? File.ReadAllText(sidecar) : null;
                    bool hasIso = File.Exists(iso);
                    if (hasIso && (saved == stamp || saved == listing)) return iso;

                    bool managed = saved?.StartsWith(IsoCacheMarker + "\n", StringComparison.Ordinal) == true;
                    if (managed || (!hasIso && saved == null && !Directory.Exists(iso) && !Directory.Exists(sidecar)))
                    {
                        BuildCachedIso(root, iso, stamp, managed, progress, ct);
                        return iso;
                    }
                    iso = root + (suffix == 1 ? ".xemu.iso" : ".xemu-" + suffix + ".iso");
                }
            }
        }

        internal static bool IsManagedIso(string iso)
        {
            var sidecar = iso + ".files";
            try
            {
                using (var file = new FileStream(sidecar, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file)) return reader.ReadLine() == IsoCacheMarker;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void BuildCachedIso(string root, string iso, string stamp, bool managed,
            IProgress<TransferProgress> progress, CancellationToken ct)
        {
            string tmp = iso + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string tmpStamp = tmp + ".files";
            string sidecar = iso + ".files";
            try
            {
                XisoBuilder.CreateFromFolder(root, tmp, false, progress, ct);
                File.WriteAllText(tmpStamp, stamp);
                ct.ThrowIfCancellationRequested();
                if (managed && File.Exists(iso)) File.Replace(tmp, iso, null);
                else File.Move(tmp, iso);
                if (managed && File.Exists(sidecar)) File.Replace(tmpStamp, sidecar, null);
                else File.Move(tmpStamp, sidecar);
                File.SetAttributes(sidecar, FileAttributes.Hidden);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
                if (File.Exists(tmpStamp)) File.Delete(tmpStamp);
            }
        }

        /// <summary>For automated UI tests only: receives the program and arguments instead of starting xemu. Null in normal use.</summary>
        internal static Action<string, string> TestStart;

        private static string ConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "X360GameHack", "xemu.toml");

        private static bool HasSavedSystemFiles(AppSettings settings) =>
            !string.IsNullOrEmpty(settings.XemuBootRom) || !string.IsNullOrEmpty(settings.XemuBios) || !string.IsNullOrEmpty(settings.XemuHardDisk);

        internal static AppSettings SystemFiles(AppSettings settings, string executable, string roamingConfig = null)
        {
            if (HasSavedSystemFiles(settings)) return settings;

            string config = NativeConfigPath(executable, out string workingDirectory, roamingConfig);
            if (!File.Exists(config)) return settings;

            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            string section = "";
            try
            {
                foreach (string line in File.ReadLines(config))
                {
                    string trimmed = line.TrimStart();
                    if (trimmed.StartsWith("[", StringComparison.Ordinal))
                        section = MiniToml.StripComment(trimmed).Trim();
                    else if (section == "[sys.files]" || section == "[input]")
                    {
                        int eq = trimmed.IndexOf('=');
                        if (eq > 0 && trimmed[0] != '#')
                            options[section + trimmed.Substring(0, eq).Trim()] = trimmed.Substring(eq + 1).TrimStart();
                    }
                }
            }
            catch (IOException) { return settings; }
            catch (UnauthorizedAccessException) { return settings; }

            string ResolvePath(string key)
            {
                if (!options.TryGetValue(key, out string token) || token.Length < 2) return "";
                string path;
                if (token[0] == '\'')
                {
                    int end = token.IndexOf('\'', 1);
                    path = end < 0 ? "" : token.Substring(1, end - 1);
                }
                else if (token[0] == '"') path = MiniToml.ParseScalarString(token);
                else return "";
                if (string.IsNullOrWhiteSpace(path)) return "";
                try
                {
                    if (Path.IsPathRooted(path)) return Path.GetFullPath(path);
                    return workingDirectory == null ? "" : Path.GetFullPath(Path.Combine(workingDirectory, path));
                }
                catch (ArgumentException) { return ""; }
                catch (NotSupportedException) { return ""; }
                catch (PathTooLongException) { return ""; }
            }

            return new AppSettings
            {
                XemuBootRom = ResolvePath("[sys.files]bootrom_path"),
                XemuBios = ResolvePath("[sys.files]flashrom_path"),
                XemuHardDisk = ResolvePath("[sys.files]hdd_path"),
                XemuEeprom = ResolvePath("[sys.files]eeprom_path"),
                XemuControllerMappings = ResolvePath("[input]gamecontrollerdb_path"),
                XemuAutoBindControllers = options.TryGetValue("[input]auto_bind", out string binding)
                    && bool.TryParse(MiniToml.StripComment(binding).Trim(), out bool autoBind) ? autoBind : settings.XemuAutoBindControllers
            };
        }

        private static string NativeConfigPath(string executable, out string workingDirectory, string roamingConfig = null)
        {
            workingDirectory = File.Exists(executable) ? Path.GetDirectoryName(Path.GetFullPath(executable)) : null;
            string portable = workingDirectory == null ? null : Path.Combine(workingDirectory, "xemu.toml");
            return File.Exists(portable) ? portable : roamingConfig ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "xemu", "xemu", "xemu.toml");
        }

        internal static void WriteConfiguration(AppSettings settings, string target = null, string executable = null)
        {
            var paths = new[] { settings.XemuBootRom, settings.XemuBios, settings.XemuHardDisk, settings.XemuEeprom };
            if (paths.Take(3).Any(p => !File.Exists(p)) || (!string.IsNullOrEmpty(paths[3]) && !File.Exists(paths[3])))
                throw new FileNotFoundException(UiLanguage.Text("Choose the MCPX boot ROM, BIOS and hard disk image. An EEPROM image is optional."));
            string mappings = settings.XemuControllerMappings;
            if (!string.IsNullOrEmpty(mappings) && !File.Exists(mappings))
                throw new FileNotFoundException(UiLanguage.Text("Choose an existing SDL game controller mapping file."));
            string QuotedPath(string value) => Newtonsoft.Json.JsonConvert.SerializeObject(string.IsNullOrEmpty(value) ? "" : Path.GetFullPath(value));
            target = target ?? ConfigPath;
            string source = File.Exists(target) ? target : executable == null ? null : NativeConfigPath(executable, out _);
            var lines = File.Exists(source) ? File.ReadAllLines(source).ToList() : new List<string>();
            SetOptions(lines, "sys.files", new Dictionary<string, string>
            {
                { "bootrom_path", QuotedPath(paths[0]) },
                { "flashrom_path", QuotedPath(paths[1]) },
                { "hdd_path", QuotedPath(paths[2]) },
                { "eeprom_path", QuotedPath(paths[3]) }
            });
            SetOptions(lines, "input", new Dictionary<string, string>
            {
                { "auto_bind", settings.XemuAutoBindControllers ? "true" : "false" },
                { "gamecontrollerdb_path", QuotedPath(mappings) }
            });
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            string tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(tmp, lines, new System.Text.UTF8Encoding(false));
                if (File.Exists(target)) File.Replace(tmp, target, null);
                else File.Move(tmp, target);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        private static void SetOptions(List<string> lines, string table, Dictionary<string, string> values)
        {
            string header = "[" + table + "]";
            int first = lines.FindIndex(s => MiniToml.StripComment(s).Trim().Equals(header, StringComparison.Ordinal));
            if (first < 0)
            {
                if (lines.Count > 0) lines.Add("");
                first = lines.Count;
                lines.Add(header);
            }
            int end = first + 1;
            while (end < lines.Count && !lines[end].TrimStart().StartsWith("[", StringComparison.Ordinal))
            {
                int eq = lines[end].IndexOf('=');
                if (eq >= 0 && values.ContainsKey(lines[end].Substring(0, eq).Trim())) lines.RemoveAt(end);
                else end++;
            }
            lines.InsertRange(first + 1, values.Select(kv => kv.Key + " = " + kv.Value));
        }

        /// <summary>Starts xemu with the disc image. Null when it started, else why not.</summary>
        public static string Start(string iso)
            => StartCore(iso, false);

        public static string StartDashboard() => StartCore(null, true);

        private static string StartCore(string iso, bool dashboard)
        {
            string xemu = Exe;
            if (xemu == null) return UiLanguage.Text("Set the path to xemu.exe on xemu > Setup.");
            if (!dashboard && !File.Exists(iso)) return UiLanguage.Format("The disc image could not be found at {0}.", iso);
            var settings = AppSettings.Current;
            var options = new List<string>();
            if (HasSavedSystemFiles(settings))
            {
                if (!File.Exists(settings.XemuBootRom) || !File.Exists(settings.XemuBios) || !File.Exists(settings.XemuHardDisk))
                    return UiLanguage.Text("xemu could not find its boot ROM, BIOS or hard disk image. Update the paths in xemu setup.");
                if (!File.Exists(ConfigPath))
                {
                    try { WriteConfiguration(settings, executable: xemu); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
                    { return ex.Message; }
                }
                options.Add("-config_path " + ToolRunner.Q(ConfigPath));
            }
            if (settings.XemuFullscreen) options.Add("-full-screen");
            if (settings.XemuSnapshot) options.Add("-snapshot");
            if (!dashboard) options.Add("-dvd_path " + ToolRunner.Q(iso));
            string args = string.Join(" ", options);
            if (TestStart != null) { TestStart(xemu, args); return null; }
            return Tools.Launch(xemu, args) ? null : UiLanguage.Text("xemu could not be started (see the log).");
        }
    }
}

namespace X360GameHack.UI.Pages
{
    public sealed class XemuPage : PageBase
    {
        public override string Title => "xemu";
        public override string Subtitle => "Play original Xbox games and manage xemu's system files and launch options.";
        public override string PageGlyph => Glyph.Game;

        private readonly System.Windows.Forms.ListView _games = ListStyle.Create((UiLanguage.Text("Game"), 300), (UiLanguage.Text("Location"), 460));
        private readonly XTextBox _exe = new XTextBox("xemu.exe");
        private readonly XTextBox _boot = new XTextBox(UiLanguage.Text("MCPX boot ROM"));
        private readonly XTextBox _bios = new XTextBox(UiLanguage.Text("Flash ROM or custom BIOS"));
        private readonly XTextBox _disk = new XTextBox(UiLanguage.Text("Xbox hard disk image"));
        private readonly XTextBox _eeprom = new XTextBox(UiLanguage.Text("Optional EEPROM image"));
        private readonly XTextBox _mappings = new XTextBox(UiLanguage.Text("Optional SDL mapping file"));
        private readonly XCheck _autoBind = new XCheck("Automatically connect controllers");
        private readonly XCheck _full = new XCheck("Start in full screen");
        private readonly XCheck _snapshot = new XCheck("Discard hard disk changes after exit");

        public XemuPage()
        {
            var settings = AppSettings.Current;
            var library = AddSection("Games", Glyph.Game);
            var games = AddCard("Game library", null, Glyph.Game, library);
            games.Add(_games);
            _games.Height = Theme.S(300);
            _games.DoubleClick += (s, e) => PlaySelected();
            Buttons(games, Btn("Play", Glyph.Play, PlaySelected, BtnKind.Primary), Btn("Refresh", Glyph.Refresh, RefreshGames),
                Btn("Choose games folder...", Glyph.FolderOpen, () =>
                {
                    var folder = PickFolder(UiLanguage.Text("Choose the xemu games folder"), XemuPlay.GamesDir);
                    if (folder == null) return;
                    settings.XemuGamesDir = folder;
                    AppSettings.Save();
                    RefreshGames();
                }));

            var content = AddSection("Saves", Glyph.Save);
            var disk = AddCard("Game saves", "Browse the saves stored on the configured Xbox disk.", Glyph.Save, content);
            Buttons(disk, Btn("Browse game saves...", Glyph.FolderOpen, () => BrowseDisk(true), BtnKind.Primary));
            var profiles = AddSection("Profiles", Glyph.Profile);
            var accounts = AddCard("Original Xbox profiles", "View the profiles stored on the configured Xbox disk.", Glyph.Profile, profiles);
            Buttons(accounts, Btn("Browse Xbox profiles...", Glyph.FolderOpen, () => BrowseDisk(false, true), BtnKind.Primary));
            var setup = AddSection("Setup", Glyph.Settings);
            var system = AddCard("System files", "Use your own MCPX boot ROM, BIOS and hard disk image.", Glyph.Hdd, setup);
            AppSettings loaded = XemuPlay.SystemFiles(settings, Tools.Xemu);
            void UseSystemFiles(AppSettings files)
            {
                _boot.Text = files.XemuBootRom;
                _bios.Text = files.XemuBios;
                _disk.Text = files.XemuHardDisk;
                _eeprom.Text = files.XemuEeprom;
                _mappings.Text = files.XemuControllerMappings;
                _autoBind.Checked = files.XemuAutoBindControllers;
                loaded = files;
            }
            void FileRow(string label, XTextBox field, string value)
            {
                field.Text = value ?? "";
                Field(system, label, field, Btn("Browse...", Glyph.FolderOpen, () =>
                {
                    string path = PickFile(UiLanguage.Format("Choose a file for {0}.", UiLanguage.Text(label)));
                    if (path == null) return;
                    field.Text = path;
                    if (field == _exe && _boot.Text == loaded.XemuBootRom && _bios.Text == loaded.XemuBios &&
                        _disk.Text == loaded.XemuHardDisk && _eeprom.Text == loaded.XemuEeprom &&
                        _mappings.Text == loaded.XemuControllerMappings && _autoBind.Checked == loaded.XemuAutoBindControllers)
                        UseSystemFiles(XemuPlay.SystemFiles(settings, path));
                }));
            }
            FileRow("xemu executable", _exe, Tools.Xemu);
            FileRow("MCPX boot ROM", _boot, loaded.XemuBootRom);
            FileRow("BIOS", _bios, loaded.XemuBios);
            FileRow("Hard disk image", _disk, loaded.XemuHardDisk);
            FileRow("EEPROM", _eeprom, loaded.XemuEeprom);
            FileRow("Controller mappings", _mappings, loaded.XemuControllerMappings);
            _full.Checked = settings.XemuFullscreen;
            _snapshot.Checked = settings.XemuSnapshot;
            _autoBind.Checked = loaded.XemuAutoBindControllers;
            system.Add(_full);
            system.Add(_snapshot);
            system.Add(_autoBind);
            Buttons(system, Btn("Save setup", Glyph.Save, SaveSetup, BtnKind.Primary),
                Btn("Start xemu", Glyph.Play, () => ShowLaunchResult(XemuPlay.StartDashboard())),
                Btn("Browse Xbox disk...", Glyph.Hdd, () => BrowseDisk(false),
                    tip: UiLanguage.Text("Open the configured FATX or standalone QCOW2 disk in Drive Explorer. QCOW2 opens read-only.")));
        }

        private void BrowseDisk(bool saves, bool profiles = false)
        {
            var settings = AppSettings.Current;
            string image = XemuPlay.SystemFiles(settings, Tools.Xemu).XemuHardDisk;
            if (FileSniffer.Detect(image) != WorkingFileKind.DriveImage)
            {
                Dlg.Info(UiLanguage.Text("Browse Xbox disk"), UiLanguage.Text("Choose a FATX or standalone QCOW2 disk image in xemu setup."));
                return;
            }
            var window = MainForm.Instance;
            window.Navigate(typeof(DriveExplorerPage));
            window.GetPage<DriveExplorerPage>().OpenImageFile(image, saves, profiles);
        }

        public override void OnActivated() => RefreshGames();

        private void SaveSetup()
        {
            string executable = string.IsNullOrWhiteSpace(_exe.Text) ? Tools.Xemu : _exe.Text.Trim();
            if (!File.Exists(executable)) { Dlg.Warn(UiLanguage.Text("xemu setup"), UiLanguage.Text("Choose xemu.exe.")); return; }
            if (_exe.Text != executable) _exe.Text = executable;
            var files = new AppSettings { XemuBootRom = _boot.Text.Trim(), XemuBios = _bios.Text.Trim(),
                XemuHardDisk = _disk.Text.Trim(), XemuEeprom = _eeprom.Text.Trim(),
                XemuAutoBindControllers = _autoBind.Checked, XemuControllerMappings = _mappings.Text.Trim() };
            try
            {
                XemuPlay.WriteConfiguration(files, executable: executable);
                var settings = AppSettings.Current;
                settings.XemuPath = executable;
                settings.XemuBootRom = files.XemuBootRom;
                settings.XemuBios = files.XemuBios;
                settings.XemuHardDisk = files.XemuHardDisk;
                settings.XemuEeprom = files.XemuEeprom;
                settings.XemuAutoBindControllers = files.XemuAutoBindControllers;
                settings.XemuControllerMappings = files.XemuControllerMappings;
                settings.XemuFullscreen = _full.Checked;
                settings.XemuSnapshot = _snapshot.Checked;
                AppSettings.Save();
                Status.Say(UiLanguage.Text("xemu setup saved."));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            { Dlg.Warn(UiLanguage.Text("xemu setup"), ex.Message); }
        }

        private void RefreshGames()
        {
            _games.Items.Clear();
            string root = XemuPlay.GamesDir;
            if (!Directory.Exists(root)) return;
            var folders = Directory.EnumerateDirectories(root).Where(p => File.Exists(Path.Combine(p, "default.xbe"))).ToArray();
            foreach (string path in folders.Concat(Directory.EnumerateFiles(root).Where(p =>
                (p.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".xiso", StringComparison.OrdinalIgnoreCase))
                && !XemuPlay.IsManagedIso(p))).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                _games.Items.Add(new System.Windows.Forms.ListViewItem(new[] { Path.GetFileName(path), path }) { Tag = path });
        }

        private void PlaySelected()
        {
            if (_games.SelectedItems.Count == 0) { Dlg.Info("xemu", UiLanguage.Text("Select a game.")); return; }
            string path = (string)_games.SelectedItems[0].Tag;
            Run(null, UiLanguage.Text("Preparing xemu disc image"), async () =>
            {
                string disc = Directory.Exists(path)
                    ? await System.Threading.Tasks.Task.Run(() => XemuPlay.IsoFor(path, null, CancellationToken.None)) : path;
                ShowLaunchResult(XemuPlay.Start(disc));
            });
        }

        private static void ShowLaunchResult(string reason)
        {
            if (reason != null) Dlg.Warn("xemu", reason);
        }
    }
}
