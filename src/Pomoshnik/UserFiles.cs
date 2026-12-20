using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Pomoshnik;

/// <summary>
/// contacts.json and profile.json: small files a helper fills in with the Contacts/Profile window or Notepad
/// (--edit-contacts, --edit-profile), or the user updates by voice via change_setting.
/// They are JSON with // comments and trailing commas allowed.
/// </summary>
static class UserFiles
{
    public const string ContactsTemplate = """
        // Контакти за Помошник / Contacts for Pomoshnik
        //
        // Македонски: Тука запишете ги луѓето на кои тој им пишува. Помошникот ги бара по име, прекар,
        // на кирилица или латиница («Марија», «Marija», «Maria»), пред да испрати е-пошта или порака.
        // Секој контакт е во { }, одделени со запирка. Редовите што почнуваат со // се коментари.
        // Избришете ги // пред примерот подолу и сменете ги податоците. Зачувајте (Ctrl+S) и затворете.
        //
        // English: List the people he writes to. The assistant looks them up by name or nickname, in
        // Cyrillic or Latin, before it sends an email or message. Each contact is one { } block, separated
        // by commas. Lines starting with // are comments. Remove the // in front of the example below and
        // change the details. Save (Ctrl+S) and close. Changes are used at once, no restart needed.
        {
          "contacts": [
            // {
            //   "name": "Марија Петровска",
            //   "nicknames": ["Маре", "сестра ми"],
            //   "emails": ["marija.petrovska@example.com"],
            //   "phones": ["+389 70 123 456"],
            //   "note": "сестра"
            // },
          ]
        }
        """;

    public const string ProfileTemplate = """
        // За корисникот / About the user
        //
        // Македонски: Овие податоци му помагаат на Помошникот да го знае (име, град, омилени канали и
        // страници). Пополнете ги полињата меѓу наводниците. Празните полиња не се користат.
        // Редовите што почнуваат со // се коментари. Зачувајте (Ctrl+S) и затворете.
        //
        // helperName / helperPhone: кој да го повика кога нешто треба да се поправи (на пример «Марко»,
        // «070 123 456»). Помошникот тоа го кажува во пораките за грешка.
        //
        // English: This helps the assistant know him (name, city, favourite channels and sites). Fill in
        // the fields between the quotes; empty fields are ignored. Lines starting with // are comments.
        // helperName / helperPhone: who he should call when something needs fixing; the assistant says it in
        // its error messages.
        {
          "helperName": "",
          "helperPhone": "",
          "name": "",
          "city": "",
          "favouriteYouTubeChannels": [],
          "favouriteRadioOrTv": [],
          "favouriteSites": [],
          "notes": ""
        }
        """;

    static readonly JsonDocumentOptions Tolerant = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    const string ContactsHeader =
        "// Контакти за Помошник / Contacts for Pomoshnik\n" +
        "// Уредете тука или преку «Помошник – контакти». Промените важат веднаш.\n";

    public sealed record Contact(string Name, IReadOnlyList<string> Nicknames, IReadOnlyList<string> Emails,
                                 IReadOnlyList<string> Phones, string Note);

