using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;

namespace PickCanvas
{
    public static class FontCatalog
    {
        public const string DefaultName = "IBM Plex Sans KR";
        static readonly FontFamily bundled = new FontFamily("avares://PickCanvas/Fonts#IBM Plex Sans KR");
        public static string DefaultTextName = DefaultName;

        public static FontFamily Resolve(string family)
        {
            if (String.IsNullOrEmpty(family) || String.Equals(family, DefaultName, StringComparison.OrdinalIgnoreCase))
                return bundled;
            return IsAvailable(family) ? new FontFamily(family) : bundled;
        }

        public static bool IsAvailable(string family)
        {
            return String.IsNullOrEmpty(family)
                || String.Equals(family, DefaultName, StringComparison.OrdinalIgnoreCase)
                || FontManager.Current.SystemFonts.Any(x =>
                    String.Equals(x.Name, family, StringComparison.OrdinalIgnoreCase)
                );
        }

        public static IEnumerable<string> Names()
        {
            return new[] { DefaultName }
                .Concat(FontManager.Current.SystemFonts.Select(x => x.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase);
        }

        public static bool BundledGlyphsAvailable()
        {
            GlyphTypeface glyph;
            return FontManager.Current.TryGetGlyphTypeface(new Typeface(bundled), out glyph)
                && glyph.CharacterToGlyphMap.GetGlyph('한') != 0
                && glyph.CharacterToGlyphMap.GetGlyph('A') != 0;
        }
    }
}
