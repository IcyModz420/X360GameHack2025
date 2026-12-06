using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using X360GameHack.Core.Formats;
using X360GameHack.Core.Services;

namespace X360GameHack.UI.Pages
{
    public sealed class CodPakPage : PageBase
    {
        public override string Title => "CoD Asset Packs";
        public override string Subtitle => "Browse Xbox 360 CoD packs. Compressed XMem entries are shown and extracted already converted.";
        public override string PageGlyph => Glyph.Package;

        private readonly ListView _files = ListStyle.Create(("Entry", 260), ("Format", 260), ("Offset", 120),
            ("Size", 120), ("Packed size", 120));
        private readonly WrapPanel _advanced = new WrapPanel { Visible = false };
        private readonly XCombo _window = new XCombo { Width = Theme.S(160) };
        private XButton _extractPacked, _extractAllPacked;
        private readonly TextBlock _summary = new TextBlock(UiLanguage.Text("Open a .pak, .ipak, or .xmem file."));
        private readonly XButton _extract, _extractAll, _decode, _edit, _references, _replace, _replaceDecoded;
        private string _requested;
        private CodPak _pack;
        private CancellationTokenSource _reading;

        public CodPakPage() : base(false)
        {
            var actions = Body.Add(new WrapPanel());
            actions.Add(Btn("Open asset file...", Glyph.OpenFile, () =>
            {
                string path = PickFile(UiLanguage.Text("Open asset file..."), "CoD PAK, IPAK, XMem|*.pak;*.ipak;*.xmem|All files|*.*");
                if (path == null) return;
                if (FileSniffer.Detect(path) != WorkingFileKind.CodPak)
                {
                    Dlg.Warn(UiLanguage.Text(Title), UiLanguage.Text("Choose a supported Xbox 360 PAK, IPAK, or XMem stream."));
                    return;
                }
                WorkingFile.Set(path);
            }));
            _decode = actions.Add(Btn("Extract...", Glyph.Download, () => Export(false, true), tip: UiLanguage.Text("Save the selected entry already converted from XMem.")));
            _extract = actions.Add(Btn("Extract...", Glyph.Download, () => Export(false, false)));
            _extractAll = actions.Add(Btn("Extract all...", Glyph.Folder, () => ExtractAll(_pack?.CanDecode == true)));
            _edit = actions.Add(Btn("Edit texture bytes...", Glyph.Edit, EditGhostsTexture,
                tip: UiLanguage.Text("Open the selected Ghosts texture in the hex editor.")));
            _references = actions.Add(Btn("Find FastFile references...", Glyph.Search, FindGhostsReferences));
            _replaceDecoded = actions.Add(Btn("Replace in copy...", Glyph.Edit, () => Export(true, true),
                tip: UiLanguage.Text("Keep the decoded size and pixel layout. Streamed edits must fit the original packed slot. XMem edits use the installed Xbox 360 SDK.")));
            _replace = actions.Add(Btn("Replace in copy...", Glyph.Edit, () => Export(true, false),
                tip: UiLanguage.Text("Use a replacement in the same stored format and size.")));
            actions.Add(Btn("Advanced", Glyph.Settings, () => { _advanced.Visible = !_advanced.Visible; Body.PerformLayout(); }, BtnKind.Ghost));
            Body.Add(_advanced);
            _extractPacked = _advanced.Add(Btn("Extract packed...", Glyph.Download, () => Export(false, false),
                tip: UiLanguage.Text("Save the stored bytes without converting them.")));
            _extractAllPacked = _advanced.Add(Btn("Extract all packed...", Glyph.Folder, () => ExtractAll(false)));
            _advanced.Add(new TextBlock(UiLanguage.Text("XMem window size"), Theme.Small, Theme.TextDim) { Width = Theme.S(130), Height = Theme.S(30), Flags = TextFormatFlags.VerticalCenter });
            foreach (int size in CodPak.XMemWindowSizes) _window.Items.Add(UiLanguage.Format("{0:N0} KiB", size));
            _window.SelectedIndex = 0;
            _advanced.Add(_window);
            Tip.Set(_window, UiLanguage.Text("Use the source window size. Ghosts and Modern Warfare 3 use 512 KiB. Black Ops II IPAK chunks use 128 KiB."));
            _files.MultiSelect = false;
            _files.SelectedIndexChanged += (s, e) => ShowActions();
            _files.DoubleClick += (s, e) =>
            {
                if (_edit.Visible && _edit.Enabled) EditGhostsTexture();
                else if (_decode.Enabled) Export(false, true);
                else if (_extract.Enabled) Export(false, false);
            };
            Body.Add(_summary);
            Body.Add(_files);
            Body.FillChild = _files;
            ShowActions();
        }

