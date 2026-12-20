using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// Voice control of Pomoshnik (tool change_setting, fast commands «зборувај побрзо», «врати како што беше»): every
/// change is applied live, saved (settings.json, profile.json, contacts.json, NVDA's own configuration), spoken back
/// (a voice change is confirmed in the NEW voice, «Вака зборувам сега.») and can be undone. The undo history is a small
/// stack in memory; the previous value of the last change is also kept in settings.json (previousValues /
/// lastVoiceChange), so «врати како што беше» works after a restart too.
///
/// Which changes need his yes first is decided by PermissionGate.CheckChangeSetting (this class trusts that), except
/// the things that can never be changed by voice, which are refused here as well (the ElevenLabs key, opting out of
/// confirmations for sending, posting, deleting, paying or buying).
///
/// Settings table (name, bounds, step) — keep ARCHITECTURE.md "Voice control of settings" in step:
///   assistantRateOffset   -40..40, step 10 («многу» 20)        assistantPitchOffset  -40..40, step 5 («многу» 10)
///   assistantVolumeOffset -50..0, step 10                       assistantVoice        pitch | same
///   nvdaRate              10..100, step 10, ≤ 40 per change     nvdaVolume            20..100, step 10
///   nvdaPitch             10..90, step 5                         nvdaRateBoost         on | off (if the synth has it)
///   duckLevel             0..100, step 10                        earconVolume          0..100, step 25
///   sttRealtime, announceFocusAfterTurn, fastCommands, autoListenAfterQuestion   on | off
///   idleResetMinutes      0..240                                 city, name            profile.json
///   progressDetail        quiet | normal | detailed, less / more = one step     acknowledgeTasks   on | off
///   helperName, helperPhone, model, effort, googleConnectors, stopAsking (confirmed)   askAgain (tightening, allowed)
/// </summary>
sealed class SettingsController
{
    const int MaxUndo = 10;
    const string PreviousValuesField = "previousValues";
    const string LastChangeField = "lastVoiceChange";

    public const string ElevenLabsRefusal =
        "Клучот за ElevenLabs не се менува со глас: тоа го прави тој што ви помага, при поставувањето на Помошникот.";

    public static readonly string[] Keys =
    {
        "assistantRateOffset", "assistantPitchOffset", "assistantVolumeOffset", "assistantVoice", "nvdaRate", "nvdaVolume",
        "nvdaPitch", "nvdaRateBoost", "duckLevel", "earconVolume", "sttRealtime", "announceFocusAfterTurn", "fastCommands",
        "autoListenAfterQuestion", "idleResetMinutes", "progressDetail", "acknowledgeTasks", "city", "name", "helperName", "helperPhone", "model", "effort",
        "googleConnectors", "stopAsking", "askAgain",
    };

    /// <summary>Field names that are secrets: refused with ElevenLabsRefusal.</summary>
    public static bool IsSecretKey(string key)
    {
        var k = key.Replace("_", "").Replace("-", "").Replace(" ", "").ToLowerInvariant();
        return k.Contains("elevenlabs") || k.Contains("apikey") || k.Contains("key") && !k.Contains("keyboard") || k.Contains("token") || k.Contains("password");
    }

    sealed record Change(string Name, JsonNode? Old, Func<Task>? Custom = null);

    readonly Settings _settings;
    readonly Speech _speech;
    readonly Func<string>? _rateLimitProvider;
    readonly object _undoGate = new();
    readonly LinkedList<Change> _undo = new();

    /// <summary>model, effort or googleConnectors changed: the Claude process must restart (Assistant does it after the turn).</summary>
    public event Action<string>? RestartNeeded;

    public SettingsController(Settings settings, Speech speech, Func<string>? rateLimitProvider = null)
    {
        _settings = settings;
        _speech = speech;
        _rateLimitProvider = rateLimitProvider;
    }

    /// <summary>
    /// Applies one voice-requested change (or get / undo / reset_voice / a contact edit).
    /// Returns (Ok, the Macedonian line to say, a short summary for the next turn's context).
    /// </summary>
    public async Task<(bool Ok, string Spoken, string Done)> ExecuteAsync(string action, string key, string value, JsonObject? rawArgs = null)
    {
        var act = (action ?? "").Trim().ToLowerInvariant();
        var k = (key ?? "").Trim();
        var v = (value ?? "").Trim();
        try
        {
            return act switch
            {
                "get" => (true, await GetAsync(k), ""),
                "undo" => await UndoAsync(),
                "reset_voice" => ResetVoice(),
                "add_contact" or "update_contact" => UpsertContact(k, v, rawArgs),
                "delete_contact" => DeleteContact(k, v, rawArgs),
                "set" => await SetAsync(k, v, rawArgs),
                _ => (false, "Непозната акција за поставките.", ""),
            };
        }
        catch (Exception ex)
        {
            Logger.Error($"SettingsController: {act} {k} failed", ex);
            return (false, "Не успеав да ја сменам поставката.", "");
        }
    }

