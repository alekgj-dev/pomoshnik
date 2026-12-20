using System.Text.RegularExpressions;

namespace Pomoshnik;

/// <summary>Recognises the few utterances the app handles itself (punctuation and case do not matter).</summary>
static class Utterances
{
    static readonly HashSet<string> StopWords = new() { "стоп", "доста", "откажи", "прекини", "запри", "стопирај" };
    static readonly HashSet<string> YesWords = new()
    {
        "да", "може", "испрати", "продолжи", "важи", "океј", "ок", "потврди", "направи",
        "yes", "ok", "okay", "da", "moze", "važi", "vazi", "isprati", "prodolzi",
    };
    static readonly string[] YesPhrases = { "во ред е", "во ред", "vo red e", "vo red", "се согласувам", "se soglasuvam" };
    static readonly HashSet<string> NoWords = new()
    {
        "не", "немој", "нема", "никако", "откажи", "стоп", "доста", "прекини",
        "no", "ne", "cancel", "stop",
    };
    static readonly HashSet<string> Filler = new() { "те", "ве", "молам", "веднаш", "сега", "ај", "ајде", "добро", "така", "please" };

    /// <summary>Lower case, letters and spaces only, single spaces.</summary>
    public static string Normalize(string text) =>
        string.Join(' ', Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\s]", " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    static string[] Words(string text) => Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>«стоп», «доста», «откажи», «прекини» alone or nearly alone («стоп те молам», «Доста!»).</summary>
    public static bool IsStop(string text)
    {
        var words = Words(text);
        return words.Length is > 0 and <= 3 && words.Any(StopWords.Contains) && words.All(w => StopWords.Contains(w) || Filler.Contains(w));
    }

    /// <summary>
    /// A clear yes for a confirmation: at most 5 words, no "no" word, at least one yes word/phrase,
    /// and EVERY remaining word is a yes word or filler (so Macedonian subjunctive «да» in sentences
    /// like «Смени го времето да биде 6» never triggers confirmation).
    /// </summary>
    public static bool IsYes(string text)
    {
        var words = Words(text);
        if (words.Length is 0 or > 5 || words.Any(NoWords.Contains)) return false;

        var padded = " " + string.Join(' ', words) + " ";
        bool hasYes = false;
        foreach (var phrase in YesPhrases)
        {
            var token = " " + phrase + " ";
            while (padded.Contains(token, StringComparison.Ordinal))
            {
                padded = padded.Replace(token, " ", StringComparison.Ordinal);
                hasYes = true;
            }
        }

        var remaining = padded.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (remaining.Any(YesWords.Contains)) hasYes = true;
        return hasYes && remaining.All(w => YesWords.Contains(w) || Filler.Contains(w));
    }

    /// <summary>Leaving the Facebook reader: «излези», «доста со Фејсбук», «заврши со Фејсбук», «затвори го режимот».</summary>
    public static bool IsReaderExit(string text)
    {
        var words = Words(text);
        if (words.Length is 0 or > 5) return false;
        var joined = string.Join(' ', words);
        return words.Any(w => w is "излези" or "излезе" or "излезете" or "излез") ||
               Regex.IsMatch(joined, @"^(доста|заврши|прекини|крај|стоп)( со| од)? (фејсбук|фејзбук|facebook|читањето|читање)") ||
               joined.Contains("затвори го режимот") || joined.Contains("исклучи го режимот");
    }

    /// <summary>«нов разговор» (also «започни нов разговор»).</summary>
    public static bool IsNewConversation(string text)
    {
        var words = Words(text);
        return words.Length <= 4 && string.Join(' ', words).Contains("нов разговор");
    }
}
