using System.Text;

namespace NeolithSharp.Core;

/// <summary>
/// Extended grapheme cluster segmentation (UAX #29) over a UTF-8 LPC string.
/// FluffOS indexes and measures strings in grapheme clusters, not bytes, so
/// every consumer (strlen, s[i], s[i] = c, ranges) must agree on the same
/// boundaries. A cluster records its starting byte offset and its first
/// code point (what s[i] yields).
/// </summary>
public static class Graphemes
{
    public readonly struct Cluster
    {
        public readonly int ByteOffset;
        public readonly int ByteLength;
        public readonly int FirstCodepoint;
        public Cluster(int off, int len, int cp) { ByteOffset = off; ByteLength = len; FirstCodepoint = cp; }
    }

    public static List<Cluster> Split(byte[] bytes)
    {
        // Decode all code points with byte offsets first.
        var cps = new List<int>();
        var offs = new List<int>();
        int i = 0;
        while (i < bytes.Length) { offs.Add(i); cps.Add(Decode(bytes, ref i)); }
        var list = new List<Cluster>();
        int startIdx = 0;
        for (int k = 1; k <= cps.Count; k++)
        {
            if (k == cps.Count || IsBreak(cps, startIdx, k))
            {
                int start = offs[startIdx];
                int end = k < cps.Count ? offs[k] : bytes.Length;
                list.Add(new Cluster(start, end - start, cps[startIdx]));
                startIdx = k;
            }
        }
        return list;
    }

    static bool IsBreak(List<int> cps, int clusterStart, int k)
    {
        int prev = cps[k - 1], next = cps[k];
        if (prev == 0x0D && next == 0x0A) return false;                    // GB3
        if (IsControl(prev) || prev == 0x0D || prev == 0x0A) return true; // GB4
        if (IsControl(next) || next == 0x0D || next == 0x0A) return true; // GB5
        // Hangul syllable sequences GB6-GB8
        int pc = HangulClass(prev), nc = HangulClass(next);
        if (pc == 1 && (nc == 1 || nc == 2 || nc == 4 || nc == 5)) return false;
        if ((pc == 4 || pc == 2) && (nc == 2 || nc == 3)) return false;
        if ((pc == 5 || pc == 3) && nc == 3) return false;
        if (IsExtend(next) || next == 0x200D) return false;               // GB9
        if (IsSpacingMark(next)) return false;                             // GB9a
        if (IsPrepend(prev)) return false;                                 // GB9b
        if (prev == 0x200D && IsExtendedPictographic(next))                // GB11
        {
            // Extended_Pictographic Extend* ZWJ x Extended_Pictographic
            int j = k - 2;
            while (j >= clusterStart && IsExtend(cps[j])) j--;
            if (j >= clusterStart && IsExtendedPictographic(cps[j])) return false;
        }
        if (IsRegional(prev) && IsRegional(next))                          // GB12/13
        {
            int count = 0;
            for (int j = k - 1; j >= clusterStart && IsRegional(cps[j]); j--) count++;
            if (count % 2 == 1) return false;
        }
        return true;
    }

    static bool IsControl(int cp) =>
        cp < 0x20 || (cp >= 0x7F && cp < 0xA0) || cp == 0x2028 || cp == 0x2029 || cp == 0xFEFF;

    static int HangulClass(int cp)
    {
        if (cp >= 0x1100 && cp <= 0x115F || cp >= 0xA960 && cp <= 0xA97C) return 1; // L
        if (cp >= 0x1160 && cp <= 0x11FF || cp >= 0xD7B0 && cp <= 0xD7C6) return 2; // V (approx)
        if (cp >= 0x11A8 && cp <= 0x11FF || cp >= 0xD7FB && cp <= 0xD7FF) return 3; // T
        if (cp >= 0xAC00 && cp <= 0xD7A3) return (cp - 0xAC00) % 28 == 0 ? 4 : 5;    // LV / LVT
        return 0;
    }

    static bool IsRegional(int cp) => cp >= 0x1F1E6 && cp <= 0x1F1FF;

