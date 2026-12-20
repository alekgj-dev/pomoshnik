using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Pomoshnik;

/// <summary>
/// Fast commands: a few very common utterances are handled by the app itself, without Claude (about 2 s from releasing
/// the key to speech instead of 12–22 s). Only WHOLE utterances that match a pattern below with high confidence are
/// fast; anything with extra content («отвори го мејлот од Марија») goes to Claude as before. When a fast command
/// cannot be done (program not found, no YouTube tab, the weather service fails), the utterance also goes to Claude,
/// so nothing gets worse.
///
/// Matching: the transcript is lower-cased, punctuation is removed and every word is turned into a simplified Latin key
/// with NameMatcher.Key, so «отвори калкулатор», «otvori kalkulator» and «otvori kalkulator!» are the same, and
/// English («open calculator») works too (speech recognition returns English text for English app names and
/// sometimes whole English phrases). The phrases in the tables are written normally (Cyrillic or English) and keyed
/// the same way when the class loads; Latin-transliterated Macedonian needs no extra rows.
///
/// EDIT HERE: the tables between the two lines of dashes. Comments in English, phrases in Macedonian or English.
/// `Pomoshnik.exe --test-fast "<utterance>"` shows what an utterance would do (nothing is executed) and
/// `--test-fast-suite` runs the table-driven self-test (TestHooks.FastSuite).
/// </summary>
static class FastCommands
{
    public enum Intent { OpenApp, Time, Date, Weather, Media, Silence, WhereAmI, Help, ReadClipboard, VoiceControl }
    public enum Gender { Masculine, Feminine, Plural }
    internal enum TargetKind { Exe, AppPath, StartMenu, Uri, Protocol }
    internal sealed record Target(TargetKind Kind, string Value);

    /// <summary>A program in the built-in alias table. Name is what is spoken («Го отворив {Name}.»).</summary>
    public sealed record AppAlias(string Name, Gender Gender, IReadOnlyList<string> Names)
    {
        internal IReadOnlyList<Target> Targets { get; init; } = Array.Empty<Target>();
    }

    /// <summary>A Start Menu shortcut (*.lnk in the per-user or the common Programs folder).</summary>
    public sealed record Shortcut(string Name, string Path, string Key);

    /// <summary>One parsed fast command. Nothing has been executed yet.</summary>
    public sealed record Command(Intent Intent, string Name)
    {
        public AppAlias? App { get; init; }
        public Shortcut? Shortcut { get; init; }
        public string Place { get; init; } = "";      // weather: "" = his city from profile.json
        public string Day { get; init; } = "";        // weather: "" = today, утре, задутре, a weekday
        public bool RainQuestion { get; init; }       // weather: «дали ќе врне» (always say the chance of rain)
        public string MediaAction { get; init; } = ""; // youtube_control action
        public string VoiceAction { get; init; } = ""; // SettingsController voice/NVDA action
        public bool Ambiguous { get; init; }          // a bare word that may answer the assistant's question («нормално»)
    }

    /// <summary>A status question («докаде си»): None, only while a task runs, or also when idle.</summary>
    public enum StatusQuestion { None, WhileBusy, AlsoIdle }

    /// <summary>What the app said, and what the next Claude turn is told («апликацијата го отвори File Explorer»).</summary>
    public sealed record Outcome(string Spoken, string Done);

    // ------------------------------------------------------------------------------------------------------------
    // THE TABLES (edit here)

    /// <summary>Politeness and address words removed at the START or END of an utterance before matching.</summary>
    static readonly string[] Fillers =
    {
        "те молам", "ве молам", "молам", "please", "ајде", "ај", "еј", "ало", "добро", "ок", "okay", "ok", "hey",
        "помошник", "помошниче", "кажи ми", "кажете ми", "tell me", "can you tell me", "can you", "could you",
        "можеш ли да", "можете ли да", "може ли да", "дали можеш да", "дали можете да", "малку", "a bit", "a little",
        "сега", "now",
        "сакам да", "сакам да ми", "би сакал да", "би сакал да ми", "дај ми", "може ли", "можеш да", "можете да",
        "ај те молам", "ајде те молам",
    };

    /// <summary>Silence: stop speaking (and interrupt a running turn). Whole utterance only.</summary>
    static readonly string[] SilencePhrases =
    {
        "доста", "доста е", "доста веќе", "тишина", "замолчи", "замолчи се", "замолкни", "молчи", "ќути", "стоп", "стоп стоп",
        "stop", "quiet", "be quiet", "silence", "shut up", "enough",
    };

    /// <summary>What time it is.</summary>
    static readonly string[] TimePhrases =
    {
        "колку е часот", "колку часот", "колку часот е", "колку е часо", "колку е саатот", "колку саатот", "колку е сатот", "колку е часов",
        "колку е часот сега", "колку е сега часот", "часот",
        "what time is it", "whats the time", "what is the time", "the time", "time", "current time",
    };

    /// <summary>Today's day and date.</summary>
    static readonly string[] DatePhrases =
    {
        "кој ден е", "кој ден е денес", "кој ден сме", "кој ден сме денес", "кој е денес", "што е денес", "кој датум е",
        "кој датум е денес", "кој датум сме", "кој датум сме денес", "кој е датумот", "кој е датумот денес",
        "кој е денешниот датум", "датумот", "датум", "денешниот датум", "кој ден од неделата е",
        "what day is it", "what day is it today", "what day is today", "whats the date", "what is the date",
        "whats the date today", "what is the date today", "whats todays date", "what is todays date", "what date is it",
        "what date is it today", "todays date", "the date", "date",
    };

    /// <summary>Orientation: foreground window, NVDA focus, and active reader/music.</summary>
    static readonly string[] WhereAmIPhrases =
    {
        "каде сум", "каде се наоѓам", "кој прозорец е отворен", "што е отворено", "што е напред",
        "where am i", "what window is open",
    };

    /// <summary>Contextual spoken help.</summary>
    static readonly string[] HelpPhrases =
    {
        "помош", "што можам да кажам", "што знаеш да правиш", "како се користи",
        "help", "what can you do",
    };

    /// <summary>Read whatever text is on the Windows clipboard.</summary>
    static readonly string[] ReadClipboardPhrases =
    {
        "што ми е копирано", "прочитај го клипбордот", "прочитај клипборд", "што има во клипборд",
        "што копирав", "read clipboard", "what is in my clipboard",
    };