        private CodPakEntry Selected => _files.SelectedItems.Count == 1 ? (CodPakEntry)_files.SelectedItems[0].Tag : null;

        public override void OnActivated() => OnWorkingFileChanged();

        public override void OnWorkingFileChanged()
        {
            string path = WorkingFile.Has(WorkingFileKind.CodPak) ? WorkingFile.Path : null;
            if (path == _requested && !WorkingFile.IsRefresh) return;
            _reading?.Cancel();
            _requested = path;
            _pack = null;
            _files.Items.Clear();
            ShowActions();
            _summary.Text = path == null ? UiLanguage.Text("Open a .pak, .ipak, or .xmem file.") : UiLanguage.Format("Reading {0}…", WorkingFile.Name);
            if (path == null) return;
            var reading = _reading = new CancellationTokenSource();
            string action = UiLanguage.Text("Reading asset pack");
            Run(null, action, async () =>
            {
                using (reading)
                using (Status.Begin(action, reading))
                try
                {
                    var pack = await Task.Run(() => CodPak.Open(path, reading.Token), reading.Token);
                    if (IsDisposed || _reading != reading) return;
                    _pack = pack;
                    _files.BeginUpdate();
                    try
                    {
                        foreach (var entry in pack.Entries)
                        {
                            var item = new ListViewItem(pack.CanDecode ? entry.DecodedName : entry.Name) { Tag = entry };
                            item.SubItems.Add(UiLanguage.Text(entry.DecodedDescription ?? (pack.Kind == CodPakKind.GhostsSound ? "XMA2 WAVE audio" : "Pack entry")));
                            item.SubItems.Add($"0x{entry.Offset:X}");
                            item.SubItems.Add(entry.DecodedLength.HasValue ? FileSniffer.FormatSize(entry.DecodedLength.Value) : pack.CanDecode ? "" : FileSniffer.FormatSize(entry.Length));
                            item.SubItems.Add(FileSniffer.FormatSize(entry.Length));
                            _files.Items.Add(item);
                        }
                    }
                    finally { _files.EndUpdate(); }
                    ShowActions();
                    switch (pack.Kind)
                    {
                        case CodPakKind.GhostsSound: _summary.Text = UiLanguage.Format("{0:N0} XMA2 sounds.", pack.Entries.Count); break;
                        case CodPakKind.GhostsImage: _summary.Text = UiLanguage.Format("{0:N0} Ghosts texture streams. Entry names are generated from pack offsets.", pack.Entries.Count); break;
                        case CodPakKind.BlackOps2Image: _summary.Text = UiLanguage.Format("{0:N0} images listed by index hash.", pack.Entries.Count); break;
                        case CodPakKind.XMem: _summary.Text = UiLanguage.Text("Standalone XMem stream, shown converted. Extract saves the decompressed data."); break;
                        default: _summary.Text = UiLanguage.Format("{0:N0} texture streams listed by pack offset.", pack.Entries.Count); break;
                    }
                }
                catch
                {
                    if (!IsDisposed && _reading == reading)
                    {
                        _requested = null;
                        _summary.Text = reading.IsCancellationRequested
                            ? UiLanguage.Text("Pack reading cancelled.")
                            : UiLanguage.Format("Could not read {0}.", Path.GetFileName(path));
                    }
                    throw;
                }
                finally { if (_reading == reading) _reading = null; }
            });
        }