    static bool IsExtendedPictographic(int cp) =>
        (cp >= 0x1F000 && cp <= 0x1FAFF) || (cp >= 0x2600 && cp <= 0x27BF) ||
        cp == 0x203C || cp == 0x2049 || cp == 0x2122 || cp == 0x2139 ||
        (cp >= 0x2194 && cp <= 0x2199) || cp == 0x21A9 || cp == 0x21AA ||
        cp == 0x231A || cp == 0x231B || cp == 0x2328 || cp == 0x23CF ||
        (cp >= 0x23E9 && cp <= 0x23F3) || (cp >= 0x23F8 && cp <= 0x23FA) ||
        cp == 0x24C2 || cp == 0x25AA || cp == 0x25AB || cp == 0x25B6 || cp == 0x25C0 ||
        (cp >= 0x25FB && cp <= 0x25FE) || (cp >= 0x2934 && cp <= 0x2935) ||
        (cp >= 0x2B05 && cp <= 0x2B07) || cp == 0x2B1B || cp == 0x2B1C || cp == 0x2B50 ||
        cp == 0x2B55 || cp == 0x3030 || cp == 0x303D || cp == 0x3297 || cp == 0x3299;

    static bool IsPrepend(int cp) =>
        (cp >= 0x0600 && cp <= 0x0605) || cp == 0x06DD || cp == 0x070F || cp == 0x08E2 ||
        cp == 0x0D4E || cp == 0x110BD || cp == 0x110CD ||
        (cp >= 0x111C0 && cp <= 0x111C5) || cp == 0x111C9 || cp == 0x111CC ||
        (cp >= 0x10A06 && cp <= 0x10A0B) || cp == 0x10A15 ||
        (cp >= 0x10A38 && cp <= 0x10A3A) || cp == 0x10A3F || cp == 0x10AE5 || cp == 0x10AE6 ||
        cp == 0x11001 || (cp >= 0x110B9 && cp <= 0x110BA) ||
        (cp >= 0x111B2 && cp <= 0x111B5) || cp == 0x111BF;

    static System.Globalization.UnicodeCategory Category(int cp)
    {
        try { return Rune.GetUnicodeCategory(new Rune(cp)); }
        catch { return System.Globalization.UnicodeCategory.OtherNotAssigned; }
    }

    static bool IsSpacingMark(int cp)
    {
        if (cp == 0x0E33 || cp == 0x0EB3) return true;
        if (cp == 0x0E32 || cp == 0x0EB2) return false;
        return Category(cp) == System.Globalization.UnicodeCategory.SpacingCombiningMark;
    }

    static bool IsExtend(int cp)
    {
        if (cp == 0x200C || (cp >= 0x1F3FB && cp <= 0x1F3FF)) return true;
        if ((cp >= 0xFE00 && cp <= 0xFE0F) || (cp >= 0xE0100 && cp <= 0xE01EF)) return true;
        var cat = Category(cp);
        return cat == System.Globalization.UnicodeCategory.NonSpacingMark ||
               cat == System.Globalization.UnicodeCategory.EnclosingMark;
    }

    /// <summary>All code points in a UTF-8 byte string (invalid bytes decode as-is).</summary>
    public static List<int> Codepoints(byte[] bytes)
    {
        var list = new List<int>();
        int i = 0;
        while (i < bytes.Length) list.Add(Decode(bytes, ref i));
        return list;
    }

    /// <summary>
    /// Display-column width of a string (FluffOS strwidth()/terminal_colour
    /// wrap): control and combining code points are 0, East Asian wide and
    /// emoji-presentation code points are 2, the rest 1. A code point joined
    /// by ZWJ adds nothing (the whole ZWJ cluster is one glyph), and a pair
    /// of regional indicators is one flag of width 2.
    /// </summary>
    public static int DisplayWidth(byte[] bytes) => DisplayWidth(Codepoints(bytes));

    public static int DisplayWidth(string text)
    {
        var cps = new List<int>();
        for (int i = 0; i < text.Length; i++)
        {
            int cp = char.ConvertToUtf32(text, i);
            if (cp > 0xFFFF) i++;
            cps.Add(cp);
        }
        return DisplayWidth(cps);
    }

