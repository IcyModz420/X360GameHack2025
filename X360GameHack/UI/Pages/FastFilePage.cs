using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using X360GameHack.Core.Formats;
using X360GameHack.Core.Services;

namespace X360GameHack.UI.Pages
{
    /// <summary>
    /// Call of Duty fastfile editor, edited in place: open a .ff, scroll its files, double-click one to edit it beside the
    /// list, and Save (Ctrl+S) writes it straight back into that .ff (a .bak of the original is kept the first time).
    /// Scripts are coloured and checked as you type (GscChecker: syntax + logic, with every script of the game indexed in
    /// the background so #include and path::name calls are judged too). "Pop out" moves list and editor into a big window.
    /// Supported Xbox 360 fastfiles can be read and rebuilt with replaced raw files.
    /// </summary>
    public sealed class FastFilePage : PageBase
    {
        public override string Title => "CoD FastFiles";
        public override string Subtitle => "Open a Call of Duty fastfile (.ff), double-click a file to edit it, and Save puts it straight back in the .ff.";
        public override string PageGlyph => Glyph.Code;

        private readonly TextBlock _headline = new TextBlock("No fastfile open", Theme.CardTitle, Theme.Text) { Height = Theme.S(34), Flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis };
        private readonly TextBlock _info = new TextBlock("Open an Xbox 360 .ff from World at War, Modern Warfare 2 or 3, Black Ops, Black Ops II, or Ghosts.", Theme.Small, Theme.TextDim);
        private readonly ListView _files = ListStyle.Create(("File", 300), ("Size", 90), ("Kind", 120), ("Changes", 80));
        private int _sortCol; private bool _sortDesc;   // click a column title to sort; again to reverse
        private readonly RichTextBox _editor = new RichTextBox();
        private readonly Gutter _gutter;
        private readonly ListView _issues = ListStyle.Create(("", 26), ("Line", 60), ("Problem", 900));
        private readonly TextBlock _editing = new TextBlock("Double-click a file on the left to edit it here.", Theme.BodyBold, Theme.Text) { Dock = DockStyle.Top, Height = Theme.S(26), Flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis };
        private readonly TextBlock _room = new TextBlock("", Theme.Small, Theme.TextDim) { Dock = DockStyle.Top, Height = Theme.S(22), Flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis };
        private readonly TextBlock _checkLine = new TextBlock("", Theme.SmallBold, Theme.TextDim) { Dock = DockStyle.Bottom, Height = Theme.S(24), Flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis };
        private readonly TextBlock _poppedNote = new TextBlock("The list and the editor are open in their own window. Close that window to bring them back here.", Theme.Body, Theme.TextDim) { Height = Theme.S(40), Visible = false };
        private readonly SplitContainer _split = new SplitContainer { Orientation = Orientation.Vertical, SplitterWidth = 6, Size = new Size(1600, 900), SplitterDistance = 600 };   // a real size first: min sizes are checked against it
        private readonly Timer _typingTimer = new Timer { Interval = 600 };
        private readonly Dictionary<CodRawFile, ListViewItem> _rows = new Dictionary<CodRawFile, ListViewItem>();
        private readonly HashSet<CodRawFile> _edited = new HashSet<CodRawFile>();
        private Card _card;
        private Form _popup;
        private XButton _save, _saveCopy, _pop;
        private CodFastFile _ff;
        private CodRawFile _current;
        private string _loadedText = "";
        private int _openRequest;
        private bool _saving;
        private bool _crlf, _loading, _splitPlaced;
        private List<GscIssue> _found = new List<GscIssue>();
        private Dictionary<string, Dictionary<string, int>> _index;   // the game's scripts, for #include checks
        private string _indexFolder;
        private System.Threading.CancellationTokenSource _indexing;

        public FastFilePage() : base(false)
        {
            Body.Controls.Add(_headline);
            Body.Controls.Add(_info);

            _card = AddCard("Files in this fastfile", "Double-click a file to edit it on the right; click a column title (File, Size, Kind) to sort. Scripts are checked as you type. Save (Ctrl+S) writes your changes into the opened .ff - the original is kept once as .ff.bak.", Glyph.List);
            _card.AutoHeight = false;
            Body.FillChild = _card;
            _save = Btn("Save", Glyph.Save, () => SaveInPlace(), BtnKind.Primary, "Writes your changes into the opened .ff (Ctrl+S). A backup of the original is kept as .ff.bak the first time.");
            _saveCopy = Btn("Save a copy...", Glyph.Copy, SaveCopy, BtnKind.Secondary, "Writes the changes to a different .ff and leaves the opened one as it is.");
            _pop = Btn("Pop out", Glyph.Link, TogglePopOut, BtnKind.Secondary, "Moves the file list and the editor into their own big window (close it to bring them back).");
            Buttons(_card,
                Btn("Open .ff...", Glyph.OpenFile, Open, BtnKind.Primary),
                _save,
                _pop,
                Btn("Undo changes to this file", Glyph.Refresh, UndoCurrent, BtnKind.Secondary, "Puts the file shown in the editor back to how it is in the .ff."),
                Btn("Export...", Glyph.Download, ExportSelected, BtnKind.Secondary, "Saves the selected file as it is stored."),
                Btn("Replace from file...", Glyph.Upload, ReplaceSelected, BtnKind.Secondary, "Puts a file from the PC in place of the selected one (not larger than the original)."),
                Btn("Extract all...", Glyph.Folder, ExtractAll, BtnKind.Secondary, "Copies every file of the opened .ff into a folder."),
                Btn("Extract all game scripts...", Glyph.Folder, ExtractGameScripts, BtnKind.Secondary, "Every .gsc / .csc of a whole game at once: pick the game folder, and every .ff in it is read and its scripts written into one new folder."),
                Btn("Patch CoD XEX for RGH...", Glyph.Shield, PatchCodXexDialog, BtnKind.Secondary, "Identify a Call of Duty default.xex / default_mp.xex, unlock XEX limits for RGH/Bad Update, and view .ff / .pak signing details."),
                _saveCopy);
            _card.Add(_poppedNote);

            // list on the left; editor (with line numbers) and the checker's findings on the right
            _split.BackColor = Theme.Border;
            _split.Panel1.BackColor = Theme.Surface;
            _split.Panel2.BackColor = Theme.Surface;
            _split.Panel1MinSize = Theme.S(220);
            _split.Panel2MinSize = Theme.S(300);
            _files.Dock = DockStyle.Fill;
            _files.MultiSelect = false;
            _split.Panel1.Controls.Add(_files);

            bool dark = Theme.Input.GetBrightness() < 0.5f;
            _editor.Dock = DockStyle.Fill;
            _editor.BorderStyle = BorderStyle.None;
            _editor.BackColor = dark ? Color.FromArgb(30, 30, 30) : Color.White;
            _editor.ForeColor = dark ? Color.FromArgb(212, 212, 212) : Color.FromArgb(31, 31, 31);
            _editor.Font = Theme.Mono;
            _editor.WordWrap = false;
            _editor.DetectUrls = false;
            _editor.AcceptsTab = true;
            _editor.ScrollBars = RichTextBoxScrollBars.ForcedBoth;
            _editor.HideSelection = false;
            _editor.ReadOnly = true;
            _gutter = new Gutter(_editor) { Dock = DockStyle.Left, BackColor = _editor.BackColor, ForeColor = dark ? Color.FromArgb(110, 118, 129) : Color.FromArgb(150, 150, 150) };
            var codeArea = new Panel { Dock = DockStyle.Fill, BackColor = _editor.BackColor };
            codeArea.Controls.Add(_editor);
            codeArea.Controls.Add(_gutter);
            _editor.BringToFront();
            _issues.Dock = DockStyle.Fill;
            _issues.MultiSelect = false;
            var issuesArea = new Panel { Dock = DockStyle.Bottom, Height = Theme.S(150), BackColor = Theme.Surface, Padding = new Padding(0, Theme.S(4), 0, 0) };
            issuesArea.Controls.Add(_issues);
            issuesArea.Controls.Add(_checkLine);
            var right = new Panel { Dock = DockStyle.Fill, Padding = new Padding(Theme.S(8), 0, 0, 0), BackColor = Theme.Surface };
            right.Controls.Add(codeArea);
            right.Controls.Add(issuesArea);
            right.Controls.Add(_room);
            right.Controls.Add(_editing);
            codeArea.BringToFront();
            _split.Panel2.Controls.Add(right);
            _card.Add(_split);
            _card.FillChild = _split;
            _split.SizeChanged += (o, e) => PlaceSplitter();

            _files.DoubleClick += (o, e) => EditSelected();
            _files.ColumnClick += (o, e) => SortBy(e.Column);
            _files.KeyDown += (o, e) => { if (e.KeyCode == Keys.Enter) { EditSelected(); e.Handled = true; } else CtrlS(e); };
            _editor.KeyDown += (o, e) => CtrlS(e);
            _issues.KeyDown += (o, e) => CtrlS(e);
            _issues.DoubleClick += (o, e) => JumpToIssue();
            _editor.TextChanged += (o, e) => { if (_loading) return; UpdateRoom(false); _typingTimer.Stop(); _typingTimer.Start(); };
            _typingTimer.Tick += (o, e) => { _typingTimer.Stop(); Recolour(); RunCheck(); UpdateRoom(true); };
            UpdateButtons();
        }

