using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace X360GameHack.Core.Services
{
    /// <summary>
    /// A named color scheme. Built-in themes ship with the app; custom ones are saved in settings.json and can be
    /// exported / imported as small JSON files (every value is validated on load - only #RRGGBB colors are accepted).
    /// </summary>
    public sealed class ThemePalette
    {
        public const int MaxCustomThemes = 40;

        public string Name { get; set; } = "Custom theme";
        public bool Light { get; set; }
        public string Window { get; set; }
        public string Sidebar { get; set; }
        public string Surface { get; set; }
        public string SurfaceHover { get; set; }
        public string Input { get; set; }
        public string Border { get; set; }
        public string BorderStrong { get; set; }
        public string Text { get; set; }
        public string TextDim { get; set; }
        public string TextFaint { get; set; }
        public string Accent { get; set; }
        public string AccentHover { get; set; }
        public string AccentPressed { get; set; }
        public string AccentSoft { get; set; }
        public string Danger { get; set; }
        public string DangerSoft { get; set; }
        public string Warning { get; set; }
        public string Info { get; set; }
        public string Success { get; set; }

        [JsonIgnore] public bool BuiltIn { get; private set; }

        /// <summary>Editable color slots, in display order: (property, friendly label).</summary>
        public static readonly (string Key, string Label)[] Slots =
        {
            ("Window", "Window background"), ("Sidebar", "Sidebar & status bar"), ("Surface", "Cards"), ("SurfaceHover", "Hover"),
            ("Input", "Inputs & lists"), ("Border", "Borders"), ("BorderStrong", "Strong borders"),
            ("Text", "Text"), ("TextDim", "Secondary text"), ("TextFaint", "Faint text"),
            ("Accent", "Accent"), ("AccentHover", "Accent hover"), ("AccentPressed", "Accent pressed"), ("AccentSoft", "Accent tint"),
            ("Danger", "Danger"), ("DangerSoft", "Danger tint"), ("Warning", "Warning"), ("Info", "Info"), ("Success", "Success"),
        };

        public Color Get(string key) => Parse((string)typeof(ThemePalette).GetProperty(key).GetValue(this)) ?? Color.Magenta;
        public void Set(string key, Color c) => typeof(ThemePalette).GetProperty(key).SetValue(this, ToHex(c));

        public ThemePalette Clone()
        {
            var p = (ThemePalette)MemberwiseClone();
            p.BuiltIn = false;
            return p;
        }

        // ------------------------------------------------------------------ built-in themes

        private static readonly Regex HexColor = new Regex("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant);
        public static IReadOnlyList<ThemePalette> BuiltIns { get; } = CreateBuiltIns();

        /// <summary>The theme a fresh install starts on.</summary>
        public const string DefaultName = "OLED Black";

        /// <summary>Built-in themes followed by the user's saved themes.</summary>
        public static IEnumerable<ThemePalette> All() => BuiltIns.Concat(AppSettings.Current.CustomThemes ?? new List<ThemePalette>());

        public static ThemePalette Find(string name) => All().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>The theme chosen in Settings (falls back to the default).</summary>
        public static ThemePalette Active() => Find(AppSettings.Current.ThemeName) ?? Find(DefaultName) ?? BuiltIns[0];

        private static List<ThemePalette> CreateBuiltIns()
        {
            var list = new List<ThemePalette>
            {
                new ThemePalette
                {
                    Name = "Xbox Green", Light = false,
                    Window = "#0E1014", Sidebar = "#13161B", Surface = "#191D23", SurfaceHover = "#21262E", Input = "#20252D",
                    Border = "#2E343E", BorderStrong = "#404854", Text = "#E7EAEF", TextDim = "#969FAC", TextFaint = "#68707D",
                    Accent = "#22A64B", AccentHover = "#2EBE5C", AccentPressed = "#1A883D", AccentSoft = "#1C3C28",
                    Danger = "#E5484D", DangerSoft = "#482024", Warning = "#F5A524", Info = "#4D94FF", Success = "#46C86E"
                },
                Generate("Midnight Blue", false, Color.FromArgb(59, 130, 246), Color.FromArgb(12, 16, 26)),
                Generate("Crimson", false, Color.FromArgb(225, 45, 70), Color.FromArgb(19, 13, 16)),
                Generate("Royal Purple", false, Color.FromArgb(139, 92, 246), Color.FromArgb(16, 13, 25)),
                Generate("Amber", false, Color.FromArgb(222, 128, 16), Color.FromArgb(19, 16, 12)),
                Generate("Teal", false, Color.FromArgb(20, 170, 160), Color.FromArgb(11, 18, 19)),
                Generate("Graphite", false, Color.FromArgb(150, 160, 175), Color.FromArgb(20, 21, 23)),
                Generate("OLED Black", false, Color.FromArgb(34, 166, 75), Color.FromArgb(0, 0, 0)),
                Generate("Arctic Light", true, Color.FromArgb(37, 99, 235), Color.FromArgb(242, 244, 247)),
                Generate("Daylight Green", true, Color.FromArgb(22, 128, 61), Color.FromArgb(243, 246, 243)),
            };
            list.AddRange(MoreBuiltIns());
            foreach (var preset in new (string Name, string Accent, string Background)[]
            {
                ("Sapphire", "#6498FF", "#0B1429"), ("Ultraviolet", "#B394FF", "#17102B"),
                ("Indigo Ink", "#A0A9FF", "#171C33"), ("Night Orchid", "#DC8FEA", "#271329"),
                ("Mulberry", "#F38EB8", "#2A1522"), ("Garnet", "#FB8187", "#25141A"),
                ("Copper", "#E9A16B", "#211811"), ("Cider", "#F1C16A", "#231B0F"),
                ("Sandstone", "#DBCA97", "#242114"), ("Moss", "#ACCB72", "#161F12"),
                ("Pine", "#70CE9C", "#0E201B"), ("Lagoon", "#5EDBCC", "#0C2227"),
                ("Ice Blue", "#9DDCFA", "#122330"), ("Storm", "#AEC0D9", "#232B36"),
                ("Carbon", "#DFE6EC", "#111315"), ("Slate Violet", "#C1ACDF", "#251F31")
            })
                list.Add(Generate(preset.Name, false, C(preset.Accent), C(preset.Background)));

            foreach (var preset in new (string Name, string Accent, string Background)[]
            {
                ("Porcelain", "#414B67", "#F5F7FA"), ("Linen", "#79613D", "#F5EFE2"),
                ("Oat", "#7C5E2A", "#F7F0DE"), ("Lemon Cream", "#765D10", "#FFF8DC"),
                ("Peach", "#9F472E", "#FFF0E7"), ("Terracotta", "#953B2B", "#F8EAE1"),
                ("Blush", "#963753", "#FBE9EE"), ("Wisteria", "#69429A", "#F2EAFB"),
                ("Periwinkle", "#4D56A6", "#ECEDFA"), ("Glacier", "#286181", "#E4F5FA"),
                ("Sea Glass", "#246E65", "#E5F4EE"), ("Sage", "#546C3B", "#EDF2E3"),
                ("Olive Paper", "#696A39", "#F2F0DE"), ("Silver", "#4C5B67", "#EDEFF2"),
                ("Soft Slate", "#405C84", "#E6EBF1")
            })
                list.Add(Generate(preset.Name, true, C(preset.Accent), C(preset.Background)));
            foreach (var p in list) p.BuiltIn = true;
            return list;
        }

        /// <summary>
        /// The second set of presets: more hues, the classic editor schemes, retro screens, paper-style light themes and two
        /// high-contrast themes. Each is generated from an accent and a background; schemes whose text is not the neutral
        /// gray of the generator get their three text colors by hand. Every one is checked for readable contrast by the tests.
        /// </summary>
        private static IEnumerable<ThemePalette> MoreBuiltIns()
        {
            // --- dark: colors
            yield return Generate("Ocean Deep", false, C("#1FB6D4"), C("#08141C"));
            yield return Generate("Forest", false, C("#6BBF59"), C("#0C1610"));
            yield return Generate("Sunset", false, C("#FF7A45"), C("#1A1210"));
            yield return Generate("Rose", false, C("#EC4899"), C("#1A1017"));
            var cyber = Generate("Cyberpunk", false, C("#FF2E97"), C("#0B091A"));
            cyber.Info = "#19F0D2"; cyber.Warning = "#FFD500";
            yield return cyber;

            // --- dark: classic schemes
            yield return Tuned("Nord", false, C("#88C0D0"), C("#242933"), "#ECEFF4", "#A9B3C3", "#7B869A");
            yield return Tuned("Dracula", false, C("#BD93F9"), C("#21222C"), "#F8F8F2", "#AEB4D0", "#7A81A8");
            yield return Tuned("Monokai", false, C("#A6E22E"), C("#1E1F1C"), "#F8F8F2", "#B3B4A8", "#80816F");
            yield return Tuned("Gruvbox Dark", false, C("#FABD2F"), C("#1D2021"), "#EBDBB2", "#BDAE93", "#928374");
            yield return Tuned("Solarized Dark", false, C("#2AA198"), C("#002B36"), "#EEE8D5", "#93A1A1", "#657B83");
            yield return Tuned("Tokyo Night", false, C("#7AA2F7"), C("#1A1B26"), "#C0CAF5", "#9AA5CE", "#565F89");

            // --- dark: retro screens
            yield return Tuned("Terminal", false, C("#33FF33"), C("#000A00"), "#B8FFB8", "#6FD06F", "#3F8F3F");
            yield return Tuned("Retro Amber", false, C("#FFB000"), C("#100A00"), "#FFD98A", "#C99A3A", "#8A6A25");

            // --- light
            var paper = Tuned("Paper Sepia", true, C("#B4531B"), C("#F4ECD8"), "#3B2F2F", "#6B5A4E", "#8F7F70");
            paper.Surface = ToHex(Mix(Color.White, C("#F4ECD8"), .35f)); paper.Input = ToHex(Mix(Color.White, C("#F4ECD8"), .2f));
            yield return paper;
            var solar = Tuned("Solarized Light", true, C("#268BD2"), C("#FDF6E3"), "#073642", "#586E75", "#7F9396");
            solar.Surface = ToHex(Mix(Color.White, C("#FDF6E3"), .4f)); solar.Input = ToHex(Mix(Color.White, C("#FDF6E3"), .25f));
            yield return solar;
            yield return Generate("Lavender Mist", true, C("#7C3AED"), C("#F3F0FA"));
            yield return Generate("Mint", true, C("#0B8A68"), C("#EEF8F4"));
            yield return Generate("Rose Quartz", true, C("#D6336C"), C("#FBF1F3"));
            yield return Generate("Sky", true, C("#0369A1"), C("#EEF5FC"));

            // --- high contrast: every edge and every letter as strong as it can be
            var hcDark = Generate("High Contrast Dark", false, C("#FFEB3B"), C("#000000"));
            hcDark.Surface = "#101010"; hcDark.SurfaceHover = "#222222"; hcDark.Input = "#000000"; hcDark.Sidebar = "#080808";
            hcDark.Border = "#8C8C8C"; hcDark.BorderStrong = "#FFFFFF";
            hcDark.Text = "#FFFFFF"; hcDark.TextDim = "#E6E6E6"; hcDark.TextFaint = "#BFBFBF";
            hcDark.AccentHover = "#FFF176"; hcDark.AccentPressed = "#FBC02D"; hcDark.AccentSoft = "#3D3A00";
            hcDark.Danger = "#FF6B6B"; hcDark.DangerSoft = "#4A1010"; hcDark.Warning = "#FFC107"; hcDark.Info = "#4FC3F7"; hcDark.Success = "#69F0AE";
            yield return hcDark;
            var hcLight = Generate("High Contrast Light", true, C("#0033CC"), C("#FFFFFF"));
            hcLight.Surface = "#FFFFFF"; hcLight.SurfaceHover = "#E6E6E6"; hcLight.Input = "#FFFFFF"; hcLight.Sidebar = "#F2F2F2";
            hcLight.Border = "#4D4D4D"; hcLight.BorderStrong = "#000000";
            hcLight.Text = "#000000"; hcLight.TextDim = "#1A1A1A"; hcLight.TextFaint = "#404040";
            hcLight.AccentHover = "#0029A3"; hcLight.AccentPressed = "#001F7A"; hcLight.AccentSoft = "#DCE6FF";
            hcLight.Danger = "#B00020"; hcLight.DangerSoft = "#FBE0E4"; hcLight.Warning = "#8A5300"; hcLight.Info = "#0047AB"; hcLight.Success = "#006B2D";
            yield return hcLight;
        }

        /// <summary>A generated palette whose three text colors are set by hand (schemes with their own text colors).</summary>
        private static ThemePalette Tuned(string name, bool light, Color accent, Color background, string text, string textDim, string textFaint)
        {
            var p = Generate(name, light, accent, background);
            p.Text = text; p.TextDim = textDim; p.TextFaint = textFaint;
            return p;
        }

        private static Color C(string hex) => Parse(hex) ?? throw new ArgumentException("Not a #RRGGBB color: " + hex);

        /// <summary>Builds a full, readable palette from a base (dark / light), an accent and a background color.</summary>
        public static ThemePalette Generate(string name, bool light, Color accent, Color background)
        {
            var p = new ThemePalette { Name = name, Light = light };
            Color bg = background;
            if (!light)
            {
                p.Window = ToHex(bg);
                p.Sidebar = ToHex(Mix(bg, Color.White, .022f));
                p.Surface = ToHex(Mix(bg, Color.White, .045f));
                p.SurfaceHover = ToHex(Mix(bg, Color.White, .08f));
                p.Input = ToHex(Mix(bg, Color.White, .075f));
                p.Border = ToHex(Mix(bg, Color.White, .135f));
                p.BorderStrong = ToHex(Mix(bg, Color.White, .21f));
                p.Text = "#E7EAEF"; p.TextDim = "#969FAC"; p.TextFaint = "#68707D";
                p.Accent = ToHex(accent);
                p.AccentHover = ToHex(Mix(accent, Color.White, .14f));
                p.AccentPressed = ToHex(Mix(accent, Color.Black, .18f));
                p.AccentSoft = ToHex(Mix(Mix(bg, Color.White, .045f), accent, .2f));
                p.Danger = "#E5484D"; p.DangerSoft = ToHex(Mix(bg, Color.FromArgb(229, 72, 77), .24f));
                p.Warning = "#F5A524"; p.Info = "#4D94FF"; p.Success = "#46C86E";
            }
            else
            {
                p.Window = ToHex(bg);
                p.Sidebar = ToHex(Mix(bg, Color.Black, .035f));
                p.Surface = "#FFFFFF";
                p.SurfaceHover = ToHex(Mix(bg, Color.Black, .05f));
                p.Input = ToHex(Mix(Color.White, bg, .55f));
                p.Border = ToHex(Mix(bg, Color.Black, .12f));
                p.BorderStrong = ToHex(Mix(bg, Color.Black, .24f));
                p.Text = "#171A1F"; p.TextDim = "#4E5662"; p.TextFaint = "#7D8591";
                p.Accent = ToHex(accent);
                p.AccentHover = ToHex(Mix(accent, Color.Black, .1f));
                p.AccentPressed = ToHex(Mix(accent, Color.Black, .22f));
                p.AccentSoft = ToHex(Mix(Color.White, accent, .14f));
                p.Danger = "#C8323C"; p.DangerSoft = ToHex(Mix(Color.White, Color.FromArgb(200, 50, 60), .12f));
                p.Warning = "#B26B00"; p.Info = "#1F63D6"; p.Success = "#15803D";
            }
            return p;
        }

        // ------------------------------------------------------------------ validation / JSON

        public static Color? Parse(string hex)
        {
            if (hex == null || !HexColor.IsMatch(hex)) return null;
            int v = int.Parse(hex.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return Color.FromArgb((v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF);
        }

        public static string ToHex(Color c) => "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");

        public static Color Mix(Color a, Color b, float t)
            => Color.FromArgb((int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));

        public static string CleanName(string name)
        {
            string n = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (n.Length > 40) n = n.Substring(0, 40).Trim();
            return n.Length == 0 ? "Custom theme" : n;
        }

        /// <summary>
        /// Repairs a palette from an untrusted source: cleans the name and replaces any missing or malformed color with
        /// the value generated from its accent and window colors. Returns false if it is unusable (no valid window/accent).
        /// </summary>
        public bool Sanitize()
        {
            Name = CleanName(Name);
            var bg = Parse(Window);
            var accent = Parse(Accent);
            if (bg == null || accent == null) return false;
            var gen = Generate(Name, Light, accent.Value, bg.Value);
            foreach (var (key, _) in Slots)
            {
                var prop = typeof(ThemePalette).GetProperty(key);
                if (Parse((string)prop.GetValue(this)) == null) prop.SetValue(this, prop.GetValue(gen));
                else prop.SetValue(this, ((string)prop.GetValue(this)).ToUpperInvariant());
            }
            return true;
        }

        public static ThemePalette FromJson(string json)
        {
            if (json == null || json.Length > 64 * 1024) throw new FormatException("Not a theme file (too large).");
            ThemePalette p;
            try
            {
                p = JsonConvert.DeserializeObject<ThemePalette>(json, new JsonSerializerSettings
                {
                    MissingMemberHandling = MissingMemberHandling.Ignore,
                    TypeNameHandling = TypeNameHandling.None,
                    MaxDepth = 4
                });
            }
            catch (JsonException) { throw new FormatException("Not a theme file (invalid JSON)."); }
            if (p == null || !p.Sanitize()) throw new FormatException("Not a theme file (it needs at least valid Window and Accent colors).");
            return p;
        }

        public string ToJson() => JsonConvert.SerializeObject(this, Formatting.Indented);

        // ------------------------------------------------------------------ contrast

        public static double Luminance(Color c)
        {
            double Lin(int v) { double s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
        }

        public static double Contrast(Color a, Color b)
        {
            double la = Luminance(a), lb = Luminance(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        /// <summary>Text color for labels drawn on top of the accent color.</summary>
        public static Color OnColor(Color fill) => Contrast(fill, Color.White) >= Contrast(fill, Color.FromArgb(18, 18, 18)) ? Color.White : Color.FromArgb(18, 18, 18);

        /// <summary>Readability problems worth telling the user about (empty when fine).</summary>
        public List<string> ContrastWarnings()
        {
            var w = new List<string>();
            void Need(string what, Color fg, Color bg, double min)
            {
                double c = Contrast(fg, bg);
                if (c < min) w.Add($"{what}: contrast {c:0.0}:1 (aim for {min:0.#}:1 or more)");
            }
            Need("Text on cards", Get("Text"), Get("Surface"), 4.5);
            Need("Text on window", Get("Text"), Get("Window"), 4.5);
            Need("Secondary text on cards", Get("TextDim"), Get("Surface"), 3.0);
            Need("Text in inputs", Get("Text"), Get("Input"), 4.5);
            Need("Accent icons on cards", Get("Accent"), Get("Surface"), 2.0);
            return w;
        }
    }
}
