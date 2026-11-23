namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Globalization;

/// <summary>
/// The core of the Unicode Bidirectional Algorithm (UAX #9) for ONE line of text: decides which letters run right-to-left (Arabic, Hebrew ...) and which left-to-right (Latin, digits ...),
/// as an embedding level per UTF-16 unit (even = left-to-right, odd = right-to-left). The text is NOT reordered here: <see cref="TextShaping"/> cuts the line into runs of equal level,
/// shapes each run in its own direction and puts the runs in visual order (rule L2).
///
/// Implemented: P2/P3 (paragraph direction from the first strong letter), W1-W7, N1-N2, I1-I2, L1 (trailing blanks take the paragraph direction), LRM / RLM / ALM.
/// Left out on purpose: explicit embeddings, overrides and isolates (U+202A-202E, U+2066-2069 are ignored) and paired-bracket handling (N0). Brackets are still mirrored correctly,
/// because HarfBuzz mirrors them inside right-to-left runs.
/// </summary>
internal static class TextBidi
{
    internal enum BidiClass : byte
    {
        L,   // strong left-to-right
        R,   // strong right-to-left (Hebrew ...)
        AL,  // strong right-to-left Arabic letter
        EN,  // european number
        ES,  // european separator (+ -)
        ET,  // european terminator (# $ %)
        AN,  // arabic number
        CS,  // common separator (, . / :)
        NSM, // non-spacing mark
        BN,  // boundary neutral (zero width joiners ...)
        S,   // segment separator (tab)
        WS,  // white space
        ON,  // other neutral
    }

    private static bool IsAl(int cp) =>
        (cp >= 0x0600 && cp <= 0x07BF) || (cp >= 0x0860 && cp <= 0x08FF) || (cp >= 0xFB50 && cp <= 0xFDFF) ||
        (cp >= 0xFE70 && cp <= 0xFEFF) || (cp >= 0x1EE00 && cp <= 0x1EEFF);

    private static bool IsR(int cp) =>
        (cp >= 0x0590 && cp <= 0x05FF) || (cp >= 0x07C0 && cp <= 0x085F) || (cp >= 0xFB1D && cp <= 0xFB4F) ||
        (cp >= 0x10800 && cp <= 0x10FFF) || (cp >= 0x1E800 && cp <= 0x1EDFF) || (cp >= 0x1EF00 && cp <= 0x1EFFF);