    static int DisplayWidth(List<int> cps)
    {
        int width = 0;
        bool afterZwj = false, prevRegional = false;
        foreach (int cp in cps)
        {
            if (cp == 0x200D) { afterZwj = true; prevRegional = false; continue; }
            bool regional = cp >= 0x1F1E6 && cp <= 0x1F1FF;
            if (afterZwj) { /* joined into the previous glyph */ }
            else if (regional && prevRegional) { /* second half of a flag */ }
            else width += CodepointWidth(cp);
            afterZwj = false;
            prevRegional = regional && !prevRegional;
        }
        return width;
    }

    public static int CodepointWidth(int cp)
    {
        if (cp == 0) return 0;
        if (cp < 0x20 || (cp >= 0x7F && cp < 0xA0)) return 0;          // control
        if (cp < 0x300) return 1;
        // Combining marks, variation selectors, emoji modifiers, joiners.
        if ((cp >= 0x0300 && cp <= 0x036F) || (cp >= 0x0483 && cp <= 0x0489) ||
            (cp >= 0x0591 && cp <= 0x05BD) || cp == 0x05BF ||
            (cp >= 0x05C1 && cp <= 0x05C2) || (cp >= 0x05C4 && cp <= 0x05C7) ||
            (cp >= 0x0610 && cp <= 0x061A) || (cp >= 0x064B && cp <= 0x065F) ||
            cp == 0x0670 || (cp >= 0x06D6 && cp <= 0x06DC) ||
            (cp >= 0x0E31 && cp <= 0x0E3A) || (cp >= 0x0E47 && cp <= 0x0E4E) ||
            (cp >= 0x1AB0 && cp <= 0x1AFF) || (cp >= 0x1DC0 && cp <= 0x1DFF) ||
            (cp >= 0x20D0 && cp <= 0x20FF) || (cp >= 0xFE00 && cp <= 0xFE0F) ||
            (cp >= 0xFE20 && cp <= 0xFE2F) || cp == 0xFEFF ||
            (cp >= 0x1F3FB && cp <= 0x1F3FF) ||                          // skin tones
            (cp >= 0xE0100 && cp <= 0xE01EF) ||                          // variation selectors supplement
            cp == 0x200B || cp == 0x200C || cp == 0x200D || cp == 0x00AD)
            return 0;
        // East Asian wide/fullwidth and emoji presentation.
        if ((cp >= 0x1100 && cp <= 0x115F) ||                            // Hangul Jamo
            (cp >= 0x2E80 && cp <= 0x303E) || (cp >= 0x3040 && cp <= 0xA4CF) ||
            (cp >= 0xAC00 && cp <= 0xD7A3) ||                            // Hangul syllables
            (cp >= 0xF900 && cp <= 0xFAFF) ||                            // CJK compat ideographs
            (cp >= 0xFE10 && cp <= 0xFE19) || (cp >= 0xFE30 && cp <= 0xFE6F) ||
            (cp >= 0xFF00 && cp <= 0xFF60) || (cp >= 0xFFE0 && cp <= 0xFFE6) ||
            (cp >= 0x16FE0 && cp <= 0x16FE4) || (cp >= 0x17000 && cp <= 0x187F7) ||
            (cp >= 0x18800 && cp <= 0x18CD5) ||
            (cp >= 0x1B000 && cp <= 0x1B152) || (cp >= 0x1B164 && cp <= 0x1B167) ||
            (cp >= 0x1B170 && cp <= 0x1B2FB) ||
            (cp >= 0x1F000 && cp <= 0x1FAFF) ||                          // emoji blocks
            (cp >= 0x20000 && cp <= 0x2FFFD) || (cp >= 0x30000 && cp <= 0x3FFFD))
            return 2;
        return 1;
    }

    static int Decode(byte[] b, ref int i)
    {
        byte c = b[i];
        if (c < 0x80) { i++; return c; }
        int len = c >= 0xF0 ? 4 : c >= 0xE0 ? 3 : c >= 0xC0 ? 2 : 1;
        if (i + len > b.Length) len = b.Length - i;
        var s = Encoding.UTF8.GetString(b, i, len);
        i += len;
        return s.Length > 0 ? char.ConvertToUtf32(s, 0) : 0;
    }
}