    /// <summary>--edit-contacts / --edit-profile: create the commented template if missing, then open it in Notepad.</summary>
    public static int Edit(string file, string template)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (!File.Exists(file)) File.WriteAllText(file, template + Environment.NewLine, new UTF8Encoding(true));
            Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { file }, UseShellExecute = true });
            Console.WriteLine(file);
            return 0;
        }
        catch (Exception ex)
        {
            Logger.Error($"Could not open {file}", ex);
            Console.WriteLine($"Could not open {file}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>The contacts, or null when the file is missing. Throws JsonException (with a line number) when it is broken.</summary>
    public static List<Contact>? LoadContacts()
    {
        if (!File.Exists(AppPaths.ContactsFile)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(AppPaths.ContactsFile), Tolerant);
        var list = new List<Contact>();
        var root = doc.RootElement;
        var items = root.ValueKind == JsonValueKind.Array ? root
            : root.TryGetProperty("contacts", out var c) && c.ValueKind == JsonValueKind.Array ? c : default;
        if (items.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = Text(item, "name");
            if (name.Length == 0) continue;
            list.Add(new Contact(name, Texts(item, "nicknames"), Texts(item, "emails").Concat(Texts(item, "email")).ToList(),
                                 Texts(item, "phones").Concat(Texts(item, "phone")).ToList(), Text(item, "note")));
        }
        return list;
    }

    /// <summary>Saves the contact list atomically to contacts.json (UTF-8 without BOM, preserving a short header comment).</summary>
    public static void SaveContacts(IReadOnlyList<Contact> contacts)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.ContactsFile)!);
        var payload = new
        {
            contacts = contacts.Select(c => new
            {
                name = c.Name,
                nicknames = c.Nicknames,
                emails = c.Emails,
                phones = c.Phones,
                note = c.Note,
            }).ToList(),
        };
        var text = ContactsHeader + JsonSerializer.Serialize(payload, WriteOptions) + Environment.NewLine;
        var tmp = AppPaths.ContactsFile + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, AppPaths.ContactsFile, overwrite: true);
    }

    /// <summary>Adds a new contact or updates an existing case-insensitive Name match (merging non-empty fields).</summary>
    public static string UpsertContact(string name, IReadOnlyList<string> nicknames, IReadOnlyList<string> emails,
                                       IReadOnlyList<string> phones, string note)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) return "Не е наведено име за контактот.";

        var cleanNicknames = CleanList(nicknames);
        var cleanEmails = CleanList(emails);
        var cleanPhones = CleanList(phones);
        var cleanNote = (note ?? "").Trim();

        List<Contact> contacts;
        try
        {
            contacts = LoadContacts() ?? new List<Contact>();
        }
        catch (JsonException ex)
        {
            Logger.Error("contacts.json is not valid during UpsertContact", ex);
            return $"Датотеката со контакти има грешка (ред {ex.LineNumber + 1}). {Helper.ContactLine()}";
        }

        int idx = contacts.FindIndex(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        bool updated = idx >= 0;
        string savedName;
        if (updated)
        {
            var existing = contacts[idx];
            savedName = existing.Name;
            contacts[idx] = new Contact(
                existing.Name,
                MergeLists(existing.Nicknames, cleanNicknames),
                MergeLists(existing.Emails, cleanEmails),
                MergeLists(existing.Phones, cleanPhones),
                cleanNote.Length > 0 ? cleanNote : existing.Note);
        }
        else
        {
            savedName = name;
            contacts.Add(new Contact(name, cleanNicknames, cleanEmails, cleanPhones, cleanNote));
        }

        try
        {
            SaveContacts(contacts);
            Logger.Info($"contacts.json: {(updated ? "updated" : "added")} «{savedName}»");
            return updated ? $"Контактот {savedName} е ажуриран." : $"Контактот {savedName} е зачуван.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Error("Could not save contacts.json", ex);
            return "Не можев да ги зачувам контактите.";
        }
    }

    /// <summary>Removes a contact by exact Name or high-confidence NameMatcher match (Score >= 0.9).</summary>
    public static string DeleteContact(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) return "Не е наведено име за бришење.";

        List<Contact>? contacts;
        try
        {
            contacts = LoadContacts();
        }
        catch (JsonException ex)
        {
            Logger.Error("contacts.json is not valid during DeleteContact", ex);
            return $"Датотеката со контакти има грешка (ред {ex.LineNumber + 1}). {Helper.ContactLine()}";
        }
        if (contacts == null || contacts.Count == 0)
            return "Нема внесени контакти.";

        int idx = contacts.FindIndex(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            var best = contacts
                .Select((c, i) => (Index: i, Score: new[] { c.Name }.Concat(c.Nicknames).Max(n => NameMatcher.Score(name, n))))
                .Where(x => x.Score >= 0.9)
                .OrderByDescending(x => x.Score)
                .Take(2)
                .ToList();
            if (best.Count == 1 || (best.Count > 1 && best[0].Score - best[1].Score >= 0.08))
                idx = best[0].Index;
            else if (best.Count > 1)
                return $"Има повеќе слични контакти ({contacts[best[0].Index].Name} и {contacts[best[1].Index].Name}). Кажете го точното име и презиме.";
        }

        if (idx < 0) return $"Не најдов контакт „{name}“.";

        var removed = contacts[idx];
        contacts.RemoveAt(idx);
        try
        {
            SaveContacts(contacts);
            Logger.Info($"contacts.json: deleted «{removed.Name}»");
            return $"Контактот {removed.Name} е избришан.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Error("Could not save contacts.json after delete", ex);
            return "Не можев да го избришам контактот.";
        }
    }

    static List<string> CleanList(IReadOnlyList<string>? items)
    {
        var result = new List<string>();
        if (items == null) return result;
        foreach (var raw in items)
        {
            var trimmed = (raw ?? "").Trim();
            if (trimmed.Length > 0 && !result.Any(x => x.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                result.Add(trimmed);
        }
        return result;
    }

    static List<string> MergeLists(IReadOnlyList<string> existing, IReadOnlyList<string> incoming)
    {
        var result = new List<string>(existing);
        foreach (var item in incoming)
            if (!result.Any(x => x.Equals(item, StringComparison.OrdinalIgnoreCase)))
                result.Add(item);
        return result;
    }

    /// <summary>
    /// find_contact: candidates for a spoken name, best first, as text for Claude. Names and nicknames are compared
    /// with NameMatcher (Cyrillic/Latin, misheard spellings); an email address or phone digits also match.
    /// </summary>
    public static string FindContact(string query)
    {
        List<Contact>? contacts;
        try
        {
            contacts = LoadContacts();
        }
        catch (JsonException ex)
        {
            Logger.Error("contacts.json is not valid", ex);
            return $"Датотеката со контакти има грешка (ред {ex.LineNumber + 1}). Кажи му: «Списокот со контакти има грешка. {Helper.ContactLine()}» Не погодувај адреса.";
        }
        if (contacts == null || contacts.Count == 0)
            return "Нема внесени контакти (ги внесува тој што му помага, од Старт менито: Помошник – контакти). " +
                   "Не погодувај адреса: прашај го за адресата и потврди ја буква по буква.";

        var digits = new string(query.Where(char.IsDigit).ToArray());
        var scored = contacts
            .Select(c =>
            {
                double score = new[] { c.Name }.Concat(c.Nicknames).Max(n => NameMatcher.Score(query, n));
                if (c.Emails.Any(e => e.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
                                      NameMatcher.Score(query, e.Split('@')[0]) >= 0.9))
                    score = Math.Max(score, 0.95);
                if (digits.Length >= 6 && c.Phones.Any(p => new string(p.Where(char.IsDigit).ToArray()).EndsWith(digits)))
                    score = 1;
                return (Contact: c, Score: score);
            })
            .Where(x => x.Score >= 0.72)
            .OrderByDescending(x => x.Score)
            .Take(5)
            .ToList();

        if (scored.Count == 0)
            return $"Нема контакт што личи на „{query}“ (вкупно {contacts.Count} контакти). Прашај го повторно за името или за адресата.";

        // A clear winner: at least 0.12 better than the next one.
        bool clear = scored.Count == 1 || scored[0].Score - scored[1].Score >= 0.12;
        var lines = scored.Select(x => Describe(x.Contact, x.Score));
        var header = clear
            ? "Најден контакт (ако има повеќе адреси, прашај која):"
            : $"Повеќе можни контакти ({scored.Count}). Прашај го кој од нив, со име и презиме:";
        return header + "\n" + string.Join("\n", lines);
    }

    static string Describe(Contact c, double score)
    {
        var parts = new List<string> { c.Name };
        if (c.Nicknames.Count > 0) parts.Add("прекари: " + string.Join(", ", c.Nicknames));
        if (c.Emails.Count > 0) parts.Add("е-пошта: " + string.Join(", ", c.Emails));
        if (c.Phones.Count > 0) parts.Add("телефон: " + string.Join(", ", c.Phones));
        if (c.Note.Length > 0) parts.Add("забелешка: " + c.Note);
        return $"- {string.Join("; ", parts)} (сличност {score:0.00})";
    }

    /// <summary>about_user: the filled-in fields of profile.json as plain text.</summary>
    public static string AboutUser()
    {
        if (!File.Exists(AppPaths.ProfileFile))
            return "Нема внесени податоци за корисникот (profile.json). Некој што му помага може да ги внесе со Pomoshnik.exe --edit-profile.";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(AppPaths.ProfileFile), Tolerant);
            var labels = new Dictionary<string, string>
            {
                ["name"] = "Име", ["city"] = "Град", ["favouriteYouTubeChannels"] = "Омилени канали на YouTube",
                ["favouriteRadioOrTv"] = "Омилено радио и телевизија", ["favouriteSites"] = "Омилени страници", ["notes"] = "Белешки",
                ["helperName"] = "Кој му помага", ["helperPhone"] = "Телефон на тој што му помага",
            };
            var lines = new List<string>();
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                var value = property.Value.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", property.Value.EnumerateArray().Select(v => v.ToString()).Where(v => v.Trim().Length > 0))
                    : property.Value.ToString().Trim();
                if (value.Length == 0) continue;
                lines.Add($"{(labels.TryGetValue(property.Name, out var label) ? label : property.Name)}: {value}");
            }
            return lines.Count > 0 ? string.Join("\n", lines) : "Датотеката за корисникот е празна.";
        }
        catch (JsonException ex)
        {
            Logger.Error("profile.json is not valid", ex);
            return $"Датотеката за корисникот има грешка (ред {ex.LineNumber + 1}).";
        }
    }

    /// <summary>A text field of profile.json, or "" (missing file or field, broken JSON).</summary>
    public static string ProfileField(string name)
    {
        try
        {
            if (!File.Exists(AppPaths.ProfileFile)) return "";
            using var doc = JsonDocument.Parse(File.ReadAllText(AppPaths.ProfileFile), Tolerant);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? Text(doc.RootElement, name) : "";
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return "";
        }
    }

    static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";

    static List<string> Texts(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return new List<string>();
        if (v.ValueKind == JsonValueKind.String) return new List<string> { (v.GetString() ?? "").Trim() };
        if (v.ValueKind != JsonValueKind.Array) return new List<string>();
        return v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => (x.GetString() ?? "").Trim()).Where(x => x.Length > 0).ToList();
    }
}