    /// <summary>Instant voice/NVDA speed, pitch, volume, undo and reset (delegated to SettingsController).</summary>
    static readonly (string Action, string[] Phrases)[] VoiceControlPhrases =
    {
        ("faster", new[]
        {
            "зборувај побрзо", "зборувај по брзо", "побрзо зборувај", "по брзо зборувај",
            "зборувај малку побрзо", "зборувај малку по брзо",
            "зборови побрзо", "зборови по брзо",
            "зборувај побргу", "побргу зборувај", "зборувај малку побргу",
            "talk faster", "speak faster",
        }),
        ("slower", new[]
        {
            "зборувај побавно", "зборувај по бавно", "побавно зборувај", "по бавно зборувај",
            "зборувај малку побавно", "зборувај малку по бавно",
            "зборови побавно", "зборови по бавно",
            "зборувај поспоро", "зборувај по споро", "поспоро зборувај", "зборувај малку поспоро",
            "talk slower", "speak slower",
        }),
        ("deeper", new[]
        {
            "зборувај подлабоко", "зборувај по длабоко", "зборувај пониско", "подлабок глас", "по длабок глас", "зборувај со подлабок глас",
            "понизок глас", "зборувај со понизок глас", "подлабоко зборувај",
            "deeper voice",
        }),
        ("higher", new[]
        {
            "зборувај повисоко", "зборувај по високо", "повисок глас", "по висок глас", "зборувај со повисок глас", "повисоко зборувај",
            "higher voice",
        }),
        ("much_faster", new[] { "зборувај многу побрзо", "зборувај многу по брзо", "многу побрзо зборувај", "многу побрзо", "talk much faster" }),
        ("much_slower", new[] { "зборувај многу побавно", "зборувај многу по бавно", "зборувај многу поспоро", "многу побавно зборувај", "многу побавно", "talk much slower" }),
        ("louder", new[] { "зборувај погласно", "зборувај по гласно", "зборувај појако", "погласно зборувај", "speak louder", "talk louder" }),
        ("quieter", new[] { "зборувај потивко", "зборувај по тивко", "потивко зборувај", "speak quieter", "talk quieter", "speak more quietly" }),
        ("stt_on", new[] { "вклучи брзо препознавање", "вклучи го брзото препознавање", "вклучи брзо препознавање на говор", "вклучи го брзото препознавање на говор" }),
        ("stt_off", new[] { "исклучи брзо препознавање", "исклучи го брзото препознавање", "исклучи брзо препознавање на говор", "исклучи го брзото препознавање на говор" }),
        ("focus_off", new[] { "не кажувај каде сум после одговорот", "не кажувај каде сум по одговорот", "не ми кажувај каде сум после одговорот", "не кажувај каде сум после секој одговор" }),
        ("focus_on", new[] { "кажувај каде сум после одговорот", "кажувај каде сум по одговорот", "кажувај ми каде сум после одговорот" }),
        ("same_voice", new[] { "зборувај со истиот глас", "истиот глас како nvda", "same voice as nvda" }),
        ("pitch_voice", new[] { "различен глас", "врати го подлабокиот глас", "different voice" }),
        ("nvda_faster", new[] { "nvda нека зборува побрзо", "nvda да зборува побрзо", "nvda нека зборува по брзо", "нека nvda зборува побрзо", "нека nvda зборува по брзо", "побрз nvda", "nvda побрзо", "nvda faster", "make nvda faster" }),
        ("nvda_slower", new[] { "nvda нека зборува побавно", "nvda да зборува побавно", "nvda нека зборува поспоро", "нека nvda зборува побавно", "нека nvda зборува по бавно", "нека nvda зборува поспоро", "побавен nvda", "nvda побавно", "nvda поспоро", "nvda slower", "make nvda slower" }),
        ("nvda_louder", new[] { "нека nvda зборува погласно", "погласен nvda", "nvda louder" }),
        ("nvda_quieter", new[] { "нека nvda зборува потивко", "потивок nvda", "nvda quieter" }),
        ("undo", new[] { "врати како што беше", "поништи ја промената", "undo change" }),
        ("reset_voice", new[] { "врати го стандардниот глас", "ресетирај го гласот", "reset voice" }),
        // How much he hears while a task runs (progressDetail). Said during a task, these do NOT interrupt it.
        ("progress_less", new[] { "помалку детали", "кажувај ми помалку", "кажувај помалку", "зборувај помалку додека работиш",
                                  "помалку зборувај додека работиш", "less detail", "less details" }),
        ("progress_quiet", new[] { "не ми кажувај сè уште работам", "не кажувај сè уште работам", "немој да кажуваш сè уште работам",
                                   "тивко работи", "работи тивко", "работи во тишина", "не ми кажувај што правиш", "work quietly" }),
        ("progress_more", new[] { "повеќе детали", "кажувај ми што правиш", "кажувај што правиш", "води ме низ тоа",
                                  "кажувај ми повеќе", "кажувај ми додека работиш", "more detail", "more details" }),
        ("progress_detailed", new[] { "детално", "кажувај ми детално", "кажувај ми сè што правиш", "многу детали" }),
        ("progress_normal", new[] { "нормално", "нормални детали", "нормално кажувај", "врати ги деталите на нормално" }),
        // Whether a longer task starts with «Во ред, ќе …» (acknowledgeTasks). Never the yes/no safety confirmations.
        ("ack_off", new[] { "исклучи ги потврдите", "исклучи потврди", "исклучи ја потврдата", "без потврди", "не ми потврдувај",
                            "не потврдувај ги задачите", "не ми кажувај што ќе правиш", "не кажувај што ќе правиш",
                            "не ми кажувај што ќе правиш на почетокот" }),
        ("ack_on", new[] { "вклучи ги потврдите", "вклучи потврди", "вклучи ја потврдата", "потврдувај ги задачите",
                           "кажувај ми што ќе правиш", "кажувај што ќе правиш", "кажи ми прво што ќе правиш",
                           "кажувај ми на почетокот што ќе правиш" }),
    };

    /// <summary>
    /// Bare words that are also ordinary answers to a question («Нормално.» = of course): when the assistant's last
    /// line asked a question, these go to Claude instead (Assistant checks Command.Ambiguous).
    /// </summary>
    static readonly string[] AmbiguousVoicePhrases = { "нормално", "детално" };

    /// <summary>
    /// «Докаде си?» while a task runs: answered by the app from what it has seen (ProgressTracker.StatusAnswer); the
    /// task continues. Whole utterance only («што правиш со мејлот на Марија» is a new request). IdleToo: also
    /// answered by the app when nothing runs («Ништо не работам моментално.»); the others then go to Claude.
    /// </summary>
    static readonly (string Phrase, bool IdleToo)[] StatusPhrases =
    {
        ("каде е", false), ("докаде е", false), ("до каде е", false), ("каде си", false), ("каде стигна", false),
        ("докаде си", true), ("до каде си", true), ("докаде стигна", true), ("до каде стигна", true), ("докаде стигнавме", true),
        ("докаде сме", true), ("до каде сме", true), ("каде сме", false),
        ("што правиш", true), ("што работиш", true), ("што правиш во моментов", true), ("што правиш моментално", true),
        ("што се случува", false), ("што се случува со тоа", false),
        ("колку уште", true), ("уште колку", true), ("колку уште ќе трае", true), ("уште колку ќе трае", true),
        ("колку уште треба", true), ("колку ќе трае", false),
        ("дали уште работиш", true), ("дали сè уште работиш", true), ("уште работиш", true), ("сè уште работиш", true),
        ("работиш ли", true), ("работиш ли уште", true), ("дали работиш", true),
        ("how far are you", true), ("what are you doing", true), ("whats happening", false), ("status", true),
        ("are you still working", true), ("how long", false),
    };

    /// <summary>
    /// Media (only when a YouTube tab exists in the assistant's Chrome; otherwise Claude). Keys are youtube_control
    /// actions. Ambiguous words that could be about something else (bare «следна», «продолжи») are NOT here.
    /// </summary>
    static readonly (string Action, string[] Phrases)[] MediaPhrases =
    {
        ("pause", new[] { "пауза", "паузирај", "паузирај ја", "паузирај ја музиката", "паузирај ја песната", "паузирај го видеото",
                          "стоп музика", "стоп музиката", "стоп ја музиката", "запри ја музиката", "запри музика", "стопирај ја музиката",
                          "pause", "pause it", "pause the music", "pause music", "pause the video", "stop the music", "stop music" }),
        ("play", new[] { "пушти", "пушти ја", "пушти пак", "пушти ја музиката", "пушти ја пак", "продолжи ја музиката", "продолжи со музиката",
                         "продолжи ја песната", "resume", "resume the music", "play", "play the music", "unpause" }),
        ("next", new[] { "следна песна", "следната песна", "следно видео", "следното видео", "пушти следна", "пушти ја следната",
                         "пушти ја следната песна", "пушти следна песна", "прескокни ја песната", "next song", "next track",
                         "next video", "skip song", "skip this song", "play the next song" }),
        ("previous", new[] { "претходна песна", "претходната песна", "врати ја претходната песна", "previous song", "previous track" }),
        ("volume_up", new[] { "погласно", "појако", "засили", "засили го звукот", "засили ја музиката", "зголеми го звукот",
                              "зголеми звук", "погласно музиката", "louder", "volume up", "turn it up", "turn the volume up" }),
        ("volume_down", new[] { "потивко", "стишај", "стишај ја музиката", "намали го звукот", "намали звук",
                                "намали ја музиката", "потивко музиката", "quieter", "volume down", "turn it down", "turn the volume down" }),
        ("status", new[] { "што свири", "која песна е ова", "која песна свири", "што се пушта", "whats playing", "what is playing" }),
        ("forward", new[] { "премотај напред", "напред десет секунди", "skip forward", "fast forward" }),
        ("back", new[] { "премотај назад", "врати назад", "назад десет секунди", "rewind", "skip back" }),
        ("mute", new[] { "исклучи звук на видеото", "исклучи го звукот на музиката", "mute youtube", "mute the music" }),
    };