    /// <summary>The bidirectional class of a code point (a compact approximation of the Unicode data table).</summary>
    internal static BidiClass ClassOf(int cp)
    {
        if (cp < 0x80)
        {
            if (cp >= '0' && cp <= '9')
                return BidiClass.EN;
            switch (cp)
            {
                case '+':
                case '-':
                    return BidiClass.ES;
                case '#':
                case '$':
                case '%':
                    return BidiClass.ET;
                case ',':
                case '.':
                case '/':
                case ':':
                    return BidiClass.CS;
                case '\t':
                    return BidiClass.S;
                case ' ':
                    return BidiClass.WS;
            }
            if (cp < 0x20 || cp == 0x7F)
                return BidiClass.BN;
            int lower = cp | 0x20;
            return lower >= 'a' && lower <= 'z' ? BidiClass.L : BidiClass.ON;
        }

        switch (cp)
        {
            case 0x200E: return BidiClass.L;  // LRM
            case 0x200F: return BidiClass.R;  // RLM
            case 0x061C: return BidiClass.AL; // ALM
            case 0x00A0:
            case 0x202F:
            case 0x2044:
            case 0x060C:
                return BidiClass.CS;
            case 0x00AD:
            case 0x200B:
            case 0x200C: // ZWNJ
            case 0x200D: // ZWJ
            case 0x2060:
            case 0xFEFF:
                return BidiClass.BN;
            case 0x2212:
            case 0x207A:
            case 0x207B:
            case 0x208A:
            case 0x208B:
                return BidiClass.ES;
            case 0x066A:
            case 0x00B0:
            case 0x00B1:
                return BidiClass.ET;
            case 0x066B:
            case 0x066C:
            case 0x06DD:
            case 0x08E2:
                return BidiClass.AN;
            case 0xFD3E:
            case 0xFD3F:
                return BidiClass.ON;
        }

        if (cp < 0xA0)
            return BidiClass.BN; // C1 controls
        if ((cp >= 0x202A && cp <= 0x202E) || (cp >= 0x2061 && cp <= 0x2064) || (cp >= 0x2066 && cp <= 0x2069))
            return BidiClass.BN; // explicit embeddings / isolates: ignored (see the class comment)
        if ((cp >= 0x0600 && cp <= 0x0605) || (cp >= 0x0660 && cp <= 0x0669) || (cp >= 0x10E60 && cp <= 0x10E7E))
            return BidiClass.AN;
        if (cp >= 0x06F0 && cp <= 0x06F9)
            return BidiClass.EN; // extended Arabic-Indic digits
        if (cp >= 0x2030 && cp <= 0x2034)
            return BidiClass.ET;

        UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(cp);
        if (cat == UnicodeCategory.NonSpacingMark || cat == UnicodeCategory.EnclosingMark)
            return BidiClass.NSM;
        if (IsAl(cp))
            return BidiClass.AL;
        if (IsR(cp))
            return BidiClass.R;

        switch (cat)
        {
            case UnicodeCategory.SpaceSeparator:
            case UnicodeCategory.LineSeparator:
            case UnicodeCategory.ParagraphSeparator:
                return BidiClass.WS;
            case UnicodeCategory.CurrencySymbol:
                return BidiClass.ET;
            case UnicodeCategory.UppercaseLetter:
            case UnicodeCategory.LowercaseLetter:
            case UnicodeCategory.TitlecaseLetter:
            case UnicodeCategory.ModifierLetter:
            case UnicodeCategory.OtherLetter:
            case UnicodeCategory.SpacingCombiningMark:
            case UnicodeCategory.DecimalDigitNumber:
            case UnicodeCategory.LetterNumber:
                return BidiClass.L;
            case UnicodeCategory.Control:
            case UnicodeCategory.Format:
                return BidiClass.BN;
            default:
                return BidiClass.ON;
        }
    }

    private static bool IsNeutral(BidiClass c) => c == BidiClass.S || c == BidiClass.WS || c == BidiClass.ON;

    private static BidiClass Strong(BidiClass c) => c == BidiClass.L ? BidiClass.L : BidiClass.R; // R, EN and AN count as right-to-left for N1

    /// <summary>
    /// Embedding level of every UTF-16 unit of <paramref name="text"/> (one line, no line breaks).
    /// <paramref name="paragraphRtl"/>: the line's own direction (the first strong letter decides, left-to-right when there is none).
    /// <paramref name="original"/>: the unmodified class of every unit, for callers that need it (script runs).
    /// </summary>
    internal static byte[] ResolveLevels(string text, out bool paragraphRtl, out BidiClass[] original)
    {
        int n = text.Length;
        original = new BidiClass[n];
        for (int i = 0; i < n; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < n && char.IsLowSurrogate(text[i + 1]))
            {
                BidiClass k = ClassOf(char.ConvertToUtf32(c, text[i + 1]));
                original[i] = k;
                original[i + 1] = k;
                i++;
            }
            else
            {
                original[i] = ClassOf(c);
            }
        }

        // P2 / P3: the first strong letter gives the paragraph direction
        int para = 0;
        for (int i = 0; i < n; i++)
        {
            if (original[i] == BidiClass.L)
                break;
            if (original[i] == BidiClass.R || original[i] == BidiClass.AL)
            {
                para = 1;
                break;
            }
        }
        paragraphRtl = para == 1;
        BidiClass sor = para == 1 ? BidiClass.R : BidiClass.L;

        BidiClass[] t = (BidiClass[])original.Clone();

        // W1: marks (and zero width joiners) take the class of the letter before them
        for (int i = 0; i < n; i++)
        {
            if (t[i] == BidiClass.NSM || t[i] == BidiClass.BN)
                t[i] = i == 0 ? sor : t[i - 1];
        }