        private void ShowActions()
        {
            bool selected = Selected != null;
            bool decodes = _pack?.CanDecode == true;
            _extract.Visible = !decodes;
            _extract.Enabled = selected && _pack?.CanExtract == true;
            _extractAll.Enabled = _pack?.CanExtract == true && _pack.Kind != CodPakKind.XMem && _pack.Entries.Count > 0;
            _decode.Visible = decodes || _pack == null;
            _decode.Enabled = selected && decodes;
            _extractPacked.Enabled = selected && decodes;
            _extractAllPacked.Enabled = _extractAll.Enabled && decodes;
            _window.Enabled = _pack?.Kind == CodPakKind.XMem;
            bool editable = _pack?.Kind == CodPakKind.GhostsImage;
            _edit.Visible = editable;
            _edit.Enabled = editable && selected;
            bool canFindReferences = editable && GhostsPackIndex(_pack.Path) != 0;
            _references.Visible = canFindReferences;
            _references.Enabled = canFindReferences && selected;
            bool replaceDecoded = _pack?.CanReplaceDecoded == true;
            _replace.Visible = !replaceDecoded;
            _replace.Enabled = selected && _pack?.CanReplace == true;
            _replaceDecoded.Visible = replaceDecoded;
            _replaceDecoded.Enabled = selected;
        }

        private static uint GhostsPackIndex(string path)
        {
            const string prefix = "imagefile";
            string stem = Path.GetFileNameWithoutExtension(path).Split('.')[0];
            return stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                uint.TryParse(stem.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out uint number) ? number : 0;
        }

        private void FindGhostsReferences()
        {
            var entry = Selected;
            var pack = _pack;
            if (entry == null || pack?.Kind != CodPakKind.GhostsImage) return;
            uint packIndex = GhostsPackIndex(pack.Path);
            if (packIndex == 0) return;
            string[] fastFiles = PickFiles(UiLanguage.Text("Choose an Xbox 360 Ghosts FastFile."), "FastFiles|*.ff");
            if (fastFiles == null || fastFiles.Length == 0) return;

            string action = UiLanguage.Text("Find FastFile references...");
            Run(null, action, async () =>
            {
                string[] matches;
                using (var cts = new CancellationTokenSource())
                using (Status.Begin(action, cts))
                    matches = await Task.Run(() => fastFiles.Select(path => new { Path = path, Rows = pack.FindGhostsTextureReferences(entry, packIndex, path, cts.Token) })
                        .Where(hit => hit.Rows.Count != 0)
                        .Select(hit => UiLanguage.Format("{0} · stream records {1}", Path.GetFileName(hit.Path), string.Join(", ", hit.Rows)))
                        .ToArray(), cts.Token);
                if (IsDisposed || _pack != pack) return;
                Dlg.Info(action, matches.Length == 0 ? UiLanguage.Text("The selected FastFiles have no exact reference to this texture.") : string.Join(Environment.NewLine, matches));
            });
        }

        private static string EditedName(CodPak pack) => Path.GetFileNameWithoutExtension(pack.Path) + ".edited" + Path.GetExtension(pack.Path);

        private void EditGhostsTexture()
        {
            var pack = _pack;
            var entry = Selected;
            if (pack?.Kind != CodPakKind.GhostsImage || entry == null) return;
            string action = UiLanguage.Text("Edit texture bytes...");
            var operation = WorkingFile.BeginOperation(action);
            if (operation == null) return;
            Run(null, action, async () =>
            {
                string saved = null;
                using (operation)
                {
                    byte[] original;
                    using (var reading = new CancellationTokenSource())
                    using (Status.Begin(UiLanguage.Format("Reading {0}…", entry.Name), reading))
                        original = await Task.Run(() => pack.ReadGhostsTexture(entry, reading.Token), reading.Token);
                    if (IsDisposed || _pack != pack) return;

                    var candidates = pack.Entries.Where(candidate => candidate != entry && candidate.DecodedLength == original.Length).ToArray();
                    Func<Task<byte[]>> chooseTexture = null;
                    if (candidates.Length != 0)
                        chooseTexture = () => ChooseGhostsTexture(pack, candidates);

                    XexHackerPage.EditGhostsEntry(FindForm(), entry.DecodedName, original, async edited =>
                    {
                        string output = PickSave(UiLanguage.Text("Save the modified pack as"), EditedName(pack), "Ghosts image pack|*.pak");
                        if (output == null) return false;
                        using (Status.Begin(UiLanguage.Text("Writing modified pack")))
                            await Task.Run(() => pack.ReplaceDecodedTexture(entry, original, edited, output, CancellationToken.None));
                        Log.Success("Saved " + output);
                        saved = output;
                        return true;
                    }, chooseTexture);
                }
                if (saved != null && !IsDisposed && _pack == pack) WorkingFile.Set(saved);
            });
        }