    // ------------------------------------------------------------------------------------------------ status / get

    /// <summary>get_status: model, connectors, Claude limit, NVDA bridge, voice, recognition, ducking, profile.</summary>
    public string GetStatusSummary()
    {
        var parts = new List<string>
        {
            $"Модел: {_settings.Model}, напор: {_settings.Effort}.",
            ConnectorsLine(),
            _rateLimitProvider?.Invoke()?.Trim() is { Length: > 0 } limit ? limit : "За лимитот на Claude сè уште немам податоци; се дознава по првиот одговор.",
            _speech.BridgeConnected ? "Мостот со NVDA е поврзан." : "Мостот со NVDA не е поврзан; зборувам преку NVDA на постариот начин.",
            _settings.AssistantVoice == "same"
                ? "Гласот на помошникот е ист како NVDA."
                : $"Глас на помошникот: висина {_settings.AssistantPitchOffset}, брзина {_settings.AssistantRateOffset}, јачина {_settings.AssistantVolumeOffset}.",
            $"Брзо препознавање на говор: {OnOff(_settings.SttRealtime)}. Брзи команди: {OnOff(_settings.FastCommands)}.",
            _settings.DuckLevel >= 100 ? "Стишување на музиката: исклучено." : $"Музиката се стишува на {_settings.DuckLevel} проценти.",
            $"Најава каде сте по одговорот: {OnOff(_settings.AnnounceFocusAfterTurn)}.",
            _settings.ProgressDetail switch
            {
                ProgressDetail.Quiet => "Додека работам: тивко.",
                ProgressDetail.Detailed => "Додека работам: детално, секој чекор.",
                _ => "Додека работам: нормално, кога почнувам нешто ново.",
            },
            $"Кажување што ќе правам на почетокот на задачата: {OnOff(_settings.AcknowledgeTasks)}.",
        };
        if (_settings.ConfirmOptOuts.Count > 0)
            parts.Add("Не прашувам пред: " + string.Join(", ", _settings.ConfirmOptOuts.Select(c => PermissionGate.OptOutCategories[c])) + ".");
        if (UserFiles.ProfileField("city") is { Length: > 0 } city) parts.Add($"Град: {city}.");
        return string.Join(" ", parts);
    }