    /// <summary>
    /// Weather: the core of the question after the day («утре», «во сабота») and the place («во Битола») are taken out.
    /// The whole remaining utterance must be one of these; «какво е времето во Њујорк и дали да земам чадор» is not.
    /// </summary>
    static readonly string[] WeatherCores =
    {
        "какво е времето", "какво време е", "какво ќе биде времето", "какво време ќе биде", "какво ќе е времето",
        "какво е времето надвор", "какво е времето денеска", "времето", "временска прогноза", "временската прогноза",
        "прогноза", "прогнозата", "прогноза за времето", "прогнозата за времето", "колку степени има", "колку степени",
        "колку степени е", "колку степени ќе има", "колку е топло", "колку е студено", "колку е температурата",
        "каква е температурата", "температура", "температурата",
        "weather", "the weather", "whats the weather", "what is the weather", "whats the weather like", "what is the weather like",
        "how is the weather", "hows the weather", "weather forecast", "the weather forecast", "forecast", "the forecast",
        "what will the weather be", "what will the weather be like", "whats the weather going to be", "whats the temperature",
        "what is the temperature", "temperature", "how cold is it", "how warm is it",
    };

    /// <summary>Weather questions about rain or snow (the answer always mentions the chance of rain).</summary>
    static readonly string[] RainCores =
    {
        "дали ќе врне", "дали врне", "дали ќе има дожд", "дали ќе паѓа дожд", "дали ќе паѓа снег", "дали ќе има снег",
        "дали ќе врне дожд", "дали ќе врне снег", "ќе врне ли", "will it rain", "is it going to rain", "is it raining",
        "will it snow", "is it going to snow",
    };

    /// <summary>Days the weather may ask about → the day passed to Weather ("" = today). «недела» is left out on purpose:
    /// it means both Sunday and "a week", so it goes to Claude.</summary>
    static readonly (string Phrase, string Day)[] WeatherDays =
    {
        ("денес", ""), ("денеска", ""), ("today", ""), ("утре", "утре"), ("tomorrow", "утре"), ("задутре", "задутре"),
        ("прекутре", "задутре"), ("day after tomorrow", "задутре"), ("понеделник", "понеделник"), ("вторник", "вторник"),
        ("среда", "среда"), ("четврток", "четврток"), ("петок", "петок"), ("сабота", "сабота"), ("monday", "понеделник"),
        ("tuesday", "вторник"), ("wednesday", "среда"), ("thursday", "четврток"), ("friday", "петок"), ("saturday", "сабота"),
        ("sunday", "недела"),
    };

    /// <summary>Words before a day or a place («во сабота», «за Битола», "in London").</summary>
    static readonly string[] Prepositions = { "во", "за", "в", "in", "for", "on", "at" };

    /// <summary>Words that cannot be (part of) a place name: the question would be compound or not about a place.</summary>
    static readonly string[] NotPlaceWords =
    {
        "и", "дали", "а", "но", "ли", "да", "ќе", "или", "што", "кога", "ако", "моментов", "моментот", "иднина", "текот",
        "наредните", "следните", "деновиве", "викенд", "викендот", "недела", "неделата", "времето", "прогноза", "градот",
        "and", "or", "will", "should", "if", "the", "weekend", "week", "moment",
    };

    /// <summary>Verbs that open a program («отвори X»). «пушти» opens only programs from the alias table (it usually means music).</summary>
    static readonly string[] OpenVerbs =
    {
        "отвори", "отворете", "отвориш", "отворите", "вклучи", "вклучете", "вклучиш", "вклучите", "стартувај", "стартувајте", "стартуваш", "стартувате", "стартува",
        "open", "start", "launch", "run",
    };
    static readonly string[] PlayVerbs = { "пушти", "пуштете", "пуштиш", "пуштите" };

    /// <summary>Little words between the verb and the program («отвори МИ ГО калкулаторот», "open THE calculator").</summary>
    static readonly string[] Clitics = { "го", "ја", "ги", "ми", "ни", "the", "my", "up" };

    /// <summary>
    /// A program name with any of these words is not a fast command: it is a compound request or a website, which
    /// Claude handles («отвори го мејлот од Марија», «отвори Фејсбук» = the handoff of the assistant's Chrome).
    /// </summary>
    static readonly string[] NotProgramWords =
    {
        "и", "во", "од", "на", "за", "со", "до", "па", "а", "но", "кај", "ако", "дека", "нов", "нова", "ново", "нови",
        "последниот", "последната", "последното", "мејл", "мејлот", "мејлови", "пошта", "поштата", "порака", "пораката",
        "пораки", "песна", "песната", "видео", "видеото", "документ", "документот", "датотеката", "страница", "страницата",
        "сајт", "сајтот", "линк", "фејсбук", "facebook", "youtube", "јутјуб", "gmail", "џимејл", "google", "гугл",
        "интернет", "радио", "радиото", "and", "in", "from", "on", "with", "to", "then", "for", "of", "new", "last", "email",
        "mail", "song", "video", "website", "page",
    };