        private static async Task<byte[]> ChooseGhostsTexture(CodPak pack, CodPakEntry[] candidates)
        {
            int source = Dlg.Choose(UiLanguage.Text("Use another texture..."),
                UiLanguage.Text("Choose a texture with matching dimensions and pixel format. This list matches decoded size."),
                candidates.Select(candidate => candidate.Name).ToArray());
            if (source < 0) return null;
            return await Task.Run(() => pack.ReadGhostsTexture(candidates[source], CancellationToken.None));
        }

        private void ExtractAll(bool decoded)
        {
            var pack = _pack;
            if (pack == null || pack.Entries.Count == 0) return;
            int choice = decoded && pack.CanDecode ? 0 : 1;
            string parent = PickFolder(UiLanguage.Text("Choose where to extract the pack"));
            if (parent == null) return;
            string name = PathSafety.SafeName(Path.GetFileNameWithoutExtension(pack.Path)) + (choice == 0 ? " decoded" : " extracted");
            string folder = Path.Combine(parent, name);
            string action = UiLanguage.Text("Extracting the pack");
            Run(_extractAll, action, async () =>
            {
                using (var cts = new CancellationTokenSource())
                using (Status.Begin(action, cts))
                {
                    var progress = Status.NewProgress();
                    int count = await Task.Run(() => pack.ExtractAll(folder, choice == 0, progress, cts.Token), cts.Token);
                    Log.Success("Extracted " + count + " entries to " + folder);
                }
            });
        }

        private void Export(bool replace, bool decode)
        {
            var entry = Selected;
            var pack = _pack;
            if (entry == null || pack == null) return;
            int window = pack.Kind == CodPakKind.XMem && _window.SelectedIndex >= 0
                ? CodPak.XMemWindowSizes[_window.SelectedIndex] : CodPak.DefaultXMemWindowKiB;
            string source = replace
                ? PickFile(UiLanguage.Text("Choose a replacement entry"), decode
                    ? "Decoded texture|*.bin|All files|*.*"
                    : "Matching entry type|*" + Path.GetExtension(entry.Name) + "|All files|*.*")
                : null;
            if (replace && source == null) return;
            string defaultName = replace ? EditedName(pack)
                : decode ? entry.DecodedName : entry.Name;
            string output = PickSave(replace ? UiLanguage.Text("Save the modified pack as") : UiLanguage.Format("Extract {0}", entry.Name), defaultName);
            if (output == null) return;
            string action = UiLanguage.Text(replace ? "Writing modified pack" : "Extracting pack entry");
            Run(null, action, async () =>
            {
                using (var cts = new CancellationTokenSource())
                using (Status.Begin(action, cts))
                {
                    await Task.Run(() =>
                    {
                        if (replace && decode) pack.ReplaceDecodedTexture(entry, source, output, cts.Token);
                        else if (replace) pack.ReplaceEntry(entry, source, output, cts.Token);
                        else if (decode) pack.ExtractDecoded(entry, output, cts.Token, window);
                        else pack.Extract(entry, output, cts.Token);
                    }, cts.Token);
                }
                Log.Success("Saved " + output);
            });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _reading?.Cancel();
            base.Dispose(disposing);
        }
    }
}
