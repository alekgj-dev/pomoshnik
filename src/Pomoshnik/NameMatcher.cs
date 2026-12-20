using System.Globalization;
using System.Text;

namespace Pomoshnik;

/// <summary>
/// Fuzzy matching of names that may be written in Cyrillic or Latin and misheard by speech recognition:
/// «Марија», «Marija» and «Maria» all become the same simplified key ("maria"), and the keys are compared with an
/// edit distance, so «Петровски» still finds «Петровска».
/// </summary>
static class NameMatcher
{
    /// <summary>Macedonian (and the closest Serbian/Bulgarian/Russian) Cyrillic letters in Latin.</summary>
    static readonly Dictionary<char, string> Cyrillic = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['ѓ'] = "gj", ['е'] = "e", ['ж'] = "zh",
        ['з'] = "z", ['ѕ'] = "dz", ['и'] = "i", ['ј'] = "j", ['к'] = "k", ['л'] = "l", ['љ'] = "lj", ['м'] = "m",
        ['н'] = "n", ['њ'] = "nj", ['о'] = "o", ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t", ['ќ'] = "kj",
        ['у'] = "u", ['ф'] = "f", ['х'] = "h", ['ц'] = "c", ['ч'] = "ch", ['џ'] = "dzh", ['ш'] = "sh",
        ['ђ'] = "dj", ['ћ'] = "kj", ['й'] = "j", ['ы'] = "i", ['э'] = "e", ['ю'] = "ju", ['я'] = "ja", ['щ'] = "sht",
        ['ъ'] = "a", ['ь'] = "", ['ё'] = "jo", ['є'] = "je", ['і'] = "i", ['ї'] = "ji",
    };

    /// <summary>Latin spellings of the same sound, simplified to one form (applied in order).</summary>
    static readonly (string From, string To)[] Simplify =
    {
        ("dzh", "z"), ("dž", "z"), ("tch", "c"), ("sch", "s"), ("dj", "g"), ("đ", "g"), ("gj", "g"), ("kj", "k"), ("ć", "k"),
        ("č", "c"), ("ch", "c"), ("ts", "c"), ("tz", "c"), ("cz", "c"), ("zh", "z"), ("ž", "z"), ("sh", "s"), ("š", "s"),
        ("dz", "z"), ("lj", "l"), ("nj", "n"), ("ph", "f"), ("th", "t"), ("ck", "k"), ("w", "v"), ("x", "ks"), ("q", "k"),
        // "Marija" / "Maria", "Maja" / "Maya", "Jovan" / "Yovan": j and y become i (then "ii" collapses).
        ("y", "i"), ("j", "i"),
    };

    /// <summary>Lower-case Latin key without diacritics, similar sounds merged, doubled letters collapsed.</summary>
    public static string Key(string text)
    {
        var lower = text.ToLowerInvariant();
        var latin = new StringBuilder(lower.Length + 8);
        foreach (var c in lower) latin.Append(Cyrillic.TryGetValue(c, out var l) ? l : c.ToString());

        var s = latin.ToString();
        foreach (var (from, to) in Simplify) s = s.Replace(from, to);

        // Remove the remaining diacritics (é → e).
        var decomposed = s.Normalize(NormalizationForm.FormD);
        var plain = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            plain.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }

        var result = new StringBuilder(plain.Length);
        var chars = plain.ToString();
        for (int i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (result.Length > 0 && result[^1] == c && c != ' ') continue; // "Petrovsska" → "Petrovska", "Mariia" → "Maria"
            result.Append(c);
        }
        return string.Join(' ', result.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Words that are not part of a name in a request («на Марија», «до Петар»).</summary>
    static readonly HashSet<string> NotNames = new()
    {
        "na", "do", "za", "od", "so", "kaj", "mi", "mu", "i", "e", "to", "the",
    };

    public static string[] Words(string text) =>
        Key(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !NotNames.Contains(w)).ToArray();

    /// <summary>
    /// How well a spoken name matches a stored name, 0..1. Every query word is matched to its best word in the
    /// candidate (prefix matches count, so «Мари» finds «Марија»); a candidate word that matches nothing costs a little.
    /// </summary>
    public static double Score(string query, string candidate)
    {
        var q = Words(query);
        var c = Words(candidate);
        if (q.Length == 0 || c.Length == 0) return 0;

        double total = 0;
        foreach (var word in q)
            total += c.Max(cw => WordSimilarity(word, cw));
        double score = total / q.Length;

        // The whole string also counts (e.g. "mariapetrovska" spoken as one word).
        score = Math.Max(score, Similarity(string.Concat(q), string.Concat(c)));
        return score;
    }

    static double WordSimilarity(string a, string b)
    {
        if (a == b) return 1;
        if (a.Length >= 3 && b.StartsWith(a)) return 0.92;      // «Мари» → «Марија»
        if (b.Length >= 3 && a.StartsWith(b)) return 0.88;      // «Маријана» → «Марија»
        if (a.Length >= 4 && b.Length >= 4 && a[..4] == b[..4]) // declension: «Петровски» / «Петровска»
            return Math.Max(0.85, Similarity(a, b));
        return Similarity(a, b);
    }

    /// <summary>1 - normalized Levenshtein distance.</summary>
    public static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) previous[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return 1.0 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }
}
