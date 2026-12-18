#nullable disable
using System;
using System.Globalization;
using System.Text;

// The culture-taking / (string,int) / static-and-provider Char & String overloads
// that a real game (Thrive) reaches. dn2cpp is invariant-only, so every
// culture-taking form is exercised with CultureInfo.InvariantCulture and must diff
// exactly vs real .NET. Inputs stay in the ASCII + Latin-1 range where the
// invariant simple case fold and the host culture agree, so the diff is stable.
// Char / string results are printed as 4-hex-digit code units and hex dumps to
// keep stdout ASCII-safe.
namespace CultureInvariantOverloadsSubset;

class Program
{
    static string Dump(string s)
    {
        if (s is null)
            return "<null>";
        string r = "n=" + s.Length + " [";
        for (int i = 0; i < s.Length; i++)
        {
            if (i != 0) r = r + " ";
            r = r + ((int)s[i]).ToString("X4");
        }
        return r + "]";
    }

    static string H(char c) => ((int)c).ToString("X4");

    internal static void __GateEntry()
    {
        CultureInfo inv = CultureInfo.InvariantCulture;

        Console.WriteLine("-- String.ToLower/ToUpper(CultureInfo) --");
        foreach (string s in new[] { "Café Déjà 42", "ABCxyz", "MiXeD Àçø" })
        {
            Console.WriteLine(Dump(s.ToLower(inv)));
            Console.WriteLine(Dump(s.ToUpper(inv)));
        }

        Console.WriteLine("-- String.ToString(IFormatProvider) --");
        string self = "identity 123";
        Console.WriteLine(self.ToString(inv));
        Console.WriteLine(object.ReferenceEquals(self, self.ToString(inv)));

        Console.WriteLine("-- String.GetHashCode(span, StringComparison) --");
        // Ordinal and OrdinalIgnoreCase only. Values are non-deterministic across
        // runtimes, so assert the equalities dn2cpp guarantees, not the raw numbers:
        // an equal span hashes equally; OrdinalIgnoreCase folds case.
        string a = "HelloWorld";
        string b = "helloworld";
        ReadOnlySpan<char> sa = a.AsSpan();
        ReadOnlySpan<char> sb = b.AsSpan();
        int hOrdA = string.GetHashCode(sa, StringComparison.Ordinal);
        int hOrdA2 = string.GetHashCode(a.AsSpan(), StringComparison.Ordinal);
        int hOrdB = string.GetHashCode(sb, StringComparison.Ordinal);
        int hOicA = string.GetHashCode(sa, StringComparison.OrdinalIgnoreCase);
        int hOicB = string.GetHashCode(sb, StringComparison.OrdinalIgnoreCase);
        Console.WriteLine("ord equal-self: " + (hOrdA == hOrdA2));
        Console.WriteLine("ord case-differs: " + (hOrdA != hOrdB));
        Console.WriteLine("oic case-folds: " + (hOicA == hOicB));

        // NOTE: String.TryGetSpan(int, int, out ReadOnlySpan<char>) is also mapped
        // (an internal CoreLib helper Thrive reaches transitively), but it cannot be
        // exercised here: it is internal (no managed caller can name it) and every
        // public route to its only callers — CompareInfo.Compare/IndexOf/LastIndexOf
        // and Ordinal.IndexOf — is intercepted by dn2cpp before the real body
        // transpiles, so a diffing section could neither reach it nor (being ICU-backed
        // culture comparison) diff exactly against real .NET. Its correctness rides on
        // the inline implementation's documented semantics, verified by review.

        Console.WriteLine("-- Char.ToLower/ToUpper(char, CultureInfo) --");
        foreach (char c in new[] { 'a', 'Z', '5', 'é', 'É', 'à', 'ç' })
        {
            Console.WriteLine(H(c)
                + " lo=" + H(char.ToLower(c, inv))
                + " up=" + H(char.ToUpper(c, inv)));
        }

        Console.WriteLine("-- Char.IsUpper/IsWhiteSpace/IsDigit(string, int) --");
        string probe = "A b9\tZ";
        for (int i = 0; i < probe.Length; i++)
        {
            Console.WriteLine(i
                + " up=" + char.IsUpper(probe, i)
                + " ws=" + char.IsWhiteSpace(probe, i)
                + " dg=" + char.IsDigit(probe, i));
        }

        Console.WriteLine("-- Char.ToString(char) static + ToString(IFormatProvider) --");
        Console.WriteLine(char.ToString('Q'));
        Console.WriteLine(char.ToString('é'));
        char inst = 'Z';
        Console.WriteLine(inst.ToString(inv));

        Console.WriteLine("-- Char.TryParse(string, out char) --");
        PrintTryParse("Q");
        PrintTryParse("é");
        PrintTryParse("");
        PrintTryParse("ab");
        PrintTryParse(null);

        Console.WriteLine("-- TextInfo.ToUpper(string) --");
        Console.WriteLine(Dump(inv.TextInfo.ToUpper("Café Déjà 42")));
        Console.WriteLine(Dump(inv.TextInfo.ToUpper("abc")));
    }