        private void PlaceSplitter()
        {
            if (_splitPlaced || _split.Width < _split.Panel1MinSize + _split.Panel2MinSize + 20) return;
            try { _split.SplitterDistance = Math.Max(_split.Panel1MinSize, Math.Min(_split.Width - _split.Panel2MinSize, (int)(_split.Width * 0.32))); _splitPlaced = true; }
            catch (InvalidOperationException) { }   // still being laid out; the next size change places it
        }

        private void CtrlS(KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.S) { e.Handled = true; e.SuppressKeyPress = true; SaveInPlace(); }
        }

        private bool EditorDirty => _current != null && EditorText() != _loadedText;
        private bool HasUnsaved => _ff != null && (_ff.Changed || EditorDirty);

        private void UpdateButtons()
        {
            _save.Enabled = HasUnsaved;
            _saveCopy.Enabled = _ff != null;
        }

        // ---------------------------------------------------------------- pop out

        private void TogglePopOut()
        {
            if (_popup != null) { _popup.Close(); return; }
            var owner = FindForm();
            var area = Screen.FromControl(this).WorkingArea;
            var f = new Form
            {
                Text = "X360GameHack - CoD FastFiles" + (_ff != null ? " - " + Path.GetFileName(_ff.Path) : ""),
                StartPosition = FormStartPosition.Manual,
                Bounds = new Rectangle(area.X + area.Width / 20, area.Y + area.Height / 20, area.Width * 9 / 10, area.Height * 9 / 10),
                BackColor = Theme.Window, ForeColor = Theme.Text, Font = Theme.Body, KeyPreview = true,
                Icon = owner?.Icon, ShowInTaskbar = true
            };
            Action back = null;
            var bar = new WrapPanel { Dock = DockStyle.Top, Height = Theme.S(52), BackColor = Theme.Window, Padding = new Padding(Theme.S(10), Theme.S(8), Theme.S(10), 0) };
            bar.Controls.Add(Btn("Save", Glyph.Save, () => SaveInPlace(), BtnKind.Primary, "Writes your changes into the opened .ff (Ctrl+S)."));
            bar.Controls.Add(Btn("Undo changes to this file", Glyph.Refresh, UndoCurrent));
            bar.Controls.Add(Btn("Back into the app", Glyph.Back, () => f.Close()));
            var place = KeepPlace();
            _card.Controls.Remove(_split);
            _card.FillChild = null;
            _poppedNote.Visible = true;
            _split.Dock = DockStyle.Fill;
            f.Controls.Add(bar);
            f.Controls.Add(_split);
            _split.BringToFront();
            _splitPlaced = false;
            f.KeyDown += (o, e) => CtrlS(e);
            f.FormClosing += (o, e) => back = KeepPlace();
            f.FormClosed += (o, e) =>
            {
                f.Controls.Remove(_split);
                _split.Dock = DockStyle.None;
                _poppedNote.Visible = false;
                _card.Add(_split);
                _card.FillChild = _split;
                _card.PerformLayout();
                _splitPlaced = false; PlaceSplitter();
                _popup = null;
                _pop.Text = "Pop out";
                FindForm()?.Activate();
                back?.Invoke();                                    // the file you had open stays open, where you were
            };
            Theme.ApplyTitleBar(f);
            _popup = f;
            _pop.Text = "Bring back";
            f.Show(owner);
            PlaceSplitter();
            place();
        }

        /// <summary>
        /// Remembers the open file's place (cursor, selection, first line on screen) and returns how to put it back - used when
        /// the list and editor move between the page and the pop-out window, so the file you had open stays open where you were.
        /// </summary>
        private Action KeepPlace()
        {
            var file = _current;
            int caret = _editor.SelectionStart, sel = _editor.SelectionLength;
            int top = _editor.TextLength > 0 ? _editor.GetCharIndexFromPosition(new Point(1, 1)) : 0;
            return () =>
            {
                if (file == null || _current != file) return;
                if (_rows.TryGetValue(file, out var row)) { _files.SelectedItems.Clear(); row.Selected = true; row.Focused = true; row.EnsureVisible(); }
                int n = _editor.TextLength;
                _editor.Select(Math.Min(top, n), 0); _editor.ScrollToCaret();
                _editor.Select(Math.Min(caret, n), Math.Min(sel, Math.Max(0, n - Math.Min(caret, n))));
                _gutter.Invalidate();
                _editor.Focus();
            };
        }

        // ---------------------------------------------------------------- open

        private void Open()
        {
            string path = PickFile("Open a Call of Duty fastfile", "Fastfiles (*.ff)|*.ff|All files (*.*)|*.*");
            if (path == null) return;
            OpenPath(path, null);
        }

