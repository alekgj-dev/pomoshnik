namespace Pomoshnik;

/// <summary>
/// Finds where complete sentences end in text that is still streaming in, so speech can start with the first
/// sentence without ever speaking half of one. A sentence ends at . ! ? … (plus closing quotes or brackets) that is
/// followed by white space and then by something that is not a lower-case letter, or at a line break. Until the
/// character after the white space has arrived, the end is not certain and is not reported.
/// Abbreviations («г.», «т.е.», «итн.», «ул.», «бр.», initials) and ordinals («10. декември») do not end a sentence.
/// </summary>
static class Sentences
{
    static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "г", "год", "т.е", "итн", "др", "св", "ул", "бр", "тел", "проф", "д-р", "м-р", "ок", "мил", "илј", "стр", "сл",
        "мин", "сек", "ч", "ден", "мкд", "ден", "бул", "с", "в", "т.н", "пр", "eg", "e.g", "i.e", "mr", "mrs", "dr", "st", "vs", "etc",
    };

    const string Enders = ".!?…";
    const string Closers = "\"'»“”’)]";

    /// <summary>
    /// The end (exclusive, after the trailing white space) of the last complete sentence that starts at or after
    /// <paramref name="from"/>, or <paramref name="from"/> if no sentence is complete yet.
    /// </summary>
    public static int LastCompleteEnd(string text, int from)
    {
        int last = from;
        int i = from;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\n')
            {
                if (text.AsSpan(last, i - last).Trim().Length > 0) last = SkipSpace(text, i);
                i++;
                continue;
            }
            if (Enders.IndexOf(c) < 0) { i++; continue; }

            int j = i + 1;
            while (j < text.Length && (Enders.IndexOf(text[j]) >= 0 || Closers.IndexOf(text[j]) >= 0)) j++;
            if (j >= text.Length) break;                 // the next character has not arrived yet
            if (!char.IsWhiteSpace(text[j])) { i = j; continue; } // "3.5", "www.site.mk"
            int k = SkipSpace(text, j);
            if (k >= text.Length) break;                 // wait for the start of the next sentence
            if (c == '.' && (char.IsLower(text[k]) || IsAbbreviation(text, i))) { i = k; continue; }
            last = k;
            i = k;
        }
        return last;
    }

    static int SkipSpace(string text, int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        return i;
    }

    /// <summary>The word before the dot at <paramref name="dot"/> is an abbreviation, an initial or a number («10.»).</summary>
    static bool IsAbbreviation(string text, int dot)
    {
        int start = dot;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] is '.' or '-')) start--;
        var word = text[start..dot].TrimStart('.');
        if (word.Length == 0) return false;
        if (word.All(char.IsDigit)) return word.Length <= 2;         // ordinal day «10. декември»
        if (word.Length == 1 && char.IsUpper(word[0])) return true;  // initial «М. Петровска»
        return Abbreviations.Contains(word);
    }
}
