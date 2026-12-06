using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using X360GameHack.Core.Formats;
using X360GameHack.Core.Services;

namespace X360GameHack.UI.Pages
{
    public sealed class DashboardThemePage : PageBase
    {
        public override string Title => "Dashboard theme";
        public override string Subtitle => "Edit a copy of an Xbox 360 dashboard theme package.";
        public override string PageGlyph => Glyph.Image;

        private readonly XTextBox _name = new XTextBox("Theme name");
        private readonly XTextBox _settings = new XTextBox(null, true, true) { Height = Theme.S(150) };
        private readonly XCombo _slots = new XCombo { Width = Theme.S(250) };
        private readonly PictureBox _preview = new PictureBox { Height = Theme.S(230), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Theme.Input };
        private readonly Dictionary<string, byte[]> _originals = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, byte[]> _edits = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private readonly Card _wallpapers, _parameters;
        private readonly TextBlock _state;
        private string _path, _parametersPath, _originalSettings, _originalName;
        private Encoding _settingsEncoding;

        public DashboardThemePage()
        {
            _state = Note(Body, "Open a dashboard theme package to edit its wallpapers and settings.");
            _wallpapers = AddCard("Wallpapers", null, Glyph.Image);
            _name.Box.MaxLength = 127;
            Field(_wallpapers, "Theme name", _name);
            Field(_wallpapers, "Wallpaper", _slots).FillChild = null;
            _slots.SelectedIndexChanged += (s, e) => RefreshPreview();
            _wallpapers.Add(_preview);
            Buttons(_wallpapers,
                Btn("Replace wallpaper...", Glyph.Image, ReplaceWallpaper),
                Btn("Export wallpaper...", Glyph.Download, ExportWallpaper),
                Btn("Save theme copy...", Glyph.Save, SaveTheme, BtnKind.Primary));

            _parameters = AddCard("Theme settings", "Edit the source theme’s parameters.ini.", Glyph.Settings);
            _parameters.Add(_settings);
            SetReady(false);
        }

        public override void OnActivated() => LoadTheme();

        public override void OnWorkingFileChanged()
        {
            if (Visible) LoadTheme();
            else _path = null;
        }

        private void LoadTheme()
        {
            string path = WorkingFile.Has(WorkingFileKind.Package) ? WorkingFile.Path : null;
            if (path == _path && !WorkingFile.IsRefresh) return;
            _path = path;
            SetReady(false);
            _slots.Items.Clear();
            _originals.Clear();
            _edits.Clear();
            _parametersPath = null;
            _state.Text = "Open a dashboard theme package to edit its wallpapers and settings.";
            if (path == null) return;
            Run(null, "Reading dashboard theme", async () =>
            {
                var data = await Task.Run(() =>
                {
                    var head = StfsPackage.Read(path);
                    var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                    if (head.Valid && head.ContentType == 0x00030000)
                    {
                        using (var volume = StfsVolume.Open(path))
                        {
                            var expected = new HashSet<string>(new[] { "wallpaper1", "wallpaper2", "wallpaper3", "wallpaper4", "parameters.ini" }, StringComparer.OrdinalIgnoreCase);
                            foreach (var entry in volume.Entries.Where(e => !e.IsDirectory && expected.Contains(e.Path) && e.Size <= (32 << 20)))
                                files[entry.Path] = volume.ReadFile(entry);
                        }
                    }
                    return (head.DisplayName, files);
                });
                if (IsDisposed || path != _path) return;
                _originalName = _name.Text = data.DisplayName;
                _settings.Text = "";
                foreach (var item in data.files)
                {
                    if (item.Key.Equals("parameters.ini", StringComparison.OrdinalIgnoreCase))
                    {
                        _parametersPath = item.Key;
                        int preamble = item.Value.Length >= 3 && item.Value[0] == 0xEF && item.Value[1] == 0xBB && item.Value[2] == 0xBF ? 3 : 0;
                        _settingsEncoding = preamble == 3 ? new UTF8Encoding(true) : Encoding.GetEncoding(1252);
                        if (item.Value.Length >= 2 && item.Value[0] == 0xFF && item.Value[1] == 0xFE)
                        {
                            _settingsEncoding = Encoding.Unicode;
                            preamble = 2;
                        }
                        _settings.Text = _settingsEncoding.GetString(item.Value, preamble, item.Value.Length - preamble);
                        _originalSettings = _settings.Text;
                        continue;
                    }
                    _originals[item.Key] = item.Value;
                    _slots.Items.Add(item.Key);
                }
                if (_slots.Items.Count > 0) _slots.SelectedIndex = 0;
                SetReady(_slots.Items.Count > 0);
            });
        }