    /// <summary>
    /// The built-in programs. Names: every way he may say it (definite forms included; Latin transliterations of the
    /// Macedonian forms match automatically). Targets are tried in order: Exe = a file in the Windows folder,
    /// AppPath = registered in App Paths (Office, Chrome), StartMenu = a shortcut with exactly this name, Uri = always
    /// works, Protocol = a registered URL protocol (Store apps).
    /// </summary>
    static readonly AppAlias[] Apps =
    {
        App("File Explorer", Gender.Masculine, new[] { Exe("explorer.exe") },
            "file explorer", "explorer", "windows explorer", "фајл експлорер", "фајл експлорерот", "експлорер", "експлорерот",
            "истражувач", "истражувачот", "истражувач на датотеки", "папки", "папките", "датотеки", "датотеките", "мои датотеки",
            "this pc", "my computer", "мој компјутер", "мојот компјутер"),
        App("калкулаторот", Gender.Masculine, new[] { Exe("calc.exe") },
            "калкулатор", "калкулаторот", "дигитрон", "дигитронот", "calculator", "calc"),
        App("Notepad", Gender.Masculine, new[] { Exe("notepad.exe") },
            "бележник", "бележникот", "notepad", "нотпад", "ноутпад", "нотпадот"),
        App("Word", Gender.Masculine, new[] { AppPath("winword.exe"), StartMenu("Word") },
            "word", "microsoft word", "ворд", "вордот", "мајкрософт ворд"),
        App("Excel", Gender.Masculine, new[] { AppPath("excel.exe"), StartMenu("Excel") },
            "excel", "microsoft excel", "ексел", "екселот", "мајкрософт ексел"),
        App("PowerPoint", Gender.Masculine, new[] { AppPath("powerpnt.exe"), StartMenu("PowerPoint") },
            "powerpoint", "power point", "microsoft powerpoint", "пауерпоинт", "пауер поинт", "поверпоинт", "пауерпоинтот"),
        // His own everyday Chrome (a plain launch of his default profile), not the assistant's Chrome.
        App("Chrome", Gender.Masculine, new[] { AppPath("chrome.exe"), StartMenu("Google Chrome") },
            "chrome", "google chrome", "хром", "хромот", "гугл хром", "кром", "гугл кром"),
        App("Viber", Gender.Masculine, new[] { StartMenu("Viber"), Protocol("viber") },
            "viber", "вајбер", "вајберот", "вибер"),
        App("Skype", Gender.Masculine, new[] { StartMenu("Skype"), Protocol("skype") },
            "skype", "скајп", "скајпот"),
        App("Teams", Gender.Masculine, new[] { StartMenu("Microsoft Teams"), StartMenu("Microsoft Teams (work or school)"), Protocol("msteams"), Protocol("ms-teams") },
            "teams", "microsoft teams", "тимс", "тимсот", "мајкрософт тимс"),
        App("WhatsApp", Gender.Masculine, new[] { StartMenu("WhatsApp"), Protocol("whatsapp") },
            "whatsapp", "whats app", "вотсап", "вотсапот", "вацап", "вацапот", "ватсап", "ватсапот", "воцап"),
        App("Spotify", Gender.Masculine, new[] { StartMenu("Spotify"), Protocol("spotify") },
            "spotify", "спотифај", "спотифајот"),
        App("поставките", Gender.Plural, new[] { Link("ms-settings:") },
            "поставки", "поставките", "подесувања", "подесувањата", "settings", "windows settings", "сетинзи", "поставки на windows"),
        App("Control Panel", Gender.Masculine, new[] { Exe("control.exe") },
            "control panel", "контрол панел", "контролен панел", "контролниот панел", "контролна табла", "контролната табла"),
        App("Edge", Gender.Masculine, new[] { AppPath("msedge.exe"), StartMenu("Microsoft Edge") },
            "edge", "microsoft edge", "еџ", "еџот", "мајкрософт еџ"),
        App("Brave", Gender.Masculine, new[] { AppPath("brave.exe"), StartMenu("Brave") },
            "brave", "брејв", "брејвот"),
        App("Firefox", Gender.Masculine, new[] { AppPath("firefox.exe"), StartMenu("Firefox"), StartMenu("Mozilla Firefox") },
            "firefox", "mozilla firefox", "фајрфокс", "фајерфокс", "мозила", "мозила фајрфокс"),
        App("Telegram", Gender.Masculine, new[] { StartMenu("Telegram"), Protocol("tg") },
            "telegram", "телеграм", "телеграмот"),
        App("Zoom", Gender.Masculine, new[] { StartMenu("Zoom Workplace"), StartMenu("Zoom"), Protocol("zoommtg") },
            "zoom", "zoom workplace", "зум", "зумот"),
        App("Outlook", Gender.Masculine, new[] { AppPath("outlook.exe"), StartMenu("Outlook") },
            "outlook", "microsoft outlook", "аутлук", "аутлукот"),
        App("VLC", Gender.Masculine, new[] { AppPath("vlc.exe"), StartMenu("VLC media player") },
            "vlc", "vlc player", "vlc media player", "влц"),
        App("Task Manager", Gender.Masculine, new[] { Exe("taskmgr.exe") },
            "task manager", "таск менаџер", "таск менаџерот", "менаџер на задачи"),
        App("Paint", Gender.Masculine, new[] { Exe("mspaint.exe") },
            "paint", "пеинт", "пеинтот", "боенка"),
    };