    string ConnectorsLine()
    {
        if (!_settings.GoogleConnectors) return "Google конекторите се исклучени во поставките.";
        try
        {
            if (File.Exists(AppPaths.ConnectorStatusFile) && JsonNode.Parse(File.ReadAllText(AppPaths.ConnectorStatusFile)) is JsonObject json &&
                json["connectors"] is JsonArray list)
            {
                var connected = list.Where(c => c?["status"]?.ToString() == "connected")
                    .Select(c => (c?["name"]?.ToString() ?? "").Replace("claude.ai ", "")).Where(n => n.Length > 0).ToList();
                return connected.Count > 0 ? $"Поврзани конектори: {string.Join(", ", connected)}." : "Ниеден Google конектор не е поврзан.";
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return "Не знам дали конекторите се поврзани.";
    }

    static string OnOff(bool b) => b ? "вклучено" : "исклучено";

    async Task<string> GetAsync(string key)
    {
        if (key.Length == 0) return GetStatusSummary();
        if (IsSecretKey(key)) return ElevenLabsRefusal;
        switch (key.ToLowerInvariant())
        {
            case "nvdarate" or "nvdavolume" or "nvdapitch" or "nvdarateboost":
                var s = await _speech.NvdaSpeechAsync();
                if (s == null) return "Мостот со NVDA не е поврзан, па не ги знам поставките на NVDA.";
                return $"NVDA: брзина {s.Rate?.ToString() ?? "нема"}, јачина {s.Volume?.ToString() ?? "нема"}, висина {s.Pitch?.ToString() ?? "нема"}" +
                       (s.RateBoost is { } b ? $", забрзување {OnOff(b)}" : "") + $", синтисајзер {s.Synth}.";
            case "city" or "name" or "helpername" or "helperphone":
                var field = CanonicalProfileField(key);
                var val = UserFiles.ProfileField(field);
                return val.Length > 0 ? $"{field}: {val}" : $"{field}: не е внесено";
            case "stopasking" or "askagain":
                return _settings.ConfirmOptOuts.Count == 0 ? "Прашувам пред сè што треба да се потврди." :
                    "Не прашувам пред: " + string.Join(", ", _settings.ConfirmOptOuts.Select(c => PermissionGate.OptOutCategories[c])) + ".";
            default:
                var raw = _settings.GetRaw(key);
                return raw != null ? $"{key}: {raw.ToJsonString()}" : $"{key}: стандардна вредност. " + GetStatusSummary();
        }
    }

    // ------------------------------------------------------------------------------------------------ undo

    async Task<(bool Ok, string Spoken, string Done)> UndoAsync()
    {
        Change? change;
        lock (_undoGate)
        {
            change = _undo.Last?.Value;
            if (change != null) _undo.RemoveLast();
        }
        if (change == null)
        {
            // After a restart: the previous value of the last change, kept in settings.json.
            var name = _settings.GetRaw(LastChangeField)?.ToString();
            if (string.IsNullOrEmpty(name) || _settings.GetRaw(PreviousValuesField) is not JsonObject previous || !previous.ContainsKey(name))
                return (false, "Нема претходна промена за враќање.", "");
            change = new Change(name, previous[name]?.DeepClone());
        }

        // Undoing «пак прашувај ме пред …» would switch a confirmation off without his yes: not by undo.
        if (change.Name == "confirmOptOuts" && (change.Old as JsonArray)?.Count > _settings.ConfirmOptOuts.Count)
            return (false, "Пак ве прашувам пред тоа. Ако не сакате, кажете ми од што да не ве прашувам, па ќе ве прашам дали сте сигурни.", "");
        if (change.Custom != null) await change.Custom();
        else if (!await RestoreAsync(change.Name, change.Old)) return (false, "Не успеав да ја вратам претходната поставка.", "");
        _settings.SaveRaw(LastChangeField, null);
        Logger.Info($"SettingsController: undid {change.Name} (back to {change.Old?.ToJsonString() ?? "default"})");
        return (true, "Вратено е како што беше.", $"ја врати претходната вредност на {change.Name}");
    }

    async Task<bool> RestoreAsync(string name, JsonNode? old)
    {
        if (name.StartsWith("profile.", StringComparison.Ordinal))
        {
            WriteProfileField(name["profile.".Length..], old?.ToString() ?? "");
            return true;
        }
        if (name.StartsWith("nvda.", StringComparison.Ordinal))
        {
            int? i = old is JsonValue v && v.TryGetValue(out int n) ? n : null;
            bool? b = old is JsonValue bv && bv.TryGetValue(out bool bb) ? bb : null;
            var state = name switch
            {
                "nvda.rate" => await _speech.NvdaSpeechAsync(rate: i),
                "nvda.volume" => await _speech.NvdaSpeechAsync(volume: i),
                "nvda.pitch" => await _speech.NvdaSpeechAsync(pitch: i),
                _ => await _speech.NvdaSpeechAsync(rateBoost: b),
            };
            return state != null;
        }
        _settings.SaveRaw(name, old?.DeepClone());
        ApplyLive(name);
        return true;
    }

    /// <summary>Pushes the undo entry and keeps the previous value on disk (not for contacts: their undo is in memory).</summary>
    void Remember(string name, JsonNode? old, Func<Task>? custom = null)
    {
        lock (_undoGate)
        {
            _undo.AddLast(new Change(name, old?.DeepClone(), custom));
            while (_undo.Count > MaxUndo) _undo.RemoveFirst();
        }
        if (custom != null) return;
        var previous = _settings.GetRaw(PreviousValuesField) as JsonObject ?? new JsonObject();
        previous[name] = old?.DeepClone();
        _settings.SaveRaw(PreviousValuesField, previous);
        _settings.SaveRaw(LastChangeField, JsonValue.Create(name));
    }

    /// <summary>Makes a settings.json change take effect now.</summary>
    void ApplyLive(string field)
    {
        switch (field)
        {
            case "duckLevel": AudioDucker.Current?.SetLevel(_settings.DuckLevel); break;
            case "model" or "effort" or "googleConnectors": RestartNeeded?.Invoke(field); break;
        }
        _speech.ApplySettings(_settings); // voice, pitch, rate, volume, focus announcement, earcon volume
    }

    (bool, string, string) SetField(string field, JsonNode newValue, string spoken, string done)
    {
        var old = _settings.GetRaw(field);
        if (old != null && JsonNode.DeepEquals(old, newValue)) return (true, spoken, "");
        _settings.SaveRaw(field, newValue);
        ApplyLive(field);
        Remember(field, old);
        Logger.Info($"SettingsController: {field} {old?.ToJsonString() ?? "default"} -> {newValue.ToJsonString()}");
        return (true, spoken, done);
    }

    (bool Ok, string Spoken, string Done) ResetVoice()
    {
        var oldVoice = _settings.GetRaw("assistantVoice");
        var oldPitch = _settings.GetRaw("assistantPitchOffset");
        var oldRate = _settings.GetRaw("assistantRateOffset");
        var oldVolume = _settings.GetRaw("assistantVolumeOffset");
        foreach (var f in new[] { "assistantVoice", "assistantPitchOffset", "assistantRateOffset", "assistantVolumeOffset" }) _settings.SaveRaw(f, null);
        _speech.ApplySettings(_settings);
        Remember("assistantVoice", oldVoice, () =>
        {
            _settings.SaveRaw("assistantVoice", oldVoice);
            _settings.SaveRaw("assistantPitchOffset", oldPitch);
            _settings.SaveRaw("assistantRateOffset", oldRate);
            _settings.SaveRaw("assistantVolumeOffset", oldVolume);
            _speech.ApplySettings(_settings);
            return Task.CompletedTask;
        });
        Logger.Info("SettingsController: assistant voice reset to defaults");
        return (true, "Вака зборувам сега, со стандардниот глас.", "го врати стандардниот глас на помошникот");
    }

    // ------------------------------------------------------------------------------------------------ set

    static readonly string[] UpWords = { "faster", "побрзо", "побрз", "побргу", "higher", "повисоко", "повисок", "louder", "погласно", "појако", "посилно", "up", "more", "+" };
    static readonly string[] DownWords = { "slower", "побавно", "поспоро", "поспор", "deeper", "lower", "подлабоко", "подлабок", "пониско", "понизок", "quieter", "потивко", "послабо", "down", "-" };

    async Task<(bool Ok, string Spoken, string Done)> SetAsync(string key, string value, JsonObject? rawArgs)
    {
        if (IsSecretKey(key)) return (false, ElevenLabsRefusal, "");
        var k = key.ToLowerInvariant();
        switch (k)
        {
            case "assistantrateoffset":
                return Offset("assistantRateOffset", _settings.AssistantRateOffset, -40, 40, 10, 0, value, rawArgs, "брзината на гласот",
                    "Ова е најбрзото што можам.", "Ова е најбавното што можам.");
            case "assistantpitchoffset":
                return Offset("assistantPitchOffset", _settings.AssistantPitchOffset, -40, 40, 5, -12, value, rawArgs, "висината на гласот",
                    "Ова е највисокиот глас што можам.", "Ова е најдлабокиот глас што можам.");
            case "assistantvolumeoffset":
                return Offset("assistantVolumeOffset", _settings.AssistantVolumeOffset, -50, 0, 10, 0, value, rawArgs, "јачината на гласот",
                    "Веќе зборувам гласно колку NVDA; погласно може само NVDA да зборува.", "Ова е најтивкото што можам.");

            case "assistantvoice":
            {
                string? newVal = value.ToLowerInvariant() switch
                {
                    "pitch" or "различен" or "посебен" or "понизок" or "друг" => "pitch",
                    "same" or "ист" or "nvda" or "истиот" => "same",
                    _ => null,
                };
                if (newVal == null) return (false, "Гласот може да биде посебен или ист како NVDA.", "");
                return SetField("assistantVoice", JsonValue.Create(newVal),
                    newVal == "same" ? "Вака зборувам сега, со гласот на NVDA." : "Вака зборувам сега, со посебен глас.",
                    $"го смени гласот на помошникот на {newVal}");
            }

            case "nvdarate": return await NvdaAsync("rate", value, rawArgs, step: 10, "брзината на NVDA");
            case "nvdavolume": return await NvdaAsync("volume", value, rawArgs, step: 10, "јачината на NVDA");
            case "nvdapitch": return await NvdaAsync("pitch", value, rawArgs, step: 5, "висината на NVDA");
            case "nvdarateboost":
            {
                if (!TryParseBool(value, rawArgs, out bool on)) return (false, "Кажете дали забрзувањето на NVDA да биде вклучено или исклучено.", "");
                var before = await _speech.NvdaSpeechAsync();
                if (before == null) return (false, "Мостот со NVDA не е поврзан, па не можам да ги сменам поставките на NVDA.", "");
                if (before.RateBoost == null) return (false, $"Синтисајзерот {before.Synth} нема забрзување.", "");
                var after = await _speech.NvdaSpeechAsync(rateBoost: on);
                if (after == null) return (false, "NVDA не одговори.", "");
                if (before.RateBoost != after.RateBoost) Remember("nvda.rateBoost", JsonValue.Create(before.RateBoost.Value));
                return (true, $"Забрзувањето на NVDA е {(after.RateBoost == true ? "вклучено" : "исклучено")}.", $"го {(on ? "вклучи" : "исклучи")} забрзувањето на NVDA");
            }

            case "ducklevel":
            {
                int oldVal = _settings.DuckLevel, newVal;
                var norm = value.ToLowerInvariant();
                // «намали ја музиката помалку» = keep more of its volume = a higher duckLevel.
                if (norm is "less" or "помалку" or "погласно" or "up" or "+") newVal = oldVal + 10;
                else if (norm is "more" or "повеќе" or "потивко" or "down" or "-") newVal = oldVal - 10;
                else if (norm is "off" or "исклучи" or "исклучено" or "не") newVal = 100;
                else if (norm is "on" or "вклучи" or "вклучено" or "да") newVal = 15;
                else if (TryParseNumber(value, rawArgs, oldVal, 10, out int parsed)) newVal = parsed;
                else return (false, "Не ја разбрав вредноста за стишување на музиката.", "");
                newVal = Math.Clamp(newVal, 0, 100);
                return SetField("duckLevel", JsonValue.Create(newVal),
                    newVal >= 100 ? "Музиката повеќе нема да се стишува додека зборуваме." : $"Додека зборуваме, музиката ќе биде на {newVal} проценти од својата јачина.",
                    $"го смени стишувањето на музиката на {newVal}");
            }

            case "earconvolume":
            {
                int oldVal = _settings.EarconVolume, newVal;
                var norm = value.ToLowerInvariant();
                if (norm is "off" or "mute" or "исклучи" or "исклучено" or "не") newVal = 0;
                else if (norm is "on" or "вклучи" or "вклучено" or "да") newVal = 100;
                else if (TryParseNumber(value, rawArgs, oldVal, 25, out int parsed)) newVal = parsed;
                else return (false, "Не ја разбрав јачината за звучните сигнали.", "");
                newVal = Math.Clamp(newVal, 0, 100);
                return SetField("earconVolume", JsonValue.Create(newVal),
                    newVal == 0 ? "Звучните сигнали се исклучени." : $"Звучните сигнали се на {newVal} проценти.", $"ја смени јачината на звучните сигнали на {newVal}");
            }

            case "sttrealtime":
                return Toggle("sttRealtime", value, rawArgs, "Брзото препознавање на говор е вклучено.", "Брзото препознавање на говор е исклучено.", "брзото препознавање на говор");
            case "announcefocusafterturn":
                return Toggle("announceFocusAfterTurn", value, rawArgs, "По одговорот ќе ви кажувам каде сте.", "По одговорот повеќе нема да ви кажувам каде сте.", "најавата каде е по одговорот");
            case "fastcommands":
                return Toggle("fastCommands", value, rawArgs, "Брзите команди се вклучени.", "Брзите команди се исклучени; сè ќе оди преку Claude.", "брзите команди");
            case "autolistenafterquestion":
                return Toggle("autoListenAfterQuestion", value, rawArgs, "По мое прашање ќе слушам сам.", "По мое прашање повеќе нема да слушам сам.", "автоматското слушање по прашање");

            case "acknowledgetasks":
                return Toggle("acknowledgeTasks", value, rawArgs,
                    "Кога ќе ми дадете подолга задача, прво накратко ќе ви кажам што ќе правам.",
                    "Нема повеќе на почетокот да ви кажувам што ќе правам. Пред испраќање и бришење сè уште ќе ве прашувам.",
                    "кажувањето што ќе правам на почетокот");

            case "progressdetail":
            {
                var levels = new[] { "quiet", "normal", "detailed" };
                int current = (int)_settings.ProgressDetail, target;
                switch (value.ToLowerInvariant().Replace('_', ' ').Trim())
                {
                    case "quiet" or "тивко" or "off" or "исклучи" or "исклучено" or "none" or "minimal": target = 0; break;
                    case "normal" or "нормално" or "default" or "стандардно" or "reset": target = 1; break;
                    case "detailed" or "детално" or "full" or "all" or "max": target = 2; break;
                    case "less" or "помалку" or "down" or "-" or "lower": target = current - 1; break;
                    case "more" or "повеќе" or "up" or "+" or "higher": target = current + 1; break;
                    default: return (false, "Деталите додека работам може да бидат тивко, нормално или детално.", "");
                }
                if (target < 0) return (true, "Веќе работам тивко: ви кажувам само со што почнувам, па одговорот.", "");
                if (target > 2) return (true, "Веќе ви кажувам секој чекор додека работам.", "");
                var spoken = target switch
                {
                    0 => "Ќе работам тивко: ќе ви кажам само со што почнувам, па одговорот.",
                    1 => target < current ? "Ќе ви кажувам помалку детали додека работам." : "Ќе ви кажувам накратко што правам додека работам.",
                    _ => "Ќе ви кажувам повеќе детали додека работам.",
                };
                return SetField("progressDetail", JsonValue.Create(levels[target]), spoken, $"ги смени деталите додека работи на {levels[target]}");
            }

            case "idleresetminutes":
            {
                int newVal;
                if (value.ToLowerInvariant() is "off" or "исклучи" or "исклучено" or "не") newVal = 0;
                else if (TryParseNumber(value, rawArgs, _settings.IdleResetMinutes, 5, out int parsed)) newVal = parsed;
                else return (false, "Кажете број на минути, од 0 до 240.", "");
                newVal = Math.Clamp(newVal, 0, 240);
                return SetField("idleResetMinutes", JsonValue.Create(newVal),
                    newVal == 0 ? "Нов разговор нема да започнува сам." : $"Нов разговор ќе започнува сам по {newVal} минути мирување.",
                    $"го смени времето за нов разговор на {newVal} минути");
            }

            case "city" or "name" or "helpername" or "helperphone":
            {
                if (value.Length == 0) return (false, "Не е наведена вредност.", "");
                var field = CanonicalProfileField(k);
                var old = UserFiles.ProfileField(field);
                WriteProfileField(field, value);
                Remember("profile." + field, JsonValue.Create(old));
                Logger.Info($"SettingsController: profile.{field} changed");
                var spoken = field switch
                {
                    "city" => $"Запишав: вашиот град е {value}.",
                    "name" => $"Запишав: вашето име е {value}.",
                    "helperName" => $"Запишав: за помош се јавувате на {value}.",
                    _ => $"Запишав: телефонот за помош е {Helper.SpokenPhone(value)}.",
                };
                return (true, spoken, $"го запиша полето {field} во профилот");
            }

            case "model":
            {
                var norm = value.ToLowerInvariant();
                if (norm is not ("haiku" or "sonnet" or "opus")) return (false, "Моделот може да биде haiku, sonnet или opus.", "");
                return SetField("model", JsonValue.Create(norm), $"Од следното барање користам {norm}; разговорот почнува одново.", $"го смени моделот на {norm}");
            }
            case "effort":
            {
                var norm = value.ToLowerInvariant();
                if (norm is not ("low" or "medium" or "high")) return (false, "Напорот може да биде low, medium или high.", "");
                return SetField("effort", JsonValue.Create(norm), $"Од следното барање размислувам со напор {norm}; разговорот почнува одново.", $"го смени напорот на {norm}");
            }
            case "googleconnectors":
            {
                if (!TryParseBool(value, rawArgs, out bool on)) return (false, "Кажете дали Google конекторите да бидат вклучени или исклучени.", "");
                return SetField("googleConnectors", JsonValue.Create(on),
                    on ? "Google конекторите се вклучени од следното барање; разговорот почнува одново." : "Google конекторите се исклучени од следното барање; мејлот ќе го читам преку прелистувачот.",
                    $"ги {(on ? "вклучи" : "исклучи")} Google конекторите");
            }

            case "stopasking" or "askagain":
            {
                var category = PermissionGate.ResolveOptOutCategory(value);
                if (category == null)
                    return (false, PermissionGate.IsNeverOptOut(value) ? PermissionGate.NeverOptOutLine : PermissionGate.OptOutChoicesLine, "");
                var list = _settings.ConfirmOptOuts.ToList();
                bool stop = k == "stopasking";
                if (stop && !list.Contains(category)) list.Add(category);
                if (!stop) list.Remove(category);
                var label = PermissionGate.OptOutCategories[category];
                return SetField("confirmOptOuts", new JsonArray(list.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
                    stop ? $"Добро, повеќе нема да ве прашувам пред: {label}." : $"Добро, пак ќе ве прашувам пред: {label}.",
                    stop ? $"престана да прашува пред: {label}" : $"пак прашува пред: {label}");
            }

            default:
                Logger.Warn($"SettingsController: refused unknown key «{key}»");
                return (false, "Оваа поставка не може да се менува со глас.", "");
        }
    }

    (bool, string, string) Offset(string field, int current, int min, int max, int step, int reset, string value, JsonObject? rawArgs,
                                  string what, string atMax, string atMin)
    {
        if (!TryParseNumber(value, rawArgs, current, step, out int target, reset)) return (false, $"Не ја разбрав вредноста за {what}.", "");
        int clamped = Math.Clamp(target, min, max);
        if (clamped == current && target != current) return (true, target > current ? atMax : atMin, "");
        return SetField(field, JsonValue.Create(clamped), "Вака зборувам сега.", $"ја смени {what} на {clamped}");
    }

    (bool, string, string) Toggle(string field, string value, JsonObject? rawArgs, string onLine, string offLine, string what)
    {
        if (!TryParseBool(value, rawArgs, out bool on)) return (false, $"Кажете дали {what} да биде вклучено или исклучено.", "");
        return SetField(field, JsonValue.Create(on), on ? onLine : offLine, $"го {(on ? "вклучи" : "исклучи")} {what}");
    }

    /// <summary>NVDA's own rate / volume / pitch through the bridge. The add-on enforces the same bounds again.</summary>
    async Task<(bool, string, string)> NvdaAsync(string setting, string value, JsonObject? rawArgs, int step, string what)
    {
        var before = await _speech.NvdaSpeechAsync();
        if (before == null) return (false, "Мостот со NVDA не е поврзан, па не можам да ги сменам поставките на NVDA.", "");
        int? current = setting switch { "rate" => before.Rate, "volume" => before.Volume, _ => before.Pitch };
        if (current == null) return (false, $"Синтисајзерот {before.Synth} не може да ја менува {what}.", "");
        if (!TryParseNumber(value, rawArgs, current.Value, step, out int target)) return (false, $"Не ја разбрав вредноста за {what}.", "");
        var (min, max) = setting switch { "rate" => (10, 100), "volume" => (20, 100), _ => (10, 90) };
        target = Math.Clamp(Math.Clamp(target, current.Value - 40, current.Value + 40), min, max); // never more than 40 points at once
        if (target == current) return (true, $"{Capital(what)} е веќе {current}; {(target <= min ? "пониско не одам" : target >= max ? "повисоко не може" : "нема промена")}.", "");
        var after = setting switch
        {
            "rate" => await _speech.NvdaSpeechAsync(rate: target),
            "volume" => await _speech.NvdaSpeechAsync(volume: target),
            _ => await _speech.NvdaSpeechAsync(pitch: target),
        };
        if (after == null) return (false, "NVDA не одговори на промената.", "");
        int now = (setting switch { "rate" => after.Rate, "volume" => after.Volume, _ => after.Pitch }) ?? target;
        Remember("nvda." + setting, JsonValue.Create(current.Value));
        Logger.Info($"SettingsController: NVDA {setting} {current} -> {now}");
        return (true, $"{Capital(what)} е сега {now}.", $"ја смени {what} од {current} на {now}");
    }

    static string Capital(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];

    // ------------------------------------------------------------------------------------------------ contacts

    (bool Ok, string Spoken, string Done) UpsertContact(string fallbackKey, string fallbackValue, JsonObject? rawArgs)
    {
        var src = rawArgs?["contact"] as JsonObject ?? rawArgs;
        var name = FirstNonEmpty(GetStringArg(src, "name"), GetStringArg(rawArgs, "name"), fallbackKey, fallbackValue);
        if (name.Length == 0) return (false, "Кажете го името на контактот.", "");
        var note = FirstNonEmpty(GetStringArg(src, "note"), GetStringArg(rawArgs, "note"));
        List<UserFiles.Contact>? before = null;
        try { before = UserFiles.LoadContacts() ?? new List<UserFiles.Contact>(); }
        catch (JsonException) { /* UpsertContact reports the exact error */ }

        var msg = UserFiles.UpsertContact(name, GetListArg(src, "nicknames", "nickname"), GetListArg(src, "emails", "email"),
                                          GetListArg(src, "phones", "phone"), note);
        bool ok = msg.EndsWith("е зачуван.", StringComparison.Ordinal) || msg.EndsWith("е ажуриран.", StringComparison.Ordinal);
        if (ok && before != null)
        {
            var snapshot = before;
            Remember("contacts", null, () => { UserFiles.SaveContacts(snapshot); return Task.CompletedTask; });
        }
        return (ok, msg, ok ? $"го зачува контактот {name}" : "");
    }

    (bool Ok, string Spoken, string Done) DeleteContact(string fallbackKey, string fallbackValue, JsonObject? rawArgs)
    {
        var src = rawArgs?["contact"] as JsonObject ?? rawArgs;
        var name = FirstNonEmpty(GetStringArg(src, "name"), GetStringArg(rawArgs, "name"), fallbackKey, fallbackValue);
        if (name.Length == 0) return (false, "Кажете кој контакт да го избришам.", "");
        List<UserFiles.Contact>? before = null;
        try { before = UserFiles.LoadContacts(); }
        catch (JsonException) { /* DeleteContact reports the exact error */ }

        var msg = UserFiles.DeleteContact(name);
        bool ok = msg.EndsWith("е избришан.", StringComparison.Ordinal);
        if (ok && before != null)
        {
            var snapshot = before;
            Remember("contacts", null, () => { UserFiles.SaveContacts(snapshot); return Task.CompletedTask; });
        }
        return (ok, msg, ok ? $"го избриша контактот {name}" : "");
    }

    // ------------------------------------------------------------------------------------------------ helpers

    static string CanonicalProfileField(string key) => key.ToLowerInvariant() switch
    {
        "city" => "city",
        "name" => "name",
        "helpername" => "helperName",
        _ => "helperPhone",
    };

    static void WriteProfileField(string fieldName, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.ProfileFile)!);
        var text = File.Exists(AppPaths.ProfileFile) ? File.ReadAllText(AppPaths.ProfileFile) : UserFiles.ProfileTemplate;
        text = ProfileSetter.SetField(text, fieldName, value);
        var tmp = AppPaths.ProfileFile + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, AppPaths.ProfileFile, overwrite: true);
    }