/// <summary>
/// Who to call when something needs a person to fix it (Claude login, ElevenLabs key, Claude not starting, the
/// Facebook reader). Every such spoken message ends with <see cref="ContactLine"/>, so they are all the same.
/// </summary>
static class Helper
{
    /// <summary>«Јавете му се на Марко на 070, 123, 456 за да го поправи.» or, without profile.json helper fields,
    /// «Контактирајте ги луѓето што ви го инсталираа Помошникот.»</summary>
    public static string ContactLine()
    {
        var name = UserFiles.ProfileField("helperName");
        var phone = SpokenPhone(UserFiles.ProfileField("helperPhone"));
        if (name.Length > 0 && phone.Length > 0) return $"Јавете се на {name}, на {phone}, за да се поправи.";
        if (name.Length > 0) return $"Јавете се на {name} за да се поправи.";
        if (phone.Length > 0) return $"Јавете се на {phone} за да се поправи.";
        return "Контактирајте ги луѓето што ви го инсталираа Помошникот.";
    }

    /// <summary>Digit groups with pauses: "070123456" → "070, 123, 456"; "+389 70 123 456" → "+389, 70, 123, 456".</summary>
    public static string SpokenPhone(string phone)
    {
        phone = phone.Trim();
        if (phone.Length == 0) return "";
        var groups = System.Text.RegularExpressions.Regex.Split(phone, @"[\s\-/.()]+").Where(g => g.Length > 0).ToList();
        if (groups.Count == 1 && groups[0].TrimStart('+').Length > 4)
        {
            var digits = groups[0];
            groups = new List<string>();
            int i = 0;
            while (digits.Length - i > 4) { groups.Add(digits.Substring(i, 3)); i += 3; }
            groups.Add(digits[i..]);
        }
        return string.Join(", ", groups);
    }
}