        // W2: european numbers after an Arabic letter are Arabic numbers
        BidiClass lastStrong = sor;
        for (int i = 0; i < n; i++)
        {
            if (t[i] == BidiClass.L || t[i] == BidiClass.R || t[i] == BidiClass.AL)
                lastStrong = t[i];
            else if (t[i] == BidiClass.EN && lastStrong == BidiClass.AL)
                t[i] = BidiClass.AN;
        }

        // W3: Arabic letters are plain right-to-left from here on
        for (int i = 0; i < n; i++)
        {
            if (t[i] == BidiClass.AL)
                t[i] = BidiClass.R;
        }

        // W4: a single separator between two numbers of the same kind joins them
        for (int i = 1; i < n - 1; i++)
        {
            if (t[i] == BidiClass.ES && t[i - 1] == BidiClass.EN && t[i + 1] == BidiClass.EN)
                t[i] = BidiClass.EN;
            else if (t[i] == BidiClass.CS && t[i - 1] == BidiClass.EN && t[i + 1] == BidiClass.EN)
                t[i] = BidiClass.EN;
            else if (t[i] == BidiClass.CS && t[i - 1] == BidiClass.AN && t[i + 1] == BidiClass.AN)
                t[i] = BidiClass.AN;
        }

        // W5: terminators next to a european number become part of it (the % of 50%)
        for (int i = 0; i < n;)
        {
            if (t[i] != BidiClass.ET)
            {
                i++;
                continue;
            }
            int j = i;
            while (j + 1 < n && t[j + 1] == BidiClass.ET)
                j++;
            bool next = (i > 0 && t[i - 1] == BidiClass.EN) || (j + 1 < n && t[j + 1] == BidiClass.EN);
            if (next)
            {
                for (int k = i; k <= j; k++)
                    t[k] = BidiClass.EN;
            }
            i = j + 1;
        }

        // W6: separators and terminators left over are neutral
        for (int i = 0; i < n; i++)
        {
            if (t[i] == BidiClass.ES || t[i] == BidiClass.ET || t[i] == BidiClass.CS)
                t[i] = BidiClass.ON;
        }

        // W7: european numbers after a left-to-right letter are left-to-right
        lastStrong = sor;
        for (int i = 0; i < n; i++)
        {
            if (t[i] == BidiClass.L || t[i] == BidiClass.R)
                lastStrong = t[i];
            else if (t[i] == BidiClass.EN && lastStrong == BidiClass.L)
                t[i] = BidiClass.L;
        }

        // N1 / N2: neutrals between letters of one direction take it, otherwise the paragraph's
        for (int i = 0; i < n;)
        {
            if (!IsNeutral(t[i]))
            {
                i++;
                continue;
            }
            int j = i;
            while (j + 1 < n && IsNeutral(t[j + 1]))
                j++;
            BidiClass before = i == 0 ? sor : Strong(t[i - 1]);
            BidiClass after = j == n - 1 ? sor : Strong(t[j + 1]);
            BidiClass resolved = before == after ? before : sor;
            for (int k = i; k <= j; k++)
                t[k] = resolved;
            i = j + 1;
        }

        // I1 / I2: classes to levels
        byte[] levels = new byte[n];
        for (int i = 0; i < n; i++)
        {
            if (para == 0)
                levels[i] = t[i] == BidiClass.L ? (byte)0 : t[i] == BidiClass.R ? (byte)1 : (byte)2;
            else
                levels[i] = t[i] == BidiClass.R ? (byte)1 : (byte)2;
        }

        // L1: tabs, and the blanks in front of a tab or at the end of the line, take the paragraph's level
        bool resetting = true;
        for (int i = n - 1; i >= 0; i--)
        {
            BidiClass o = original[i];
            if (o == BidiClass.WS || o == BidiClass.BN)
            {
                if (resetting)
                    levels[i] = (byte)para;
            }
            else if (o == BidiClass.S)
            {
                levels[i] = (byte)para;
                resetting = true;
            }
            else
            {
                resetting = false;
            }
        }

        return levels;
    }
}