    /// <summary>
    /// A number from the tool input: a JSON number (absolute), "+10" / "-10" (relative), "=60" or "60" (absolute),
    /// faster/slower-style words (one step), «многу …» / "much …" (two steps), normal/стандардно (the default).
    /// </summary>
    static bool TryParseNumber(string value, JsonObject? rawArgs, int current, int step, out int result, int? reset = null)
    {
        result = current;
        if (rawArgs?["value"] is JsonValue jv && jv.TryGetValue(out int rawInt)) { result = rawInt; return true; }
        var norm = value.Trim().ToLowerInvariant().Replace('_', ' ');
        if (norm.Length == 0) return false;
        int factor = 1;
        foreach (var much in new[] { "многу ", "much ", "a lot ", "значително " })
            if (norm.StartsWith(much, StringComparison.Ordinal)) { factor = 2; norm = norm[much.Length..].Trim(); }
        foreach (var bit in new[] { "малку ", "a bit ", "slightly " })
            if (norm.StartsWith(bit, StringComparison.Ordinal)) norm = norm[bit.Length..].Trim();
        if (UpWords.Contains(norm)) { result = current + step * factor; return true; }
        if (DownWords.Contains(norm)) { result = current - step * factor; return true; }
        if (reset != null && norm is "normal" or "reset" or "default" or "стандардно" or "нормално") { result = reset.Value; return true; }
        if (norm.StartsWith('=') && int.TryParse(norm[1..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int eq)) { result = eq; return true; }
        if ((norm.StartsWith('+') || norm.StartsWith('-')) && int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta)) { result = current + delta; return true; }
        if (int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int abs)) { result = abs; return true; }
        return false;
    }

    static bool TryParseBool(string value, JsonObject? rawArgs, out bool result)
    {
        if (rawArgs?["value"] is JsonValue jv && jv.TryGetValue(out bool rawBool)) { result = rawBool; return true; }
        switch (value.Trim().ToLowerInvariant())
        {
            case "true" or "1" or "on" or "yes" or "да" or "вклучи" or "вклучено" or "вклучен":
                result = true; return true;
            case "false" or "0" or "off" or "no" or "не" or "исклучи" or "исклучено" or "исклучен":
                result = false; return true;
            default:
                result = false; return false;
        }
    }

    static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => v.Length > 0) ?? "";

    static string GetStringArg(JsonObject? args, string key) =>
        args?[key] is JsonValue v && v.TryGetValue(out string? s) ? s.Trim() : "";

    static List<string> GetListArg(JsonObject? args, string pluralKey, string singularKey)
    {
        var result = new List<string>();
        if (args == null) return result;
        Collect(args[pluralKey], result);
        Collect(args[singularKey], result);
        return result;

        static void Collect(JsonNode? node, List<string> target)
        {
            if (node is JsonArray arr)
            {
                foreach (var item in arr)
                    if (item is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                        target.Add(s.Trim());
            }
            else if (node is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
            {
                foreach (var part in s.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    if (part.Trim() is { Length: > 0 } clean) target.Add(clean);
            }
        }
    }
}
