using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace X360GameHack.Core.Services
{
    internal static class UiLanguage
    {
        private static readonly string[] Codes = { "en", "fr", "it", "de", "es", "ja", "ru", "pt", "zh-Hans" };
        private static readonly string[] Names = { "English", "Français", "Italiano", "Deutsch", "Español", "日本語", "Русский", "Português", "简体中文" };
        private static readonly Lazy<Dictionary<string, string[]>> Catalog = new Lazy<Dictionary<string, string[]>>(ReadCatalog);

        public static IReadOnlyList<string> Choices => Names;
        public static string CodeAt(int index) => Codes[index];
        public static int IndexOf(string code) => Math.Max(0, Array.FindIndex(Codes, c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)));

        public static string Text(string english)
        {
            if (string.IsNullOrEmpty(english)) return english;
            int language = IndexOf(AppSettings.Current.LanguageCode);
            if (language == 0 || !Catalog.Value.TryGetValue(english, out var row) || string.IsNullOrEmpty(row[language]))
                return english;
            return row[language];
        }

        public static string Format(string english, params object[] values)
            => string.Format(CultureInfo.GetCultureInfo(CodeAt(IndexOf(AppSettings.Current.LanguageCode))), Text(english), values);

        private static Dictionary<string, string[]> ReadCatalog()
        {
            var entries = new Dictionary<string, string[]>(StringComparer.Ordinal);
            using (var stream = typeof(UiLanguage).Assembly.GetManifestResourceStream("X360GameHack.Translations.tsv"))
            {
                if (stream == null) return entries;
                using (var reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        var row = line.Split('\t');
                        if (row.Length == Codes.Length && row[0].Length > 0)
                        {
                            for (int i = 0; i < row.Length; i++)
                                if (row[i].IndexOf("\\n", StringComparison.Ordinal) >= 0)
                                    row[i] = row[i].Replace("\\n", "\n");
                            entries[row[0]] = row;
                        }
                        else Log.Warn("Invalid translation catalog row: " + row[0]);
                    }
                }
            }
            return entries;
        }
    }
}