        /// <summary>
        /// Opens a fastfile (from the Open button, a file dropped on the app, or the app's file box) and, when
        /// <paramref name="entry"/> is given, opens that file inside it in the editor again - how the page comes back to what
        /// you had open.
        /// </summary>
        public void OpenPath(string path, string entry)
        {
            if (_saving || string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            path = Path.GetFullPath(path);
            int request = ++_openRequest;
            if (_ff != null && string.Equals(_ff.Path, path, StringComparison.OrdinalIgnoreCase)) { if (entry != null) Reopen(entry); return; }
            Run(null, "Reading " + Path.GetFileName(path), async () =>
            {
                var kind = CodFastFile.IdentifyFile(path);
                if (kind == null) throw new InvalidDataException("This is not a Call of Duty fastfile.");
                var ff = kind.Readable ? await Task.Run(() => CodFastFile.Open(path)) : null;
                if (IsDisposed || _saving || request != _openRequest) return;

                void ShowOpened()
                {
                    if (IsDisposed || request != _openRequest) return;
                    if (ff == null)
                    {
                        Clear();
                        _headline.Text = Path.GetFileName(path) + " - " + kind.GameName;
                        _info.Text = kind + ". This fastfile layout has no reader.";
                        return;
                    }
                    Show(ff);
                    Remember(path, null);
                    StartIndex(Path.GetDirectoryName(path));
                    if (entry != null) Reopen(entry);
                }

                if (!HasUnsaved) { ShowOpened(); return; }
                var choice = Dlg.SaveChanges(Path.GetFileName(_ff.Path));
                if (choice == DialogResult.OK) SaveInPlace(ShowOpened);
                else if (choice == DialogResult.No) ShowOpened();
            });
        }

        /// <summary>Indexes every script of the game folder in the background, so the checker can judge #include calls.</summary>
        private void StartIndex(string folder)
        {
            if (string.Equals(folder, _indexFolder, StringComparison.OrdinalIgnoreCase) && (_index != null || _indexing != null)) return;
            _indexing?.Cancel();
            _index = null; _indexFolder = folder;
            var cts = new System.Threading.CancellationTokenSource();
            _indexing = cts;
            IProgress<(string F, int At, int Of)> progress = new Progress<(string F, int At, int Of)>(p => { if (_indexing == cts) _checkLine.Text = "Learning this game's scripts for the checker... " + (p.At + 1) + " of " + p.Of; });
            Task.Run(() => CodScripts.BuildIndex(folder, (f, i, n) => progress.Report((f, i, n)), cts.Token)).ContinueWith(t =>
            {
                if (_indexing != cts) return;
                _indexing = null;
                if (t.Status == TaskStatus.RanToCompletion) { _index = t.Result; Log.Info("FastFile: indexed " + _index.Count + " scripts of " + folder + " for the checker"); }
                RunCheck();
                if (_compiledEdit && _current != null)
                {
                    // the checker does not run on a compiled script: put its own line back, and count again (#include now sees the whole game)
                    _checkLine.Text = CompiledCheckLine; _checkLine.ForeColor = Theme.TextDim;
                    _packedText = null; UpdateRoom();
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>Opens the named file of the open fastfile in the editor again and selects it in the list.</summary>
        private void Reopen(string entry)
        {
            var r = _ff?.RawFiles.FirstOrDefault(x => x.Name == entry);
            if (r == null || !_rows.TryGetValue(r, out var row)) return;
            _files.SelectedItems.Clear(); row.Selected = true; row.Focused = true; row.EnsureVisible();
            if (_ff.IsDecompilable(r)) LoadListing(r);
            else if (r.IsText) LoadIntoEditor(r);
        }

        /// <summary>Keeps the open fastfile and the file open in the editor in the settings, so coming back opens them again.</summary>
        private static void Remember(string path, string entry)
        {
            var s = AppSettings.Current;
            if (path != null) { s.LastFastFile = path; s.LastFastFileEntry = ""; }
            if (entry != null) s.LastFastFileEntry = entry;
            try { AppSettings.Save(); } catch (Exception ex) { Log.Warn("FastFile: could not remember the open file: " + ex.Message); }
        }

        public override void OnActivated()
        {
            // coming back to the page (or a new start of the app): open what was open last time
            if (_ff == null && !Status.IsBusy)
            {
                string last = AppSettings.Current.LastFastFile;
                if (!string.IsNullOrEmpty(last) && File.Exists(last)) OpenPath(last, string.IsNullOrEmpty(AppSettings.Current.LastFastFileEntry) ? null : AppSettings.Current.LastFastFileEntry);
            }
        }

        private void Clear()
        {
            _ff = null; _current = null; _compiledEdit = false; _packedText = null; _loadedText = "";
            _rows.Clear(); _edited.Clear(); _files.Items.Clear(); _issues.Items.Clear(); _found.Clear();
            _loading = true; _editor.Clear(); _editor.ReadOnly = true; _loading = false;
            _editing.Text = "Double-click a file on the left to edit it here."; _room.Text = ""; _checkLine.Text = "";
            _gutter.Marks = null; _gutter.Invalidate();
            UpdateButtons();
        }

        private void Show(CodFastFile ff)
        {
            Clear();
            _ff = ff;
            _headline.Text = Path.GetFileName(ff.Path) + " - " + ff.Kind.GameName + (ff.Kind.Signed ? "  (signed fastfile)" : "");
            if (_popup != null) _popup.Text = "X360GameHack - CoD FastFiles - " + Path.GetFileName(ff.Path);
            int refs = ff.RawFiles.Count(r => r.IsReference);
            string hashes = "";
            if (ff.HasHashTree)
                hashes = ff.HashTreeOk ? " The hash tree and " + ff.CheckedChunks + " checked chunks match."
                    : " The hash tree failed verification (" + ff.BadChunkHashes + " data chunks with mismatched hashes).";
            string signedNote = !ff.Kind.Signed ? "" : " The game's original signature only authenticates the original content.";
            int missing = ff.ListedRawFiles - ff.RawFiles.Count;
            string found = missing == 0 ? "" : missing > 0 ? " The zone lists " + ff.ListedRawFiles + " raw files; " + missing + " are stored in a form this version does not show yet." : " The list may hold a look-alike record - edit only files you recognise.";
            _info.Text = ff.RawFiles.Count + " files (" + refs + " references), " + ff.AssetCount + " assets, zone " + FileSniffer.FormatSize(ff.Zone.Length) + "." + hashes + found + signedNote;
            _info.ForeColor = ff.Kind.Signed ? Theme.Warning : Theme.TextDim;
            _files.BeginUpdate();
            _files.ListViewItemSorter = null;               // sorted once below, not on every add
            foreach (var r in ff.RawFiles)
            {
                var it = new ListViewItem(new[] { r.Shown, r.IsReference ? "" : FileSniffer.FormatSize(r.Length), r.IsReference ? "reference" : KindOf(r),
                    r.BadScriptChecksum ? UiLanguage.Text("Checksum failed") : "" }) { Tag = r };
                if (r.IsReference) it.ForeColor = Theme.TextFaint;
                _rows[r] = it;
                _files.Items.Add(it);
            }
            ApplySort();
            _files.EndUpdate();
            UpdateButtons();
            _files.Focus();
        }

        private void SortBy(int col)
        {
            if (col == _sortCol) _sortDesc = !_sortDesc;
            else { _sortCol = col; _sortDesc = col == 1 || col == 3; }   // size: biggest first; changes: changed first
            ApplySort();
        }

        private void ApplySort()
        {
            string[] names = { "File", "Size", "Kind", "Changes" };
            for (int i = 0; i < _files.Columns.Count && i < names.Length; i++)
                _files.Columns[i].Text = names[i] + (i == _sortCol ? (_sortDesc ? "  \u25BC" : "  \u25B2") : "");
            _files.ListViewItemSorter = new RowSorter(_sortCol, _sortDesc);
            _files.Sort();
            if (_files.SelectedItems.Count > 0) _files.SelectedItems[0].EnsureVisible();
            _files.Invalidate();
        }

        /// <summary>File = name, Size = bytes (references count as 0), Kind / Changes = their text; ties always by name A-Z.</summary>
        private sealed class RowSorter : System.Collections.IComparer
        {
            private readonly int _col; private readonly bool _desc;
            public RowSorter(int col, bool desc) { _col = col; _desc = desc; }
            public int Compare(object x, object y)
            {
                var ix = (ListViewItem)x; var iy = (ListViewItem)y;
                var a = (CodRawFile)ix.Tag; var b = (CodRawFile)iy.Tag;
                int byName = Natural(ix.Text, iy.Text);
                int r;
                switch (_col)
                {
                    case 1: r = (a.IsReference ? 0 : a.Length).CompareTo(b.IsReference ? 0 : b.Length); break;
                    case 2: r = string.Compare(ix.SubItems[2].Text, iy.SubItems[2].Text, StringComparison.OrdinalIgnoreCase); break;
                    case 3: r = string.Compare(ix.SubItems[3].Text, iy.SubItems[3].Text, StringComparison.OrdinalIgnoreCase); break;
                    default: return _desc ? -byName : byName;
                }
                if (_desc) r = -r;
                return r != 0 ? r : byName;
            }
        }

        /// <summary>Name order that reads naturally: digit runs compare as numbers (803 before 1008, file2 before file10).</summary>
        internal static int Natural(string x, string y)
        {
            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
                {
                    int si = i, sj = j;
                    while (i < x.Length && char.IsDigit(x[i])) i++;
                    while (j < y.Length && char.IsDigit(y[j])) j++;
                    string nx = x.Substring(si, i - si).TrimStart('0'), ny = y.Substring(sj, j - sj).TrimStart('0');
                    int c = nx.Length != ny.Length ? nx.Length.CompareTo(ny.Length) : string.CompareOrdinal(nx, ny);
                    if (c != 0) return c;
                    continue;
                }
                int d = char.ToLowerInvariant(x[i]).CompareTo(char.ToLowerInvariant(y[j]));
                if (d != 0) return d;
                i++; j++;
            }
            return (x.Length - i).CompareTo(y.Length - j);
        }

        private static string KindOf(CodRawFile r)
        {
            if (r.IsCompiledScript || (CodScripts.IsScript(r.Name) && !r.IsText && !r.IsReference)) return "compiled script";
            switch (Path.GetExtension(r.Name).ToLowerInvariant())
            {
                case ".gsc": return "game script";
                case ".csc": return "client script";
                case ".cfg": return "config";
                case ".atr": return "animtree";
                case ".rmb": return "rumble graph";
                case ".vision": return "vision";
                case ".shock": return "shock";
                case ".bik": return "Bink video";
                case ".txt": return "text";
                default: return r.IsText ? "text" : "binary";
            }
        }

        // ---------------------------------------------------------------- edit

        private CodRawFile Selected(bool quiet = false)
        {
            if (_ff == null) { if (!quiet) Dlg.Info("No fastfile open", "Open a .ff file first."); return null; }
            if (_files.SelectedItems.Count == 0) { if (!quiet) Dlg.Info("Nothing selected", "Select a file in the list first."); return null; }
            return (CodRawFile)_files.SelectedItems[0].Tag;
        }

        private void EditSelected()
        {
            var r = Selected();
            if (r == null || r == _current) return;
            if (r.IsReference) { Dlg.Info("Only a reference", r.Name + " is only named here; its contents live in another fastfile (often common.ff or the level's own .ff)."); return; }
            if (_ff.IsDecompilable(r)) { if (KeepEditorChanges()) LoadListing(r); return; }
            if (r.IsCompiledScript && !_ff.CanDecompile) { Dlg.Info("Compiled script", r.Shown + " is a compiled " + _ff.Kind.GameName + " script. That game has its own instruction set; its decompiler is a later step. Export saves it exactly as stored."); return; }
            if (r.IsCompiledScript) { if (KeepEditorChanges()) LoadListing(r); return; }
            if (CodScripts.IsScript(r.Name) && !r.IsText) { Dlg.Info("Compiled script", r.Name + " is a compiled script in a form this version cannot decompile. Export saves it exactly as stored."); return; }
            if (!r.IsText) { Dlg.Info("Not a text file", r.Name + " is not text (for example a video). Use Export and Replace from file for it."); return; }
            if (!KeepEditorChanges()) return;
            LoadIntoEditor(r);
        }

        /// <summary>Stores what is in the editor into the fastfile (in memory) when it changed. False when it does not fit.</summary>
        private bool KeepEditorChanges()
        {
            if (!EditorDirty) return true;
            try
            {
                string text = EditorText();
                if (_compiledEdit) _ff.ReplaceCompiledSource(_current, text, _ff.IncludeLookup(_index));   // a decompiled compiled script: compiled back into its place (#include: the game's scripts)
                else _ff.ReplaceText(_current, text);
                _loadedText = text;
                MarkEdited(_current);
                return true;
            }
            catch (GscCompileException ex)
            {
                Dlg.Warn("Does not compile", _current.Name + ", " + ex.Message + "\r\n\r\nNothing was changed in the fastfile.");
                return false;
            }
            catch (InvalidOperationException ex)
            {
                Dlg.Warn("Does not fit", ex.Message);
                return false;
            }
        }

        private void MarkEdited(CodRawFile r)
        {
            _edited.Add(r);
            if (_rows.TryGetValue(r, out var it)) { it.SubItems[3].Text = "edited"; it.ForeColor = Theme.Accent; }
            UpdateButtons();
        }

        private void LoadIntoEditor(CodRawFile r)
        {
            _current = r; _compiledEdit = false; _packedText = null; _compileError = null;
            string text = _ff.GetText(r);
            _crlf = text.Contains("\r\n");
            _loading = true;
            _editor.ReadOnly = r.BadScriptChecksum;
            _editor.Rtf = GscColour.ToRtf(text.Replace("\r\n", "\n"), Theme.Mono, GscColour.PaletteFor(_editor.BackColor));
            _editor.Select(0, 0);
            _loading = false;
            _loadedText = EditorText();
            Remember(null, r.Name);
            _editing.Text = r.Name + (r.TrailingZeros > 0 ? "   (" + r.TrailingZeros.ToString("N0") + " bytes of spare room at its end)" : "");
            UpdateRoom();
            UpdateButtons();
            RunCheck();
            _gutter.Invalidate();
        }

        /// <summary>True while the editor holds a decompiled compiled script (Black Ops II, Ghosts or MW3) that Save compiles back.</summary>
        private bool _compiledEdit;

        private string CompiledCheckLine => "Save compiles this script with X360GameHack's own " + _ff.Kind.GameName + " compiler (#include of the game's scripts works). Export keeps the original bytes.";

        /// <summary>Shows editable GSC and retains the original bytes of functions shown as instructions.</summary>
        private void LoadListing(CodRawFile r)
        {
            string text;
            GscIw6Decompiler.Result dec = null;
            try { dec = _ff.Decompile(r, keepOriginalFunctions: true); text = dec.Text; }
            catch (InvalidDataException ex) { Dlg.Warn("Could not read the script", r.Name + ": " + ex.Message); return; }
            if ((r.IsCompiledScript && _ff.CanDecompile) || _ff.IsT6Script(r))
            {
                _current = r; _compiledEdit = true; _crlf = true; _packedText = null; _compileError = null;
                _loading = true;
                _editor.ReadOnly = false;
                _editor.Rtf = GscColour.ToRtf(text.Replace("\r\n", "\n"), Theme.Mono, GscColour.PaletteFor(_editor.BackColor));
                _editor.Select(0, 0);
                _loading = false;
                _loadedText = EditorText();
                Remember(null, r.Name);
                _editing.Text = r.Shown + (dec.Clean == dec.Functions
                    ? "   (edit the GSC here, then save it back into the fastfile)"
                    : "   (" + (dec.Functions - dec.Clean) + " functions kept as original bytecode)");
                _issues.Items.Clear(); _found = new List<GscIssue>();
                _checkLine.Text = CompiledCheckLine;
                _checkLine.ForeColor = Theme.TextDim;
                _gutter.Marks = null; _gutter.Invalidate();
                UpdateRoom();
                UpdateButtons();
                return;
            }
            _current = null; _compiledEdit = false; _loadedText = "";
            _loading = true;
            _editor.ReadOnly = true;
            _editor.Rtf = GscColour.ToRtf(text.Replace("\r\n", "\n"), Theme.Mono, GscColour.PaletteFor(_editor.BackColor));
            _editor.Select(0, 0);
            _loading = false;
            Remember(null, r.Name);
            _editing.Text = r.Shown + "   (compiled script, decompiled to GSC - read-only: " + dec.Clean + " of " + dec.Functions + " functions decompiled, any other shown as instructions)";
            _room.Text = "";
            _issues.Items.Clear(); _found = new List<GscIssue>();
            _checkLine.Text = "Read-only: " + (dec.Functions - dec.Clean) + " function(s) could only be shown as instructions, so this text cannot be compiled back yet. Export saves it exactly as stored.";
            _checkLine.ForeColor = Theme.TextDim;
            _gutter.Marks = null; _gutter.Invalidate();
            UpdateButtons();
        }

        private string EditorText() => _crlf ? _editor.Text.Replace("\n", "\r\n") : _editor.Text;

        // packed size of the editor text (MW2 / MW3 / Ghosts raw files): counted off the UI thread, after a pause in typing
        private string _packedText; private int _packedSize; private int _packGen;

        private void UpdateRoom() => UpdateRoom(true);

        private void UpdateRoom(bool countNow)
        {
            UpdateButtons();
            if (_current == null) { _room.Text = ""; return; }
            if (_current.BadScriptChecksum)
            {
                _room.Text = UiLanguage.Text("This script is read-only because its stored checksum failed.");
                _room.ForeColor = Theme.Warning;
                return;
            }
            string text = EditorText();
            int room = _compiledEdit ? _ff.CompiledRoom(_current) : CodFastFile.Room(_current), used;
            if (_compiledEdit)
            {
                // a decompiled Black Ops II script: its compiled size (or why it does not compile), counted after a pause in typing
                if (_packedText != null && text == _packedText)
                {
                    if (_compileError != null && _compileError != "lean") { _room.Text = "Does not compile: " + _compileError; _room.ForeColor = Theme.Danger; _room.Invalidate(); return; }
                    used = _packedSize;
                    _room.Text = "Compiles to " + used.ToString("N0") + " of " + room.ToString("N0") + " bytes" + (_compileError == "lean" ? " without its /# #/ developer blocks (the retail game never runs them)" : "") + (used > room ? " - " + (used - room).ToString("N0") + " TOO MANY: remove some code before saving." : " (" + (room - used).ToString("N0") + " left)." + (EditorDirty ? "  Not saved yet." : ""));
                    _room.ForeColor = used > room ? Theme.Danger : EditorDirty ? Theme.Warning : Theme.TextDim;
                    _room.Invalidate();
                    return;
                }
                _room.Text = "Compiling (" + room.ToString("N0") + " bytes of room)...";
                _room.ForeColor = Theme.TextDim; _room.Invalidate();
                if (countNow) StartPackCount(text);
                return;
            }
            if (!_current.Compressed) used = CodFastFile.Latin.GetByteCount(text);
            else if (_packedText != null && text == _packedText) used = _packedSize;
            else
            {
                _room.Text = "Counting the packed size (" + room.ToString("N0") + " bytes of room)...";
                _room.ForeColor = Theme.TextDim; _room.Invalidate();
                if (countNow) StartPackCount(text);
                return;
            }
            _room.Text = (_current.Compressed ? "Packs to " : "Uses ") + used.ToString("N0") + " of " + room.ToString("N0") + " bytes" + (_current.Compressed ? " (stored compressed)" : "") + (used > room ? " - " + (used - room).ToString("N0") + " TOO MANY: trim it before saving (comments and blank lines are the easy room)." : " (" + (room - used).ToString("N0") + " left)." + (EditorDirty ? "  Not saved yet." : ""));
            _room.ForeColor = used > room ? Theme.Danger : EditorDirty ? Theme.Warning : Theme.TextDim;
            _room.Invalidate();
        }

        /// <summary>Packs <paramref name="text"/> with the save packer in the background and shows the result if the editor still holds it.</summary>
        private string _compileError;

        private void StartPackCount(string text)
        {
            int gen = ++_packGen; var file = _current; bool compiled = _compiledEdit; var ff = _ff; var includes = ff.IncludeLookup(_index);
            Task.Run(() =>
            {
                if (!compiled) return (Size: CodFastFile.PackedSize(file, CodFastFile.Latin.GetBytes(text)), Error: (string)null);
                try { int n = ff.CompiledSize(file, text, out int _, out bool lean, includes); return (Size: n, Error: lean ? "lean" : (string)null); }
                catch (GscCompileException ex) { return (Size: 0, Error: ex.Message); }
            }).ContinueWith(t =>
            {
                if (IsDisposed || gen != _packGen || file != _current || t.IsFaulted) return;
                _packedText = text; _packedSize = t.Result.Size; _compileError = t.Result.Error;
                UpdateRoom(false);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void UndoCurrent()
        {
            if (_current == null) return;
            if (_compiledEdit) LoadListing(_current); else LoadIntoEditor(_current);
        }

        // ---------------------------------------------------------------- checker

        private void RunCheck()
        {
            if (_compiledEdit) return;   // the compiler is the checker for a decompiled compiled script (its errors show in the room line)
            _issues.BeginUpdate();
            _issues.Items.Clear();
            if (_current == null || !CodScripts.IsScript(_current.Name))
            {
                _found = new List<GscIssue>();
                _checkLine.Text = _current == null ? "" : "Only .gsc / .csc scripts are checked.";
                _issues.EndUpdate(); _gutter.Marks = null; _gutter.Invalidate();
                return;
            }
            var index = _index;
            var ctx = new GscCheckContext();
            if (index != null)
            {
                ctx.Script = key => index.TryGetValue(key, out var d) ? d : null;
                ctx.AllScripts = () => index.Select(kv => new KeyValuePair<string, IReadOnlyDictionary<string, int>>(kv.Key, kv.Value));   // "it is in maps\_utility - add #include"
            }
            _found = GscChecker.Check(_editor.Text, ctx);
            int errors = _found.Count(i => i.Severity == GscSeverity.Error), warnings = _found.Count(i => i.Severity == GscSeverity.Warning), notes = _found.Count - errors - warnings;
            foreach (var i in _found.OrderBy(i => i.Severity).ThenBy(i => i.Offset))
            {
                var it = new ListViewItem(new[] { i.Severity == GscSeverity.Error ? "●" : i.Severity == GscSeverity.Warning ? "▲" : "i", i.Line.ToString(), i.Message }) { Tag = i };
                it.ForeColor = i.Severity == GscSeverity.Error ? Theme.Danger : i.Severity == GscSeverity.Warning ? Theme.Warning : Theme.TextDim;
                _issues.Items.Add(it);
            }
            _issues.EndUpdate();
            string learning = _indexing != null ? "  (still learning the game's other scripts - #include calls are checked when that is done)" : index == null ? "  (#include calls are not checked: the game's other fastfiles could not be read)" : "";
            _checkLine.Text = errors == 0 && warnings == 0 ? "Checker: no problems found" + (notes > 0 ? " (" + notes + " note" + (notes == 1 ? "" : "s") + ")" : "") + "." + learning
                : "Checker: " + errors + " error" + (errors == 1 ? "" : "s") + ", " + warnings + " warning" + (warnings == 1 ? "" : "s") + (notes > 0 ? ", " + notes + " note" + (notes == 1 ? "" : "s") : "") + " - double-click one to jump to it." + learning;
            _checkLine.ForeColor = errors > 0 ? Theme.Danger : warnings > 0 ? Theme.Warning : Theme.Success;
            _checkLine.Invalidate();
            var marks = new Dictionary<int, GscSeverity>();
            foreach (var i in _found) if (!marks.TryGetValue(i.Line, out var s) || i.Severity < s) marks[i.Line] = i.Severity;
            _gutter.Marks = marks;
            _gutter.Invalidate();
        }

        private void JumpToIssue()
        {
            if (_issues.SelectedItems.Count == 0) return;
            var i = (GscIssue)_issues.SelectedItems[0].Tag;
            int at = Math.Min(Math.Max(0, i.Offset), _editor.TextLength);
            _editor.Select(at, Math.Min(Math.Max(1, i.Length), _editor.TextLength - at));
            _editor.ScrollToCaret();
            _editor.Focus();
        }

        // ---------------------------------------------------------------- save

        private void SaveInPlace(Action after = null)
        {
            if (_saving || !HasUnsaved) return;
            int errors = _found.Count(i => i.Severity == GscSeverity.Error);
            if (errors > 0 && EditorDirty && !Dlg.Confirm("The script has errors", _current.Name + " has " + errors + " error" + (errors == 1 ? "" : "s") + " (listed under the editor). The game refuses to load a script with errors - usually with \"script compile error\".\n\nSave it anyway?", "Save anyway", true)) return;
            if (!KeepEditorChanges()) return;
            var fastfile = _ff;
            string path = fastfile.Path;
            _saving = true;
            _card.Enabled = false;
            _split.Enabled = false;
            RunAsync(_save, "Saving " + Path.GetFileName(path), async () =>
            {
                BackupOnce(path);
                await Task.Run(() => fastfile.Save());
                foreach (var r in _edited) if (_rows.TryGetValue(r, out var it)) { it.SubItems[3].Text = "saved"; it.ForeColor = Theme.Success; }
                _edited.Clear();
                Log.Info("FastFile: saved into " + path);
                Status.Say("Saved into " + Path.GetFileName(path) + " (read back and checked).");
                UpdateRoom();
                after?.Invoke();
            }).ContinueWith(t =>
            {
                _saving = false;
                if (IsDisposed) return;
                _card.Enabled = true;
                _split.Enabled = true;
                UpdateButtons();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void SaveCopy()
        {
            if (_ff == null) return;
            if (!KeepEditorChanges()) return;
            string name = Path.GetFileNameWithoutExtension(_ff.Path);
            string path = PickSave("Save a copy of the fastfile", name + ".ff", "Fastfiles (*.ff)|*.ff");
            if (path == null) return;
            Run(_saveCopy, "Writing " + Path.GetFileName(path), async () =>
            {
                await Task.Run(() => _ff.SaveAs(path, overwrite: true));
                Log.Info("FastFile: copy saved " + path);
                Status.Say("Copy written: " + path + " (read back and checked). The opened .ff still has your changes unsaved.");
            });
        }

        private void ExportSelected()
        {
            var r = Selected();
            if (r == null || r.IsReference) return;
            if (r == _current && !KeepEditorChanges()) return;
            string path = PickSave("Export " + r.Name, Path.GetFileName(r.Name.Replace('/', '\\')));
            if (path == null) return;
            File.WriteAllBytes(path, _ff.GetData(r));
            Status.Say("Exported " + r.Name);
        }

        private void ReplaceSelected()
        {
            var r = Selected();
            if (r == null) return;
            if (r.BadScriptChecksum)
            {
                Dlg.Info(UiLanguage.Text("Checksum failed"), UiLanguage.Text("This script is read-only because its stored checksum failed."));
                return;
            }
            string path = PickFile("Replace " + r.Name + " with...");
            if (path == null) return;
            try
            {
                _ff.Replace(r, File.ReadAllBytes(path));
                MarkEdited(r);
                if (r == _current) LoadIntoEditor(r);
                Status.Say(r.Name + " replaced - press Save to write it into the .ff.");
            }
            catch (InvalidOperationException ex) { Dlg.Warn("Does not fit", ex.Message); }
        }

        private void ExtractAll()
        {
            if (_ff == null) { Dlg.Info("No fastfile open", "Open a .ff file first."); return; }
            if (!KeepEditorChanges()) return;
            string folder = PickFolder("Extract every file of " + Path.GetFileName(_ff.Path) + " into...");
            if (folder == null) return;
            Run(null, "Extracting", async () =>
            {
                int n = await Task.Run(() => _ff.ExtractAll(folder));
                Status.Say(n + " files extracted to " + folder);
            });
        }

        private async void ExtractGameScripts()
        {
            string start = _ff?.Path != null ? Path.GetDirectoryName(_ff.Path) : null;
            string game = PickFolder("Pick the game's folder - the one with its .ff files (sub-folders are read too).", start);
            if (game == null) return;
            string outRoot = PickFolder("Where should the scripts go? A new \"" + new DirectoryInfo(game).Name + " scripts\" folder is made there.", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            if (outRoot == null) return;
            var cts = new System.Threading.CancellationTokenSource();
            IProgress<(string File, int At, int Of)> progress = new Progress<(string File, int At, int Of)>(p =>
                Status.Say(p.File.Length == 0 ? "Writing the script index" : "Reading " + p.File + " (" + (p.At + 1) + " of " + p.Of + ")", p.Of == 0 ? -1 : p.At * 100 / p.Of));
            using (Status.Begin("Extracting scripts", cts))
            {
                try
                {
                    var rep = await Task.Run(() => CodScripts.ExtractGame(game, outRoot, (f, i, n) => progress.Report((f, i, n)), cts.Token));
                    Log.Info("FastFile: " + (rep.Unique + rep.Variants) + " scripts from " + rep.ReadFastFiles + " fastfiles of " + game + " -> " + rep.Folder);
                    Dlg.Info("Scripts extracted",
                        (rep.Unique + rep.Variants).ToString("N0") + " script files written from " + rep.ReadFastFiles + " of " + rep.FastFiles + " fastfiles: " +
                        rep.Unique.ToString("N0") + " scripts" + (rep.Variants > 0 ? ", plus " + rep.Variants + " zone-specific versions saved as name.zone.gsc" : "") + ". " +
                        rep.Duplicates.ToString("N0") + " more copies were the same as one already written." +
                        (rep.Skipped.Count > 0 ? "\n\n" + rep.Skipped.Count + " unreadable fastfile or script entries are listed in _scripts-index.txt." : "") +
                        "\n\nFolder: " + rep.Folder);
                }
                catch (OperationCanceledException) { Status.Say("Script extraction cancelled."); }
                catch (Exception ex) { Log.Error("Extracting scripts failed: " + ex.Message); Dlg.Error("Extracting scripts failed", ex.Message); }
            }
        }

        private static string IdentifyCodTitle(uint titleId)
        {
            switch (titleId)
            {
                case 0x415607E6: return "Call of Duty 4: Modern Warfare";
                case 0x4156081C: return "Call of Duty: World at War";
                case 0x41560817: return "Call of Duty: Modern Warfare 2";
                case 0x41560855: return "Call of Duty: Black Ops";
                case 0x415608CB: return "Call of Duty: Modern Warfare 3";
                case 0x415608C3: return "Call of Duty: Black Ops II";
                case 0x415608FC: return "Call of Duty: Ghosts";
                case 0x41560914: return "Call of Duty: Advanced Warfare";
                case 0x4156091D: return "Call of Duty: Black Ops III";
                default: return null;
            }
        }

        private async void PatchCodXexDialog()
        {
            string[] files = PickFiles("Select Call of Duty default.xex / default_mp.xex", "Xbox 360 executables|*.xex|All files|*.*");
            if (files == null || files.Length == 0) return;

            var summary = new StringBuilder();
            var targets = new List<string>();
            foreach (string f in files)
            {
                var info = await Task.Run(() => XexFile.Read(f));
                if (!info.Valid) { summary.AppendLine(Path.GetFileName(f) + ": not a valid XEX2 file."); continue; }
                string game = IdentifyCodTitle(info.TitleId) ?? ("Unknown Title (" + info.TitleId.ToString("X8") + ")");
                string kind = Path.GetFileName(f).IndexOf("_mp", StringComparison.OrdinalIgnoreCase) >= 0 ? "Multiplayer" : "Singleplayer / Main";
                summary.AppendLine(Path.GetFileName(f) + " — " + game + " (" + kind + ", Title " + info.TitleId.ToString("X8") + ", Media " + info.MediaId.ToString("X8") + ", v" + XexFile.VersionString(info.Version) + ")");
                targets.Add(f);
            }
            if (targets.Count == 0) { Dlg.Warn("Patch CoD XEX", summary.ToString()); return; }

            summary.AppendLine();
            summary.AppendLine("This patches each XEX with xextool (-r mrbdiyvklc -m r) so it runs unlocked on RGH / Bad Update with its Media ID preserved (backups kept as .bak).");
            summary.AppendLine("Note: CoD .pak / .ipak asset packs are not RSA-signed. Edited .ff fastfiles in signed CoD games (BO1, MW3, BO2, Ghosts) still require a game- and TU-specific RSA bypass in the XEX or a community .xex/.xexp patch.");
            if (!Dlg.Confirm("Patch CoD XEX for RGH", summary.ToString(), "Patch XEX(s)")) return;

            int ok = 0;
            foreach (string path in targets)
            {
                BackupOnce(path);
                var mediaBefore = XexFile.ReadMediaIds(path);
                var res = await ToolRunner.RunAsync(Tools.XexTool, XexFile.SafeLimits + " -m r " + ToolRunner.Q(path));
                XexFile.RestoreZeroedMediaIds(path, mediaBefore);
                if (res.Success) { ok++; Log.Success("Patched CoD XEX: " + path); }
                else Log.Warn("xextool failed on " + Path.GetFileName(path) + " (exit " + res.ExitCode + ")");
            }
            Status.Say("Patched " + ok + " of " + targets.Count + " CoD XEX file(s) for RGH.");
        }

        // ---------------------------------------------------------------- colouring

        private void Recolour()
        {
            if (_current == null) return;
            int start = _editor.SelectionStart, len = _editor.SelectionLength;
            int first = _editor.GetCharIndexFromPosition(new Point(1, 1));
            _loading = true;
            SendMessage(_editor.Handle, 0x000B, IntPtr.Zero, IntPtr.Zero);            // WM_SETREDRAW off
            try
            {
                _editor.Rtf = GscColour.ToRtf(_editor.Text, Theme.Mono, GscColour.PaletteFor(_editor.BackColor));
                _editor.Select(first, 0);
                _editor.ScrollToCaret();
                _editor.Select(start, len);
            }
            finally
            {
                SendMessage(_editor.Handle, 0x000B, new IntPtr(1), IntPtr.Zero);
                _editor.Invalidate();
                _gutter.Invalidate();
                _loading = false;
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        /// <summary>Line numbers beside the editor, with a red / yellow mark on lines the checker has something to say about.</summary>
        private sealed class Gutter : Control
        {
            private readonly RichTextBox _box;
            public Dictionary<int, GscSeverity> Marks;

            public Gutter(RichTextBox box)
            {
                _box = box;
                DoubleBuffered = true;
                Width = Theme.S(58);
                box.VScroll += (o, e) => Invalidate();
                box.TextChanged += (o, e) => Invalidate();
                box.Resize += (o, e) => Invalidate();
                box.SelectionChanged += (o, e) => Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(BackColor);
                if (_box.TextLength == 0) return;
                int line = _box.GetLineFromCharIndex(_box.GetCharIndexFromPosition(new Point(1, 1)));
                int current = _box.GetLineFromCharIndex(_box.SelectionStart);
                int h = _box.Font.Height;
                for (int guard = 0; guard < 400; guard++, line++)
                {
                    int ci = _box.GetFirstCharIndexFromLine(line);
                    if (ci < 0) break;
                    int y = _box.GetPositionFromCharIndex(ci).Y;
                    if (y > _box.Height) break;
                    if (Marks != null && Marks.TryGetValue(line + 1, out var sev))
                        using (var b = new SolidBrush(sev == GscSeverity.Error ? Theme.Danger : sev == GscSeverity.Warning ? Theme.Warning : Theme.Info))
                            e.Graphics.FillRectangle(b, 0, y + 1, Theme.S(4), h - 2);
                    TextRenderer.DrawText(e.Graphics, (line + 1).ToString(), _box.Font, new Rectangle(0, y, Width - Theme.S(10), h),
                        line == current ? _box.ForeColor : ForeColor, TextFormatFlags.Right | TextFormatFlags.NoPadding);
                }
            }
        }
    }

    /// <summary>
    /// GSC / CSC colouring as RTF - easy-to-read colours in the style of a modern code editor (one palette for a dark editor,
    /// one for a light one): control words, self / level / undefined, function names and calls, script paths, strings,
    /// numbers, comments, #directives and developer blocks each have their own colour.
    /// </summary>
    public static class GscColour
    {
        // palette slots
        public const int Plain = 0, Comment = 1, Str = 2, Num = 3, Control = 4, Builtin = 5, Directive = 6, Call = 7, PathColour = 8, Punct = 9;

        public static Color[] PaletteFor(Color background) => background.GetBrightness() < 0.5f
            ? new[] { Color.FromArgb(212, 212, 212), Color.FromArgb(106, 153, 85), Color.FromArgb(206, 145, 120), Color.FromArgb(181, 206, 168), Color.FromArgb(197, 134, 192),
                      Color.FromArgb(86, 156, 214), Color.FromArgb(197, 134, 192), Color.FromArgb(220, 220, 170), Color.FromArgb(78, 201, 176), Color.FromArgb(160, 160, 160) }
            : new[] { Color.FromArgb(31, 31, 31), Color.FromArgb(0, 128, 0), Color.FromArgb(163, 21, 21), Color.FromArgb(9, 134, 88), Color.FromArgb(175, 0, 219),
                      Color.FromArgb(0, 0, 255), Color.FromArgb(175, 0, 219), Color.FromArgb(121, 94, 38), Color.FromArgb(38, 127, 153), Color.FromArgb(90, 90, 90) };

        private static readonly HashSet<string> ControlWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "if", "else", "for", "while", "foreach", "in", "do", "switch", "case", "default", "break", "continue", "return", "wait", "waittillframeend", "thread", "childthread", "breakpoint" };
        private static readonly HashSet<string> BuiltinWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "self", "level", "game", "anim", "undefined", "true", "false" };

        public static string ToRtf(string text, Font font) => ToRtf(text, font, PaletteFor(Color.FromArgb(30, 30, 30)));

        public static string ToRtf(string text, Font font, Color[] palette)
        {
            var sb = new StringBuilder(text.Length * 2 + 256);
            sb.Append(@"{\rtf1\ansi\ansicpg1252\deff0{\fonttbl{\f0\fmodern ").Append(font.Name).Append(";}}{\\colortbl ;");
            foreach (var k in palette) sb.Append("\\red").Append(k.R).Append("\\green").Append(k.G).Append("\\blue").Append(k.B).Append(';');
            sb.Append("}\\f0\\fs").Append((int)Math.Round(font.SizeInPoints * 2)).Append(' ');
            int cur = -1;
            void Put(string s, int slot)
            {
                if (s.Length == 0) return;
                int colour = slot + 1;
                if (colour != cur) { sb.Append("\\cf").Append(colour).Append(' '); cur = colour; }
                foreach (char ch in s)
                {
                    if (ch == '\\' || ch == '{' || ch == '}') sb.Append('\\').Append(ch);
                    else if (ch == '\n') sb.Append("\\par\n");
                    else if (ch == '\r') { }
                    else if (ch == '\t') sb.Append("\\tab ");
                    else if (ch < 128) sb.Append(ch);
                    else
                    {
                        var b = CodFastFile.Latin.GetBytes(new[] { ch });
                        if (b.Length == 1 && CodFastFile.Latin.GetString(b) == ch.ToString()) sb.Append("\\'").Append(b[0].ToString("x2"));
                        else sb.Append("\\u").Append((short)ch).Append('?');
                    }
                }
            }
            int i = 0, n = text.Length;
            bool afterInclude = false;
            while (i < n)
            {
                char ch = text[i];
                if (ch == '/' && i + 1 < n && text[i + 1] == '/') { int e = text.IndexOf('\n', i); if (e < 0) e = n; Put(text.Substring(i, e - i), Comment); i = e; }
                else if (ch == '/' && i + 1 < n && text[i + 1] == '*') { int e = text.IndexOf("*/", i + 2, StringComparison.Ordinal); e = e < 0 ? n : e + 2; Put(text.Substring(i, e - i), Comment); i = e; }
                else if ((ch == '/' && i + 1 < n && text[i + 1] == '#') || (ch == '#' && i + 1 < n && text[i + 1] == '/')) { Put(text.Substring(i, 2), Directive); i += 2; }
                else if (ch == '"' || (ch == '&' && i + 1 < n && text[i + 1] == '"'))
                {
                    int e = i + (ch == '&' ? 2 : 1);
                    while (e < n && text[e] != '"' && text[e] != '\n') { if (text[e] == '\\') e++; e++; }
                    e = Math.Min(n, e + 1);
                    Put(text.Substring(i, e - i), Str); i = e;
                }
                else if (ch == '#')
                {
                    int e = i + 1; while (e < n && (char.IsLetterOrDigit(text[e]) || text[e] == '_')) e++;
                    string d = text.Substring(i, e - i);
                    Put(d, Directive); i = e;
                    afterInclude = d.Equals("#include", StringComparison.OrdinalIgnoreCase);
                }
                else if (char.IsDigit(ch) || (ch == '.' && i + 1 < n && char.IsDigit(text[i + 1])))
                {
                    int e = i; while (e < n && (char.IsLetterOrDigit(text[e]) || text[e] == '.')) e++;
                    Put(text.Substring(i, e - i), Num); i = e;
                }
                else if (char.IsLetter(ch) || ch == '_')
                {
                    int e = i; bool path = false;
                    while (e < n && (char.IsLetterOrDigit(text[e]) || text[e] == '_' || text[e] == '\\')) { if (text[e] == '\\') path = true; e++; }
                    string w = text.Substring(i, e - i);
                    int k = e; while (k < n && (text[k] == ' ' || text[k] == '\t')) k++;
                    bool calls = k < n && text[k] == '(';
                    bool pointer = i >= 2 && text[i - 1] == ':' && text[i - 2] == ':';
                    bool pathNext = k + 1 < n && text[k] == ':' && text[k + 1] == ':';
                    int slot = afterInclude || path || pathNext ? PathColour
                             : ControlWords.Contains(w) ? Control
                             : BuiltinWords.Contains(w) ? Builtin
                             : calls || pointer ? Call
                             : (i > 0 && text[i - 1] == '%') ? PathColour
                             : Plain;
                    Put(w, slot);
                    i = e;
                }
                else
                {
                    if (ch == ';' || ch == '\n') afterInclude = false;
                    int e = i + 1;
                    while (e < n && !(char.IsLetterOrDigit(text[e]) || text[e] == '_' || text[e] == '"' || text[e] == '/' || text[e] == '#' || text[e] == '&' || text[e] == ';' || text[e] == '\n' || text[e] == '.'))
                        e++;
                    if (ch == '\n') { Put("\n", Plain); i++; continue; }
                    Put(text.Substring(i, e - i), char.IsWhiteSpace(ch) ? Plain : Punct); i = e;
                }
            }
            // A RichTextBox drops the last paragraph mark from Text: one more keeps a final line break the script really has.
            if (text.EndsWith("\n", StringComparison.Ordinal)) sb.Append("\\par");
            sb.Append('}');
            return sb.ToString();
        }
    }
}