    /// <summary>Start Menu shortcuts that are never started this way (shells, uninstallers): such a request goes to Claude,
    /// which applies the app's permission rules.</summary>
    static readonly Regex ExcludedShortcut = new(
        @"uninstall|деинсталир|remove|command prompt|командна|powershell|terminal|wezterm|\bbash\b|\bcmd\b|registry|регистар|" +
        @"^run$|console|\bwsl\b|mintty",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Shortcut targets that are never started (checked on the chosen shortcut only).</summary>
    static readonly Regex ExcludedTarget = new(
        @"\\(cmd|powershell|pwsh|wt|windowsterminal|regedit|mshta|wscript|cscript|rundll32|bash|wsl|conhost|mintty|git-bash|" +
        @"wezterm(-gui)?|msiexec|unins\w*|uninstall\w*|chrome_proxy|msedge_proxy)\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A fuzzy Start Menu match must be at least this similar (1 - normalized edit distance of the keys).</summary>
    const double StartMenuThreshold = 0.85;
    /// <summary>...and lead the next best shortcut by this much.</summary>
    const double StartMenuLead = 0.06;

    // ------------------------------------------------------------------------------------------------------------

    static AppAlias App(string name, Gender gender, Target[] targets, params string[] names) =>
        new(name, gender, names) { Targets = targets };
    static Target Exe(string file) => new(TargetKind.Exe, file);
    static Target AppPath(string exe) => new(TargetKind.AppPath, exe);
    static Target StartMenu(string name) => new(TargetKind.StartMenu, name);
    static Target Link(string uri) => new(TargetKind.Uri, uri);
    static Target Protocol(string scheme) => new(TargetKind.Protocol, scheme);

    static readonly CultureInfo Macedonian = CultureInfo.GetCultureInfo("mk-MK");

    // Keyed forms of the tables (built once).
    static readonly string[][] FillerKeys = Fillers.Select(Words).OrderByDescending(w => w.Length).ToArray();
    static readonly HashSet<string> SilenceKeys = KeySet(SilencePhrases);
    static readonly HashSet<string> TimeKeys = KeySet(TimePhrases);
    static readonly HashSet<string> DateKeys = KeySet(DatePhrases);
    static readonly HashSet<string> WhereAmIKeys = KeySet(WhereAmIPhrases);
    static readonly HashSet<string> HelpKeys = KeySet(HelpPhrases);
    static readonly HashSet<string> ReadClipboardKeys = KeySet(ReadClipboardPhrases);
    static readonly Dictionary<string, string> VoiceControlKeys = VoiceControlPhrases
        .SelectMany(v => v.Phrases.Select(p => (Key: KeyOf(p), v.Action))).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().Action);
    static readonly HashSet<string> AmbiguousVoiceKeys = KeySet(AmbiguousVoicePhrases);
    static readonly Dictionary<string, bool> StatusKeys = StatusPhrases
        .Select(s => (Key: KeyOf(s.Phrase), s.IdleToo)).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().IdleToo);
    static readonly Dictionary<string, string> MediaKeys = MediaPhrases
        .SelectMany(m => m.Phrases.Select(p => (Key: KeyOf(p), m.Action))).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().Action);
    static readonly HashSet<string> WeatherCoreKeys = KeySet(WeatherCores);
    static readonly HashSet<string> RainCoreKeys = KeySet(RainCores);
    static readonly (string[] Words, string Day)[] DayKeys = WeatherDays.Select(d => (Words(d.Phrase), d.Day)).OrderByDescending(d => d.Item1.Length).ToArray();
    static readonly HashSet<string> PrepositionKeys = KeySet(Prepositions);
    static readonly HashSet<string> NotPlaceKeys = KeySet(NotPlaceWords);
    static readonly HashSet<string> OpenVerbKeys = KeySet(OpenVerbs);
    static readonly HashSet<string> PlayVerbKeys = KeySet(PlayVerbs);
    static readonly HashSet<string> CliticKeys = KeySet(Clitics);
    static readonly HashSet<string> NotProgramKeys = KeySet(NotProgramWords);
    static readonly Dictionary<string, AppAlias> AliasKeys = Apps
        .SelectMany(a => a.Names.Select(n => (Key: KeyOf(n), a))).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().a);

    /// <summary>Lower case, apostrophes dropped ("what's" → "whats"), other punctuation → space, single spaces.</summary>
    public static string Normalize(string text)
    {
        var t = text.ToLowerInvariant().Replace("'", "").Replace("’", "").Replace("`", "");
        t = Regex.Replace(t, @"[^\p{L}\p{Nd}\s]", " ");
        return string.Join(' ', t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    static string[] Words(string text) =>
        Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(NameMatcher.Key).Where(k => k.Length > 0).ToArray();
    static string KeyOf(string text) => string.Join(' ', Words(text));
    static HashSet<string> KeySet(IEnumerable<string> phrases) => phrases.Select(KeyOf).ToHashSet();

    /// <summary>One word of the utterance: as heard (for place names) and keyed (for matching).</summary>
    readonly record struct Word(string Text, string Key);

    static List<Word> Tokenize(string text) =>
        Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new Word(w, NameMatcher.Key(w))).Where(w => w.Key.Length > 0).ToList();

    static string Join(IEnumerable<Word> words) => string.Join(' ', words.Select(w => w.Key));

    /// <summary>Removes filler phrases at the start and at the end (repeatedly).</summary>
    static List<Word> StripFillers(List<Word> words)
    {
        bool changed = true;
        while (changed && words.Count > 0)
        {
            changed = false;
            foreach (var filler in FillerKeys)
            {
                if (filler.Length >= words.Count) continue; // never strip the whole utterance
                if (words.Take(filler.Length).Select(w => w.Key).SequenceEqual(filler)) { words = words.Skip(filler.Length).ToList(); changed = true; break; }
                if (words.Skip(words.Count - filler.Length).Select(w => w.Key).SequenceEqual(filler)) { words = words.Take(words.Count - filler.Length).ToList(); changed = true; break; }
            }
        }
        return words;
    }

    /// <summary>
    /// The fast command for this utterance, or null (→ Claude). Reads the Start Menu folders for a program that is not
    /// in the alias table, but never executes anything.
    /// </summary>
    public static Command? Parse(string text)
    {
        var all = Tokenize(text);
        if (all.Count == 0 || all.Count > 12) return null;
        var key = Join(all);
        if (SilenceKeys.Contains(key)) return new Command(Intent.Silence, "silence");

        var words = StripFillers(all);
        key = Join(words);
        if (SilenceKeys.Contains(key)) return new Command(Intent.Silence, "silence");
        if (TimeKeys.Contains(key)) return new Command(Intent.Time, "time");
        if (DateKeys.Contains(key)) return new Command(Intent.Date, "date");
        if (WhereAmIKeys.Contains(key)) return new Command(Intent.WhereAmI, "where_am_i");
        if (HelpKeys.Contains(key)) return new Command(Intent.Help, "help");
        if (ReadClipboardKeys.Contains(key)) return new Command(Intent.ReadClipboard, "read_clipboard");
        if (VoiceControlKeys.TryGetValue(key, out var voiceAction))
            return new Command(Intent.VoiceControl, "voice_" + voiceAction) { VoiceAction = voiceAction, Ambiguous = AmbiguousVoiceKeys.Contains(key) };
        if (MediaKeys.TryGetValue(key, out var action)) return new Command(Intent.Media, "media_" + action) { MediaAction = action };
        return ParseWeather(words) ?? ParseOpen(words);
    }

    /// <summary>
    /// «докаде си», «што правиш», «колку уште» and close variants, as the WHOLE utterance (politeness words aside).
    /// Independent of the fastCommands setting: while a task runs it decides whether the task is interrupted.
    /// </summary>
    public static StatusQuestion ParseStatusQuestion(string text)
    {
        var all = Tokenize(text);
        if (all.Count == 0 || all.Count > 8) return StatusQuestion.None;
        if (StatusKeys.TryGetValue(Join(all), out var idle) || StatusKeys.TryGetValue(Join(StripFillers(all)), out idle))
            return idle ? StatusQuestion.AlsoIdle : StatusQuestion.WhileBusy;
        return StatusQuestion.None;
    }

    /// <summary>The progressDetail voice actions (they change how much is said during a task, so they never interrupt it).</summary>
    public static bool IsProgressAction(Command? c) => c?.Intent == Intent.VoiceControl && c.VoiceAction.StartsWith("progress_", StringComparison.Ordinal);

    static Command? ParseWeather(List<Word> words)
    {
        // 1. The day («утре», «во сабота», "on Friday"), at most one, with the preposition before it.
        string? day = null;
        var rest = new List<Word>(words);
        for (int i = 0; i < rest.Count; i++)
        {
            foreach (var (dayWords, value) in DayKeys)
            {
                if (i + dayWords.Length > rest.Count || !rest.Skip(i).Take(dayWords.Length).Select(w => w.Key).SequenceEqual(dayWords)) continue;
                if (day != null) return null; // two days: Claude
                day = value;
                int start = i > 0 && PrepositionKeys.Contains(rest[i - 1].Key) ? i - 1 : i;
                rest.RemoveRange(start, i + dayWords.Length - start);
                i = start - 1;
                break;
            }
        }

        // 2. The core question, optionally followed by «во/за <place>» (1–3 words).
        Command? Match(List<Word> core, string place)
        {
            var coreKey = Join(core);
            bool rain = RainCoreKeys.Contains(coreKey);
            if (!rain && !WeatherCoreKeys.Contains(coreKey)) return null;
            return new Command(Intent.Weather, "weather") { Place = place, Day = day ?? "", RainQuestion = rain };
        }
        if (Match(rest, "") is { } plain) return plain;
        for (int p = rest.Count - 2; p >= 1 && p >= rest.Count - 4; p--)
        {
            if (!PrepositionKeys.Contains(rest[p].Key)) continue;
            var placeWords = rest.Skip(p + 1).ToList();
            if (placeWords.Any(w => NotPlaceKeys.Contains(w.Key) || PrepositionKeys.Contains(w.Key) || w.Text.Any(char.IsDigit))) return null;
            var place = string.Join(' ', placeWords.Select(w => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(w.Text)));
            return Match(rest.Take(p).ToList(), place);
        }
        return null;
    }

    static Command? ParseOpen(List<Word> words)
    {
        // «(можеш ли да) го отвориш X»: the clitic comes before the verb.
        words = words.SkipWhile(w => CliticKeys.Contains(w.Key)).ToList();
        if (words.Count == 0) return null;
        bool play = PlayVerbKeys.Contains(words[0].Key);
        if (!play && !OpenVerbKeys.Contains(words[0].Key))
        {
            // «GoFile Explorer», «гоКалкулаторот»: STT swallowed the verb and glued «го/ја» onto a program of the alias
            // table. Only the alias table, and only when the word really starts with the glued clitic.
            var first = words[0].Text;
            bool glued = first.Length > 3 && (first.StartsWith("go", StringComparison.Ordinal) || first.StartsWith("го", StringComparison.Ordinal) ||
                                              first.StartsWith("ја", StringComparison.Ordinal) || first.StartsWith("ja", StringComparison.Ordinal));
            if (!glued || words.Count > 4 || TryMatchAliasExactOrDefinite(words.Select(w => w.Key).ToList(), out _)) return null;
            return TryMatchAlias(words) is { } gluedAlias ? new Command(Intent.OpenApp, "open_app") { App = gluedAlias } : null;
        }
        if (words.Count < 2) return null;
        var name = words.Skip(1).ToList();
        while (name.Count > 0 && CliticKeys.Contains(name[0].Key)) name.RemoveAt(0);
        if (name.Count == 0) return null;
        return MatchAppCommand(name, aliasOnly: play);
    }

    static bool IsDefiniteToken(string key) => key is "ot" or "ta" or "to" or "te";
    static bool EndsWithDefinite(string key) => key.EndsWith("ot") || key.EndsWith("ta") || key.EndsWith("to") || key.EndsWith("te");

    static bool TryMatchAliasExactOrDefinite(List<string> keys, out AppAlias? alias)
    {
        if (AliasKeys.TryGetValue(string.Join(' ', keys), out alias)) return true;
        if (keys.Count >= 2 && IsDefiniteToken(keys[^1]) && AliasKeys.TryGetValue(string.Join(' ', keys.Take(keys.Count - 1)), out alias))
            return true;
        var last = keys[^1];
        if (last.Length >= 4 && EndsWithDefinite(last) &&
            AliasKeys.TryGetValue(string.Join(' ', keys.Take(keys.Count - 1).Append(last[..^2])), out alias))
            return true;
        alias = null;
        return false;
    }

    static AppAlias? TryMatchAlias(List<Word> name)
    {
        var keys = name.Select(w => w.Key).ToList();
        if (TryMatchAliasExactOrDefinite(keys, out var alias)) return alias;

        // STT sometimes glues a Macedonian clitic onto the following word («отвори GoFile Explorer» -> "gofile").
        var firstText = name[0].Text;
        if (firstText.Length > 2 && (firstText.StartsWith("go", StringComparison.Ordinal) ||
                                     firstText.StartsWith("го", StringComparison.Ordinal) ||
                                     firstText.StartsWith("ја", StringComparison.Ordinal) ||
                                     firstText.StartsWith("ги", StringComparison.Ordinal) ||
                                     firstText.StartsWith("ja", StringComparison.Ordinal) ||
                                     firstText.StartsWith("gi", StringComparison.Ordinal)))
        {
            var strippedKey = NameMatcher.Key(firstText[2..]);
            if (strippedKey.Length > 0)
            {
                var candidate = new List<string>(keys.Count) { strippedKey };
                candidate.AddRange(keys.Skip(1));
                if (TryMatchAliasExactOrDefinite(candidate, out alias)) return alias;
            }
        }
        return null;
    }

    static Command? MatchAppCommand(List<Word> name, bool aliasOnly)
    {
        // Normalize turns «File Explorer-от» into ["file", "explorer", "ot"]; strip trailing standalone article token.
        var effective = name.Count >= 2 && IsDefiniteToken(name[^1].Key) ? name.Take(name.Count - 1).ToList() : name;
        if (effective.Count is 0 or > 4) return null;

        if (TryMatchAlias(name) is { } alias) return new Command(Intent.OpenApp, "open_app") { App = alias };
        if (aliasOnly) return null; // «пушти X» is usually music: only the alias table
        if (effective.Any(w => NotProgramKeys.Contains(w.Key))) return null;
        return FindShortcut(effective.Select(w => w.Key).ToList()) is { } shortcut
            ? new Command(Intent.OpenApp, "open_app") { Shortcut = shortcut }
            : null;
    }

    /// <summary>
    /// Matches a spoken/requested program name via the alias table or Start Menu shortcuts (with the same safety
    /// checks as voice fast commands) and launches it. Returns null when not found or excluded.
    /// </summary>
    public static Outcome? LaunchByName(string spokenName)
    {
        var name = Tokenize(spokenName);
        while (name.Count > 0 && CliticKeys.Contains(name[0].Key)) name.RemoveAt(0);
        if (name.Count == 0) return null;
        var command = MatchAppCommand(name, aliasOnly: false);
        return command == null ? null : Launch(command);
    }

    // ---------------------------------------------------------------------------------------------- Start Menu

    static readonly object StartMenuGate = new();
    static List<Shortcut>? _startMenu;
    static DateTime _startMenuReadAt;

    /// <summary>Shortcuts in the per-user and common Start Menu Programs folders (Startup and Chrome Apps left out),
    /// read again after 5 minutes.</summary>
    public static List<Shortcut> StartMenuShortcuts()
    {
        lock (StartMenuGate)
        {
            if (_startMenu != null && DateTime.Now - _startMenuReadAt < TimeSpan.FromMinutes(5)) return _startMenu;
            var list = new List<Shortcut>();
            foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Programs), Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms) })
            {
                if (folder.Length == 0 || !Directory.Exists(folder)) continue;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(folder, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4 }))
                    {
                        var relative = file[folder.Length..];
                        if (relative.Contains(@"\Startup\", StringComparison.OrdinalIgnoreCase) || relative.Contains(@"\Chrome Apps\", StringComparison.OrdinalIgnoreCase)) continue;
                        var name = Path.GetFileNameWithoutExtension(file);
                        if (ExcludedShortcut.IsMatch(name)) continue;
                        var key = NameMatcher.Key(name);
                        if (key.Length > 0 && !list.Any(s => s.Key == key)) list.Add(new Shortcut(name, file, key));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Warn($"Start Menu folder not readable: {ex.Message}");
                }
            }
            _startMenu = list;
            _startMenuReadAt = DateTime.Now;
            return list;
        }
    }

    /// <summary>
    /// The one shortcut the spoken name clearly means: an exact key match (also with a Macedonian definite ending
    /// removed: «Телеграмот» → Telegram), else the most similar name if it reaches StartMenuThreshold and leads the
    /// next one by StartMenuLead. Null when unsure.
    /// </summary>
    static Shortcut? FindShortcut(List<string> nameKeys)
    {
        var variants = new List<string> { string.Join(' ', nameKeys) };
        var last = nameKeys[^1];
        if (last.Length > 4 && Regex.IsMatch(last, "(ot|ta|to|te)$"))
            variants.Add(string.Join(' ', nameKeys.Take(nameKeys.Count - 1).Append(last[..^2])));
        if (variants[0].Replace(" ", "").Length < 3) return null;

        var scored = StartMenuShortcuts()
            .Select(s => (s, Score: variants.Max(v => v == s.Key ? 1.0 : NameMatcher.Similarity(v.Replace(" ", ""), s.Key.Replace(" ", "")))))
            .OrderByDescending(x => x.Score).Take(2).ToList();
        if (scored.Count == 0 || scored[0].Score < StartMenuThreshold) return null;
        if (scored.Count > 1 && scored[1].Score > scored[0].Score - StartMenuLead) return null;
        return scored[0].s;
    }

    /// <summary>
    /// open_program found nothing sure: up to 3 Start Menu programs (and alias-table programs) whose names look like
    /// the spoken one (similarity ≥ 0.55), best first, for Claude to offer («Мислевте на Zoom Workplace?»).
    /// </summary>
    public static List<string> CloseCandidates(string spokenName, int max = 3)
    {
        var keys = Tokenize(spokenName).Where(w => !CliticKeys.Contains(w.Key)).Select(w => w.Key).ToList();
        if (keys.Count == 0) return new List<string>();
        var spoken = string.Join("", keys);
        var stripped = spoken.Length > 4 && Regex.IsMatch(spoken, "(ot|ta|to|te)$") ? spoken[..^2] : spoken;
        double Score(string key) => Math.Max(
            Math.Max(NameMatcher.Similarity(spoken, key.Replace(" ", "")), NameMatcher.Similarity(stripped, key.Replace(" ", ""))),
            key.Replace(" ", "").Contains(stripped, StringComparison.Ordinal) && stripped.Length >= 4 ? 0.8 : 0);
        return StartMenuShortcuts().Select(sc => (Name: sc.Name, Score: Score(sc.Key)))
            .Concat(Apps.Select(a => (Name: a.Names.FirstOrDefault(n => n.Any(char.IsAscii)) ?? a.Name, Score: a.Names.Max(n => Score(KeyOf(n))))))
            .Where(x => x.Score >= 0.55).OrderByDescending(x => x.Score)
            .Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(max).ToList();
    }

    // ---------------------------------------------------------------------------------------------- description

    /// <summary>Canonical text of a parse result, used by --test-fast and the self-test.</summary>
    public static string Describe(Command? c) => c == null ? "claude" : c.Intent switch
    {
        Intent.OpenApp when c.App != null => $"open_app:{c.App.Name}",
        Intent.OpenApp => $"open_app:startmenu:{c.Shortcut?.Name}",
        Intent.Weather => $"weather:place={(c.Place.Length > 0 ? c.Place : "-")}|day={(c.Day.Length > 0 ? c.Day : "today")}{(c.RainQuestion ? "|rain" : "")}",
        Intent.Media => $"media:{c.MediaAction}",
        Intent.Time => "time",
        Intent.Date => "date",
        Intent.WhereAmI => "where_am_i",
        Intent.Help => "help",
        Intent.ReadClipboard => "read_clipboard",
        Intent.VoiceControl => $"voice:{c.VoiceAction}",
        _ => "silence",
    };

    /// <summary>For --test-fast: what executing it would do (read-only checks, nothing is started).</summary>
    public static string Plan(Command c) => c.Intent switch
    {
        Intent.OpenApp => ResolveLaunch(c) is { } t ? $"would start: {t.Display} (target {t.Target})" : "program not found on this PC → Claude",
        Intent.Weather => $"would ask Open-Meteo for {(c.Place.Length > 0 ? c.Place : (UserFiles.ProfileField("city") is { Length: > 0 } city ? city + " (profile)" : "Скопје (default)"))}, day {(c.Day.Length > 0 ? c.Day : "today")}",
        Intent.Media => $"would send youtube_control {c.MediaAction} if a YouTube tab exists (else → Claude)",
        Intent.Time => "would say: " + TimeLine(DateTime.Now),
        Intent.Date => "would say: " + DateLine(DateTime.Now),
        Intent.WhereAmI => "would report the foreground window, NVDA focus and active reader/music",
        Intent.Help => "would speak contextual help",
        Intent.ReadClipboard => "would read clipboard text (or start ReadingQueue if longer than 350 characters)",
        Intent.VoiceControl => $"would run voice/NVDA setting action {c.VoiceAction}",
        _ => "would stop speaking (and interrupt a running turn; when idle and silent, pause a playing YouTube tab)",
    };

    // ---------------------------------------------------------------------------------------------- execution

    /// <summary>«Часот е точно 20.», «Часот е 20 и 5 минути.», «Часот е 20 и 15.»</summary>
    public static string TimeLine(DateTime now) => now.Minute switch
    {
        0 => $"Часот е точно {now.Hour}.",
        1 => $"Часот е {now.Hour} и 1 минута.",
        < 10 => $"Часот е {now.Hour} и {now.Minute} минути.",
        _ => $"Часот е {now.Hour} и {now.Minute}.",
    };
    public static string DateLine(DateTime now) => $"Денес е {now.ToString("dddd, d MMMM yyyy", Macedonian)}.";

    /// <summary>
    /// Executes a parsed command (not Silence: the Assistant handles that). Returns what was said, or null when it could
    /// not be done confidently, in which case the utterance goes to Claude.
    /// </summary>
    public static Task<Outcome?> ExecuteAsync(Command c, BrowserHost browser, YouTubePlayer youtube, CancellationToken cancel) =>
        ExecuteCoreAsync(c, browser, youtube, null, null, null, null, cancel);

    /// <summary>
    /// Executes a parsed command (not Silence: the Assistant handles that), including orientation, help, clipboard
    /// reading and instant voice/NVDA controls. Returns null to fall back to Claude.
    /// </summary>
    public static Task<Outcome?> ExecuteAsync(
        Command c,
        BrowserHost browser,
        YouTubePlayer youtube,
        Speech speech,
        SettingsController settingsController,
        ReadingQueue readingQueue,
        FacebookReader reader,
        CancellationToken cancel) =>
        ExecuteCoreAsync(c, browser, youtube, speech, settingsController, readingQueue, reader, cancel);

    static async Task<Outcome?> ExecuteCoreAsync(
        Command c,
        BrowserHost browser,
        YouTubePlayer youtube,
        Speech? speech,
        SettingsController? settingsController,
        ReadingQueue? readingQueue,
        FacebookReader? reader,
        CancellationToken cancel)
    {
        switch (c.Intent)
        {
            case Intent.Time:
            {
                var now = DateTime.Now;
                return new Outcome(TimeLine(now), $"му го кажа часот ({now:HH:mm})");
            }
            case Intent.Date:
            {
                var line = DateLine(DateTime.Now);
                return new Outcome(line, $"му кажа: „{line}“");
            }
            case Intent.Weather:
            {
                var line = await Weather.ShortSpokenAsync(c.Place, c.Day, c.RainQuestion, cancel);
                return line == null ? null : new Outcome(line, $"му ја кажа прогнозата: „{line}“");
            }
            case Intent.Media:
                return await MediaAsync(c.MediaAction, browser, youtube, cancel);
            case Intent.OpenApp:
                return Launch(c);
            case Intent.WhereAmI:
                return await WhereAmIAsync(browser, speech, readingQueue, reader);
            case Intent.Help:
                return HelpOutcome(reader, readingQueue);
            case Intent.ReadClipboard:
                return ReadClipboardOutcome(readingQueue);
            case Intent.VoiceControl:
                return settingsController == null ? null : await VoiceControlAsync(c.VoiceAction, settingsController);
            default:
                return null;
        }
    }

    static async Task<Outcome?> MediaAsync(string action, BrowserHost browser, YouTubePlayer youtube, CancellationToken cancel)
    {
        if (!browser.ListTabs().Any(t => YouTubePlayer.IsYouTube(t.Url))) return null; // nothing to control: Claude
        var (state, error) = await youtube.ControlStateAsync(action, waitAfterNext: false, cancel);
        if (state == null) { Logger.Info($"fast media {action}: {error} → Claude"); return null; }
        var volume = state["volume"]?.ToString();
        switch (action)
        {
            case "pause":
                return new Outcome("Паузирано.", "ја паузира музиката на YouTube");
            case "play":
                return new Outcome("Пуштено.", "ја пушти музиката на YouTube");
            case "next":
                return new Outcome("Следната песна.", "ја пушти следната песна на YouTube");
            case "previous":
                return new Outcome("Претходната песна.", "ја врати претходната песна на YouTube");
            case "volume_up":
                return new Outcome($"Погласно, јачина {volume} од 100.", "го засили звукот на YouTube");
            case "volume_down":
                return new Outcome($"Потивко, јачина {volume} од 100.", "го намали звукот на YouTube");
            case "forward":
                return new Outcome("Напред 10 секунди.", "премота 10 секунди напред на YouTube");
            case "back":
                return new Outcome("Назад 10 секунди.", "премота 10 секунди назад на YouTube");
            case "mute":
            {
                bool muted = state["muted"]?.GetValue<bool>() == true;
                return muted
                    ? new Outcome("Звукот на видеото е исклучен.", "го исклучи звукот на YouTube")
                    : new Outcome("Звукот на видеото е вклучен.", "го вклучи звукот на YouTube");
            }
            case "status":
            {
                var title = state["title"]?.ToString()?.Trim() ?? "";
                var channel = state["channel"]?.ToString()?.Trim() ?? "";
                bool paused = state["paused"]?.GetValue<bool>() == true;
                var name = title.Length > 0 ? $"„{title}“{(channel.Length > 0 ? ", " + channel : "")}" : "видео на YouTube";
                var line = paused ? $"Паузирано е: {name}." : $"Сега свири {name}.";
                return new Outcome(line, $"му кажа што свири на YouTube ({title})");
            }
            default:
                return null;
        }
    }

    static async Task<Outcome> WhereAmIAsync(BrowserHost browser, Speech? speech, ReadingQueue? readingQueue, FacebookReader? reader)
    {
        var focus = speech != null ? await speech.QueryFocusAsync(TimeSpan.FromMilliseconds(400)) : null;
        var win = focus?.Window is { Length: > 0 } fw ? fw : WindowFocus.Title(WindowFocus.Foreground());
        var parts = new List<string>();
        if (win.Length > 0)
        {
            var detail = focus?.Name is { Length: > 0 } name && !name.Equals(win, StringComparison.OrdinalIgnoreCase)
                ? $" на „{Shorten(name, 60)}“"
                : "";
            parts.Add($"Се наоѓате во „{Shorten(win, 80)}“{detail}.");
        }
        else
        {
            parts.Add("Не гледам отворен прозорец напред.");
        }

        if (reader?.IsActive == true)
            parts.Add("Вклучен е режимот за читање Фејсбук.");
        else if (readingQueue?.IsActive == true)
            parts.Add(readingQueue.CurrentTitle.Length > 0
                ? $"Вклучен е режимот за читање за „{Shorten(readingQueue.CurrentTitle, 60)}“."
                : "Вклучен е режимот за читање.");

        foreach (var tab in browser.ListTabs().Where(t => YouTubePlayer.IsYouTube(t.Url)))
        {
            if (await browser.IsPlayingAudioAsync(tab))
            {
                var title = tab.Title.Replace(" - YouTube", "", StringComparison.OrdinalIgnoreCase).Trim();
                parts.Add(title.Length > 0 ? $"Во позадина свири „{Shorten(title, 60)}“." : "Во позадина свири YouTube.");
                break;
            }
        }

        return new Outcome(string.Join(" ", parts), "му кажа каде се наоѓа");
    }

    static Outcome HelpOutcome(FacebookReader? reader, ReadingQueue? readingQueue)
    {
        if (reader?.IsActive == true)
            return new Outcome(
                "Во режимот за читање Фејсбук: допрете десен Контрол за следна објава, двапати за претходна. Држете Контрол за да прашате за сликата, коментарите или да ставите лајк. Кажете „излези“ за да излезете.",
                "му кажа помош за режимот за читање Фејсбук");
        if (readingQueue?.IsActive == true)
            return new Outcome(
                "Во режимот за читање: допрете десен Контрол за следен дел, двапати за претходен. Држете Контрол за да прашате нешто за текстот или да кажете „излези“.",
                "му кажа помош за режимот за читање");
        return new Outcome(
            "Држете го десниот Контрол и кажете што сакате: часот, времето, пушти музика, отвори програма, мејлови, документи или Фејсбук. Краток допир на Контрол го повторува последниот одговор или го запира помошникот. Можете и да кажете „каде сум“, „зборувај побрзо“ или „нов разговор“.",
            "му кажа кратка помош");
    }

    static Outcome ReadClipboardOutcome(ReadingQueue? readingQueue)
    {
        var text = ReadClipboardText();
        if (text.Length == 0) return new Outcome("Клипбордот е празен.", "му кажа дека клипбордот е празен");
        if (text.Length <= 350 || readingQueue == null) return new Outcome(text, "му го прочита клипбордот");
        readingQueue.Start("Клипборд", text, "од клипбордот");
        return new Outcome("", "го пушти клипбордот во режим за читање");
    }

    static string ReadClipboardText()
    {
        string text = "";
        var thread = new Thread(() =>
        {
            try
            {
                if (Clipboard.ContainsText()) text = Clipboard.GetText() ?? "";
            }
            catch (Exception ex)
            {
                Logger.Warn($"fast clipboard: {ex.Message}");
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(2));
        return text.Trim();
    }

    static async Task<Outcome?> VoiceControlAsync(string voiceAction, SettingsController settingsController)
    {
        var call = voiceAction switch
        {
            "faster" => ("set", "assistantRateOffset", "faster"),
            "slower" => ("set", "assistantRateOffset", "slower"),
            "much_faster" => ("set", "assistantRateOffset", "much faster"),
            "much_slower" => ("set", "assistantRateOffset", "much slower"),
            "louder" => ("set", "assistantVolumeOffset", "louder"),
            "quieter" => ("set", "assistantVolumeOffset", "quieter"),
            "stt_on" => ("set", "sttRealtime", "on"),
            "stt_off" => ("set", "sttRealtime", "off"),
            "focus_on" => ("set", "announceFocusAfterTurn", "on"),
            "focus_off" => ("set", "announceFocusAfterTurn", "off"),
            "deeper" => ("set", "assistantPitchOffset", "deeper"),
            "higher" => ("set", "assistantPitchOffset", "higher"),
            "same_voice" => ("set", "assistantVoice", "same"),
            "pitch_voice" => ("set", "assistantVoice", "pitch"),
            "nvda_faster" => ("set", "nvdaRate", "faster"),
            "nvda_slower" => ("set", "nvdaRate", "slower"),
            "nvda_louder" => ("set", "nvdaVolume", "louder"),
            "nvda_quieter" => ("set", "nvdaVolume", "quieter"),
            "undo" => ("undo", "", ""),
            "reset_voice" => ("reset_voice", "", ""),
            "progress_less" => ("set", "progressDetail", "less"),
            "progress_more" => ("set", "progressDetail", "more"),
            "progress_quiet" => ("set", "progressDetail", "quiet"),
            "progress_normal" => ("set", "progressDetail", "normal"),
            "progress_detailed" => ("set", "progressDetail", "detailed"),
            "ack_on" => ("set", "acknowledgeTasks", "on"),
            "ack_off" => ("set", "acknowledgeTasks", "off"),
            _ => ("", "", ""),
        };
        if (call.Item1.Length == 0) return null;
        var (_, spoken, done) = await settingsController.ExecuteAsync(call.Item1, call.Item2, call.Item3);
        return new Outcome(spoken, done.Length > 0 ? done : $"одговори на барањето за гласот ({voiceAction})");
    }

    static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>Pauses a YouTube tab that is playing sound (bare «стоп» while nothing else runs). True if it paused.</summary>
    public static async Task<bool> PauseIfPlayingAsync(BrowserHost browser, YouTubePlayer youtube, CancellationToken cancel)
    {
        var tabs = browser.ListTabs().Where(t => YouTubePlayer.IsYouTube(t.Url)).ToList();
        foreach (var tab in tabs)
            if (await browser.IsPlayingAudioAsync(tab))
                return await youtube.PauseTabAsync(tab, cancel);
        return false;
    }

    sealed record LaunchTarget(string Target, string Display);

    /// <summary>What would be started for an open_app command (checks only: file exists, App Paths, protocol registered).</summary>
    static LaunchTarget? ResolveLaunch(Command c)
    {
        if (c.Shortcut is { } s) return TargetAllowed(s.Path) ? new LaunchTarget(s.Path, s.Name) : null;
        if (c.App is not { } app) return null;
        foreach (var t in app.Targets)
        {
            switch (t.Kind)
            {
                case TargetKind.Exe:
                    foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.SystemDirectory })
                        if (File.Exists(Path.Combine(dir, t.Value))) return new LaunchTarget(Path.Combine(dir, t.Value), app.Name);
                    break;
                case TargetKind.AppPath:
                    foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
                    {
                        using var sub = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + t.Value);
                        if (sub?.GetValue("") is string path && File.Exists(path.Trim('"')))
                            return new LaunchTarget(path.Trim('"'), app.Name);
                    }
                    break;
                case TargetKind.StartMenu:
                    var key = NameMatcher.Key(t.Value);
                    if (StartMenuShortcuts().FirstOrDefault(x => x.Key == key) is { } shortcut && TargetAllowed(shortcut.Path))
                        return new LaunchTarget(shortcut.Path, app.Name);
                    break;
                case TargetKind.Uri:
                    return new LaunchTarget(t.Value, app.Name);
                case TargetKind.Protocol:
                    using (var proto = Registry.ClassesRoot.OpenSubKey(t.Value))
                        if (proto?.GetValue("URL Protocol") != null) return new LaunchTarget(t.Value + ":", app.Name);
                    break;
            }
        }
        return null;
    }

    /// <summary>A shortcut whose target is a shell, an uninstaller or a website app is never started (→ Claude).</summary>
    static bool TargetAllowed(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return !ExcludedTarget.IsMatch(path);
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return true;
            dynamic shell = Activator.CreateInstance(type)!;
            try
            {
                dynamic link = shell.CreateShortcut(path);
                string target = link.TargetPath ?? "";
                if (ExcludedTarget.IsMatch(target)) { Logger.Info($"fast open_app: shortcut {Path.GetFileName(path)} → {target} is excluded"); return false; }
                return true;
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not read shortcut {path}: {ex.Message}");
            return true; // the name was already checked against ExcludedShortcut
        }
    }

    static Outcome? Launch(Command c)
    {
        var target = ResolveLaunch(c);
        if (target == null) { Logger.Info($"fast open_app: {Describe(c)} not found on this PC → Claude"); return null; }
        try
        {
            // The app is in the background; let the new window take the foreground so NVDA lands on it.
            var windowsBefore = WindowFocus.TopWindows();
            WindowFocus.AllowNextForeground();
            using var process = Process.Start(new ProcessStartInfo(target.Target)
            {
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            });
            Logger.Info($"fast open_app: started {target.Target}");
            string? processHint = target.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(target.Target)
                : null;
            WindowFocus.FrontNewWindowSoon(windowsBefore, "fast open_app", processHint);
        }
        catch (Exception ex)
        {
            Logger.Error($"fast open_app: starting {target.Target} failed", ex);
            return null;
        }
        if (c.App is { } app)
        {
            var verb = app.Gender switch { Gender.Feminine => "Ја", Gender.Plural => "Ги", _ => "Го" };
            return new Outcome($"{verb} отворив {app.Name}.", $"{verb.ToLowerInvariant()} отвори {app.Name}");
        }
        return new Outcome($"Отворено: {target.Display}.", $"ја отвори програмата {target.Display}");
    }
}