    internal static void RunTitleCase()
    {
        var text = CultureInfo.InvariantCulture.TextInfo;

        Console.WriteLine("== Invariant TextInfo.ToTitleCase ==");
        Console.WriteLine("words=" + text.ToTitleCase("hELLo USA"));
        // The ASCII apostrophe and the curly quotation mark break words differently.
        Console.WriteLine("apostrophes=" + Dump(text.ToTitleCase("o'NEILL o\u2019NEILL")));
        Console.WriteLine("title letter=" + Dump(text.ToTitleCase("\u01C6uro")));
        Console.WriteLine("supplementary=" + Dump(text.ToTitleCase("\U00010428EST a\U00010400")));
        Console.WriteLine("invariant i=" + Dump(text.ToTitleCase("\u0131ST b\u0130g")));
        Console.WriteLine("empty=" + Dump(text.ToTitleCase("")));
        try
        {
            _ = text.ToTitleCase(null);
            Console.WriteLine("null accepted");
        }
        catch (ArgumentNullException e)
        {
            Console.WriteLine("null=" + e.ParamName);
        }

        Func<string, string> bound = text.ToTitleCase;
        Console.WriteLine("method group=" + bound("good USA"));
        Console.WriteLine("TextInfo titlecase end");
    }

    internal static void RunTextInfoModel()
    {
        Console.WriteLine("== TextInfo object and casing ==");
        var culture = new CultureInfo("", false);
        var text = culture.TextInfo;
        var other = new CultureInfo("", false).TextInfo;
        var inv = CultureInfo.InvariantCulture.TextInfo;
        Console.WriteLine($"identity={ReferenceEquals(text, culture.TextInfo)}/{ReferenceEquals(text, other)}");
        Console.WriteLine($"invariant={inv.CultureName}/{inv.LCID}/{inv.ANSICodePage}/{inv.OEMCodePage}"
            + $"/{inv.MacCodePage}/{inv.EBCDICCodePage}/{inv.IsRightToLeft}/{inv.IsReadOnly}");
        text.ListSeparator = "|";
        var clone = (TextInfo)((ICloneable)text).Clone();
        var readOnly = TextInfo.ReadOnly(text);
        var cultureClone = (CultureInfo)culture.Clone();
        var cultureReadOnly = CultureInfo.ReadOnly(culture);
        text.ListSeparator = "+";
        Console.WriteLine($"separators={text.ListSeparator}:{other.ListSeparator}:{clone.ListSeparator}:{readOnly.ListSeparator}"
            + $":{cultureClone.TextInfo.ListSeparator}:{cultureReadOnly.TextInfo.ListSeparator}");
        Console.WriteLine($"read-only={ReferenceEquals(readOnly, TextInfo.ReadOnly(readOnly))}/{clone.IsReadOnly}"
            + $"/{cultureClone.TextInfo.IsReadOnly}/{cultureReadOnly.TextInfo.IsReadOnly}");
        try { readOnly.ListSeparator = null; }
        catch (ArgumentNullException e) { Console.WriteLine("separator null=" + e.ParamName); }
        try { readOnly.ListSeparator = ";"; }
        catch (InvalidOperationException) { Console.WriteLine("separator read-only"); }

        Console.WriteLine("upper=" + Dump(inv.ToUpper("a\U00010428\uD801x")));
        Console.WriteLine("lower=" + Dump(inv.ToLower("A\U00010400\uDC28Y")));
        Console.WriteLine($"char={H(inv.ToUpper('\u0131'))}/{H(inv.ToLower('\u0130'))}");
        Console.WriteLine($"rune={Rune.ToUpper(new Rune(0x10428), CultureInfo.InvariantCulture).Value}"
            + $"/{Rune.ToLower(new Rune(0x10400), CultureInfo.InvariantCulture).Value}");
        Func<Rune, Rune> lowerRune = inv.ToLower;
        Console.WriteLine($"textinfo rune={inv.ToUpper(new Rune(0x10428)).Value}:"
            + $"{lowerRune(new Rune(0x10400)).Value}:{lowerRune(new Rune('A')).Value}");
        try { _ = inv.ToLower((string)null); }
        catch (ArgumentNullException e) { Console.WriteLine("lower null=" + e.ParamName); }
        try { _ = inv.ToUpper((string)null); }
        catch (ArgumentNullException e) { Console.WriteLine("upper null=" + e.ParamName); }
        Console.WriteLine("TextInfo object and casing end");
    }

    internal static void RunNamedTextInfo()
    {
        var text = new CultureInfo("tr-TR", false).TextInfo;
        try { _ = text.ToTitleCase("istanbul"); }
        catch (PlatformNotSupportedException) { Console.WriteLine("named culture=PlatformNotSupportedException"); }
        try { _ = text.ToUpper('i'); }
        catch (PlatformNotSupportedException) { Console.WriteLine("named upper refused"); }
        try { _ = text.ToLower("I"); }
        catch (PlatformNotSupportedException) { Console.WriteLine("named lower refused"); }
        try { _ = text.ToUpper(new Rune('i')); }
        catch (PlatformNotSupportedException) { Console.WriteLine("named rune refused"); }
        try { _ = text.ListSeparator; }
        catch (PlatformNotSupportedException) { Console.WriteLine("named default separator refused"); }
        text.ListSeparator = "|";
        Console.WriteLine($"named identity={text.CultureName}/{text.LCID}/{text.ListSeparator}");
    }

    static void PrintTryParse(string s)
    {
        bool ok = char.TryParse(s, out char c);
        Console.WriteLine((s ?? "<null>") + " -> ok=" + ok + " c=" + H(c));
    }
}