        private void SetReady(bool ready)
        {
            _state.Visible = !ready;
            _wallpapers.Visible = ready;
            _parameters.Visible = ready && _parametersPath != null;
        }

        private byte[] Wallpaper(string path) => _edits.TryGetValue(path, out var image) ? image : _originals[path];

        private void RefreshPreview()
        {
            _preview.Image?.Dispose();
            _preview.Image = null;
            if (!(_slots.SelectedItem is string path)) return;
            try
            {
                using (var stream = new MemoryStream(Wallpaper(path)))
                using (var image = Image.FromStream(stream)) _preview.Image = new Bitmap(image);
            }
            catch (ArgumentException) { _state.Text = "This wallpaper cannot be displayed."; _state.Visible = true; }
        }

        private void ReplaceWallpaper()
        {
            if (!(_slots.SelectedItem is string path)) return;
            string selected = PickFile("Choose a wallpaper", "Images|*.png;*.jpg;*.jpeg;*.bmp");
            if (selected == null) return;
            try
            {
                using (var template = new MemoryStream(_originals[path]))
                using (var current = Image.FromStream(template))
                using (var source = Image.FromFile(selected))
                using (var resized = new Bitmap(current.Width, current.Height))
                using (var encoded = new MemoryStream())
                {
                    using (var graphics = Graphics.FromImage(resized))
                    {
                        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        float scale = Math.Max((float)current.Width / source.Width, (float)current.Height / source.Height);
                        float width = source.Width * scale, height = source.Height * scale;
                        graphics.DrawImage(source, (current.Width - width) / 2, (current.Height - height) / 2, width, height);
                    }
                    var format = current.RawFormat;
                    if (!format.Equals(ImageFormat.Jpeg) && !format.Equals(ImageFormat.Png) && !format.Equals(ImageFormat.Bmp))
                        throw new InvalidDataException("The source wallpaper uses an unsupported image format.");
                    resized.Save(encoded, format);
                    _edits[path] = encoded.ToArray();
                }
                RefreshPreview();
            }
            catch (Exception ex) { Dlg.Error("Replace wallpaper", ex.Message); }
        }

        private void ExportWallpaper()
        {
            if (!(_slots.SelectedItem is string path)) return;
            string name;
            try
            {
                using (var stream = new MemoryStream(Wallpaper(path)))
                using (var image = Image.FromStream(stream))
                    name = path + (image.RawFormat.Equals(ImageFormat.Png) ? ".png" : image.RawFormat.Equals(ImageFormat.Bmp) ? ".bmp" : ".jpg");
                string output = PickSave("Export wallpaper", name);
                if (output != null) File.WriteAllBytes(output, Wallpaper(path));
            }
            catch (Exception ex) { Dlg.Error("Export wallpaper", ex.Message); }
        }

        private void SaveTheme()
        {
            string path = _path, name = _name.Text.Trim();
            if (string.IsNullOrEmpty(path)) return;
            if (string.IsNullOrEmpty(name)) { Dlg.Info("Dashboard theme", "Enter a theme name."); return; }
            string output = PickSave("Save dashboard theme copy", PathSafety.SafeName(name));
            if (output == null) return;
            var edits = new Dictionary<string, byte[]>(_edits, StringComparer.OrdinalIgnoreCase);
            if (_parametersPath != null && _settings.Text != _originalSettings)
                edits[_parametersPath] = _settingsEncoding.GetPreamble().Concat(_settingsEncoding.GetBytes(_settings.Text)).ToArray();
            Run(null, "Saving dashboard theme", async () =>
            {
                string changedName = name == _originalName ? null : name;
                await Task.Run(() => SaveCopy(path, output, changedName, edits));
                Log.Success("Saved and verified the dashboard theme copy: " + output);
            });
        }

        internal static void SaveCopy(string source, string output, string name, IDictionary<string, byte[]> changes)
        {
            if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a separate file for the theme copy.");
            string temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, temp);
                if (StfsPackage.Read(temp).ContentType != 0x00030000) throw new InvalidDataException("The source is not a dashboard theme.");
                StfsEditor.Update(temp, changes, null, name == null ? null : new StfsMetadata { DisplayName = name });
                if (File.Exists(output)) File.Replace(temp, output, null);
                else File.Move(temp, output);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _preview.Image?.Dispose();
            base.Dispose(disposing);
        }
    }
}
