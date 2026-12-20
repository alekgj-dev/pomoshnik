using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// Safe voice control for Pomoshnik settings, NVDA speech rate/volume, profile fields, and contacts,
/// with a 10-step undo history so «врати како што беше» always reverts cleanly.
/// </summary>
sealed class SettingsController
{
    const int MaxUndo = 10;

    readonly Settings _settings;
    readonly Speech _speech;
    readonly Func<string>? _rateLimitProvider;
    readonly object _undoGate = new();
    readonly LinkedList<Func<Task<string>>> _undo = new();

    public SettingsController(Settings settings, Speech speech, Func<string>? rateLimitProvider = null)
    {
        _settings = settings;
        _speech = speech;
        _rateLimitProvider = rateLimitProvider;
    }

    /// <summary>
    /// Applies a voice-requested setting or contact change (or undo / voice reset).
    /// Returns (Ok, Spoken Macedonian line, short Macedonian "done" summary for Claude context).
    /// </summary>
    public async Task<(bool Ok, string Spoken, string Done)> ExecuteAsync(
        string action, string key, string value, JsonObject? rawArgs = null)
    {
        var act = (action ?? "").Trim().ToLowerInvariant();
        var k = (key ?? "").Trim();
        var v = (value ?? "").Trim();

        switch (act)
        {
            case "undo":
                return await UndoAsync();

            case "reset_voice":
                return ResetVoice();

            case "add_contact":
            case "update_contact":
                return UpsertContact(k, v, rawArgs);

            case "delete_contact":
                return DeleteContact(k, v, rawArgs);

            case "set":
                return await SetAsync(k, v, rawArgs);

            default:
                return (false, "Непозната акција за поставките.", "");
        }
    }

    /// <summary>Concise Macedonian spoken status of Pomoshnik, NVDA bridge, voice, preferences, profile, and quota.</summary>
    public string GetStatusSummary()
    {
        var parts = new List<string>
        {
            _speech.BridgeConnected ? "Мостот со NVDA е поврзан." : "Мостот со NVDA не е поврзан.",
            _settings.AssistantVoice == "same"
                ? "Гласот на помошникот е ист како NVDA."
                : $"Глас на помошникот: висина {_settings.AssistantPitchOffset}, брзина {_settings.AssistantRateOffset}.",
            $"Брзо препознавање на говор: {(_settings.SttRealtime ? "вклучено" : "исклучено")}.",
            $"Автоматско слушање по прашање: {(_settings.AutoListenAfterQuestion ? "вклучено" : "исклучено")}.",
            _settings.DuckLevel >= 100
                ? "Стишување на други програми: исклучено."
                : $"Стишување на други програми: {_settings.DuckLevel} проценти.",
            $"Модел: {_settings.Model}, напор: {_settings.Effort}.",
        };

        var city = UserFiles.ProfileField("city");
        if (city.Length > 0) parts.Add($"Град: {city}.");

        var helperName = UserFiles.ProfileField("helperName");
        var helperPhone = Helper.SpokenPhone(UserFiles.ProfileField("helperPhone"));
        if (helperName.Length > 0 && helperPhone.Length > 0)
            parts.Add($"Помошник: {helperName}, {helperPhone}.");
        else if (helperName.Length > 0)
            parts.Add($"Помошник: {helperName}.");
        else if (helperPhone.Length > 0)
            parts.Add($"Телефон на помошникот: {helperPhone}.");

        var rateLimit = _rateLimitProvider?.Invoke()?.Trim();
        if (!string.IsNullOrEmpty(rateLimit)) parts.Add(rateLimit);

        return string.Join(" ", parts);
    }

    // ------------------------------------------------------------------ Actions

    async Task<(bool Ok, string Spoken, string Done)> UndoAsync()
    {
        var restore = PopUndo();
        if (restore == null)
            return (false, "Нема претходна промена за враќање.", "");

        try
        {
            await restore();
            Logger.Info("SettingsController: undid last change");
            return (true, "Вратено е како што беше. Добро ли е вака?", "ја врати претходната поставка");
        }
        catch (Exception ex)
        {
            Logger.Error("SettingsController: undo failed", ex);
            return (false, "Не успеав да ја вратам претходната поставка.", "");
        }
    }

    (bool Ok, string Spoken, string Done) ResetVoice()
    {
        var oldVoice = _settings.AssistantVoice;
        var oldPitch = _settings.AssistantPitchOffset;
        var oldRate = _settings.AssistantRateOffset;

        _settings.SaveField("assistantVoice", "pitch");
        _settings.SaveField("assistantPitchOffset", -12);
        _settings.SaveField("assistantRateOffset", 0);
        _speech.ApplySettings(_settings);

        PushUndo(() =>
        {
            _settings.SaveField("assistantVoice", oldVoice);
            _settings.SaveField("assistantPitchOffset", oldPitch);
            _settings.SaveField("assistantRateOffset", oldRate);
            _speech.ApplySettings(_settings);
            return Task.FromResult("");
        });

        Logger.Info("SettingsController: voice reset to defaults (pitch=-12, rate=0)");
        return (true, "Гласот е вратен на стандардните поставки.", "го врати стандардниот глас");
    }

    async Task<(bool Ok, string Spoken, string Done)> SetAsync(string key, string value, JsonObject? rawArgs)
    {
        switch (key.ToLowerInvariant())
        {
            case "assistantrateoffset":
            {
                int oldVal = _settings.AssistantRateOffset;
                if (!TryParseSignedOffset(value, rawArgs, oldVal, step: 10, upWords: new[] { "faster", "побрзо", "побрз" },
                        downWords: new[] { "slower", "поспоро", "побавно", "поспор" }, resetValue: 0, out int parsed))
                    return (false, "Не ја разбрав вредноста за брзината на гласот.", "");

                int newVal = Math.Clamp(parsed, -40, 40);
                _settings.SaveField("assistantRateOffset", newVal);
                _speech.ApplySettings(_settings);
                PushUndo(() =>
                {
                    _settings.SaveField("assistantRateOffset", oldVal);
                    _speech.ApplySettings(_settings);
                    return Task.FromResult("");
                });
                Logger.Info($"SettingsController: assistantRateOffset {oldVal} -> {newVal}");
                return (true, "Вака зборувам сега. Добро ли е?", $"ја смени брзината на гласот на {newVal}");
            }

            case "assistantpitchoffset":
            {
                int oldVal = _settings.AssistantPitchOffset;
                if (!TryParseSignedOffset(value, rawArgs, oldVal, step: 6, upWords: new[] { "higher", "повисок", "повисоко" },
                        downWords: new[] { "deeper", "lower", "подлабок", "понизок", "пониско" }, resetValue: -12, out int parsed))
                    return (false, "Не ја разбрав вредноста за висината на гласот.", "");

                int newVal = Math.Clamp(parsed, -40, 40);
                _settings.SaveField("assistantPitchOffset", newVal);
                _speech.ApplySettings(_settings);
                PushUndo(() =>
                {
                    _settings.SaveField("assistantPitchOffset", oldVal);
                    _speech.ApplySettings(_settings);
                    return Task.FromResult("");
                });
                Logger.Info($"SettingsController: assistantPitchOffset {oldVal} -> {newVal}");
                return (true, "Вака зборувам сега. Добро ли е?", $"ја смени висината на гласот на {newVal}");
            }

            case "assistantvoice":
            {
                var norm = value.ToLowerInvariant();
                string? newVal = norm switch
                {
                    "pitch" or "различен" or "посебен" or "понизок" => "pitch",
                    "same" or "ист" or "nvda" => "same",
                    _ => null,
                };
                if (newVal == null)
                    return (false, "Гласот може да биде посебен или ист како NVDA.", "");

                var oldVal = _settings.AssistantVoice;
                _settings.SaveField("assistantVoice", newVal);
                _speech.ApplySettings(_settings);
                PushUndo(() =>
                {
                    _settings.SaveField("assistantVoice", oldVal);
                    _speech.ApplySettings(_settings);
                    return Task.FromResult("");
                });
                Logger.Info($"SettingsController: assistantVoice {oldVal} -> {newVal}");
                var spoken = newVal == "same"
                    ? "Сега зборувам со истиот глас како NVDA. Добро ли е?"
                    : "Сега зборувам со посебен глас. Добро ли е?";
                return (true, spoken, $"го смени гласот на помошникот на {newVal}");
            }

            case "nvdarate":
            {
                if (!_speech.BridgeConnected)
                    return (false, "Мостот со NVDA не е поврзан, па не можам да ја сменам брзината на NVDA.", "");

                if (!TryParseNvdaParam(value, rawArgs, min: 15, max: 85, step: 10,
                        upWords: new[] { "faster", "побрзо", "побрз" },
                        downWords: new[] { "slower", "поспоро", "побавно", "поспор" },
                        out int? absolute, out int? delta))
                    return (false, "Не ја разбрав брзината за NVDA.", "");

                var before = await _speech.SetNvdaSpeechAsync();
                if (before == null)
                    return (false, "Мостот со NVDA не е поврзан.", "");

                var after = await _speech.SetNvdaSpeechAsync(rate: absolute, rateDelta: delta);
                if (after == null)
                    return (false, "NVDA не одговори на промената на брзината.", "");

                int oldRate = before.Value.Rate;
                PushUndo(async () =>
                {
                    await _speech.SetNvdaSpeechAsync(rate: oldRate);
                    return "";
                });
                Logger.Info($"SettingsController: nvdaRate {oldRate} -> {after.Value.Rate}");
                return (true, $"Брзината на NVDA е поставена на {after.Value.Rate}. Добро ли е вака?",
                    $"ја смени брзината на NVDA на {after.Value.Rate}");
            }

            case "nvdavolume":
            {
                if (!_speech.BridgeConnected)
                    return (false, "Мостот со NVDA не е поврзан, па не можам да ја сменам јачината на NVDA.", "");

                if (!TryParseNvdaParam(value, rawArgs, min: 25, max: 100, step: 10,
                        upWords: new[] { "louder", "погласно", "посилно", "појако" },
                        downWords: new[] { "quieter", "потивко", "послабо" },
                        out int? absolute, out int? delta))
                    return (false, "Не ја разбрав јачината за NVDA.", "");

                var before = await _speech.SetNvdaSpeechAsync();
                if (before == null)
                    return (false, "Мостот со NVDA не е поврзан.", "");

                var after = await _speech.SetNvdaSpeechAsync(volume: absolute, volumeDelta: delta);
                if (after == null)
                    return (false, "NVDA не одговори на промената на јачината.", "");

                int oldVol = before.Value.Volume;
                PushUndo(async () =>
                {
                    await _speech.SetNvdaSpeechAsync(volume: oldVol);
                    return "";
                });
                Logger.Info($"SettingsController: nvdaVolume {oldVol} -> {after.Value.Volume}");
                return (true, $"Јачината на NVDA е поставена на {after.Value.Volume}. Добро ли е вака?",
                    $"ја смени јачината на NVDA на {after.Value.Volume}");
            }

            case "ducklevel":
            {
                int oldVal = _settings.DuckLevel;
                int newVal;
                var norm = value.ToLowerInvariant();
                if (norm is "more" or "повеќе" or "потивко") newVal = oldVal - 10;
                else if (norm is "less" or "помалку" or "погласно") newVal = oldVal + 10;
                else if (norm is "off" or "исклучи" or "исклучено" or "не") newVal = 100;
                else if (norm is "on" or "вклучи" or "вклучено" or "да") newVal = 15;
                else if (TryParseRelativeOrAbsolute(value, rawArgs, oldVal, out int parsed)) newVal = parsed;
                else return (false, "Не ја разбрав вредноста за стишување на другите програми.", "");

                newVal = Math.Clamp(newVal, 0, 100);
                _settings.SaveField("duckLevel", newVal);
                AudioDucker.Current?.SetLevel(newVal);
                PushUndo(() =>
                {
                    _settings.SaveField("duckLevel", oldVal);
                    AudioDucker.Current?.SetLevel(oldVal);
                    return Task.FromResult("");
                });
                Logger.Info($"SettingsController: duckLevel {oldVal} -> {newVal}");
                var spoken = newVal >= 100
                    ? "Стишувањето на другите програми е исклучено."
                    : $"Другите програми ќе се стишуваат на {newVal} проценти.";
                return (true, spoken, $"го смени нивото на стишување на {newVal}");
            }

            case "earconvolume":
            {
                int oldVal = _settings.EarconVolume;
                int newVal;
                var norm = value.ToLowerInvariant();
                if (norm is "off" or "mute" or "исклучи" or "исклучено" or "не") newVal = 0;
                else if (norm is "on" or "вклучи" or "вклучено" or "да") newVal = 100;
                else if (norm is "louder" or "погласно" or "појако") newVal = oldVal + 25;
                else if (norm is "quieter" or "потивко") newVal = oldVal - 25;
                else if (TryParseRelativeOrAbsolute(value, rawArgs, oldVal, out int parsed)) newVal = parsed;
                else return (false, "Не ја разбрав јачината за звучните сигнали.", "");

                newVal = Math.Clamp(newVal, 0, 100);
                _settings.SaveField("earconVolume", newVal);
                Earcons.VolumePercent = newVal;
                PushUndo(() =>
                {
                    _settings.SaveField("earconVolume", oldVal);
                    Earcons.VolumePercent = oldVal;
                    return Task.FromResult("");
                });
                Logger.Info($"SettingsController: earconVolume {oldVal} -> {newVal}");
                var spoken = newVal == 0
                    ? "Звучните сигнали се исклучени."
                    : $"Јачината на звучните сигнали е поставена на {newVal} проценти.";
                return (true, spoken, $"ја смени јачината на звучните сигнали на {newVal}");
            }

            case "sttrealtime":
            {
                if (!TryParseBool(value, rawArgs, out bool newVal))
                    return (false, "Кажете дали брзото препознавање на говор да биде вклучено или исклучено.", "");

                bool oldVal = _settings.SttRealtime;
                _settings.SaveField("sttRealtime", newVal);
                PushUndo(() => { _settings.SaveField("sttRealtime", oldVal); return Task.FromResult(""); });
                Logger.Info($"SettingsController: sttRealtime {oldVal} -> {newVal}");
                return (true,
                    newVal ? "Брзото препознавање на говор е вклучено." : "Брзото препознавање на говор е исклучено.",
                    $"го {(newVal ? "вклучи" : "исклучи")} брзото препознавање на говор");
            }

            case "announcefocusafterturn":
            {
                if (!TryParseBool(value, rawArgs, out bool newVal))
                    return (false, "Кажете дали најавата на фокусот да биде вклучена или исклучена.", "");

                bool oldVal = _settings.AnnounceFocusAfterTurn;
                _settings.SaveField("announceFocusAfterTurn", newVal);
                _speech.ApplySettings(_settings);
                PushUndo(() =>
                {
                    _settings.SaveField("announceFocusAfterTurn", oldVal);
                    _speech.ApplySettings(_settings);
                    return Task.FromResult("");
                });
                Logger.Info($"SettingsController: announceFocusAfterTurn {oldVal} -> {newVal}");
                return (true,
                    newVal ? "Најавата на фокусот по одговор е вклучена." : "Најавата на фокусот по одговор е исклучена.",
                    $"ја {(newVal ? "вклучи" : "исклучи")} најавата на фокусот");
            }

            case "autolistenafterquestion":
            {
                if (!TryParseBool(value, rawArgs, out bool newVal))
                    return (false, "Кажете дали автоматското слушање по прашање да биде вклучено или исклучено.", "");

                bool oldVal = _settings.AutoListenAfterQuestion;
                _settings.SaveField("autoListenAfterQuestion", newVal);
                PushUndo(() => { _settings.SaveField("autoListenAfterQuestion", oldVal); return Task.FromResult(""); });
                Logger.Info($"SettingsController: autoListenAfterQuestion {oldVal} -> {newVal}");
                return (true,
                    newVal ? "Автоматското слушање по прашање е вклучено." : "Автоматското слушање по прашање е исклучено.",
                    $"го {(newVal ? "вклучи" : "исклучи")} автоматското слушање по прашање");
            }

            case "idleresetminutes":
            {
                int oldVal = _settings.IdleResetMinutes;
                int newVal;
                var norm = value.ToLowerInvariant();
                if (norm is "off" or "исклучи" or "исклучено" or "не") newVal = 0;
                else if (TryParseInt(value, rawArgs, out int parsed)) newVal = parsed;
                else return (false, "Кажете број на минути, од 0 до 240.", "");

                newVal = Math.Clamp(newVal, 0, 240);
                _settings.SaveField("idleResetMinutes", newVal);
                PushUndo(() => { _settings.SaveField("idleResetMinutes", oldVal); return Task.FromResult(""); });
                Logger.Info($"SettingsController: idleResetMinutes {oldVal} -> {newVal}");
                var spoken = newVal == 0
                    ? "Автоматското започнување нов разговор е исклучено."
                    : $"Нов разговор ќе се започнува по {newVal} минути мирување.";
                return (true, spoken, $"го смени времето за нов разговор на {newVal} минути");
            }

            case "city":
            case "helpername":
            case "helperphone":
            {
                if (value.Length == 0)
                    return (false, "Не е наведена вредност.", "");

                var canonicalKey = key.ToLowerInvariant() switch
                {
                    "city" => "city",
                    "helpername" => "helperName",
                    _ => "helperPhone",
                };
                var oldVal = UserFiles.ProfileField(canonicalKey);
                try
                {
                    WriteProfileField(canonicalKey, value);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Error($"SettingsController: failed to update profile.{canonicalKey}", ex);
                    return (false, "Не можев да ги зачувам податоците во профилот.", "");
                }
                PushUndo(() =>
                {
                    WriteProfileField(canonicalKey, oldVal);
                    return Task.FromResult("");
                });
                Logger.Info($"SettingsController: profile.{canonicalKey} updated");
                var spoken = canonicalKey switch
                {
                    "city" => $"Градот е поставен на {value}.",
                    "helperName" => $"Името на помошникот е поставено на {value}.",
                    _ => $"Телефонот на помошникот е поставен на {Helper.SpokenPhone(value)}.",
                };
                return (true, spoken, $"го ажурира полето {canonicalKey} во профилот");
            }

            case "model":
            {
                var norm = value.ToLowerInvariant();
                if (norm is not ("haiku" or "sonnet" or "opus"))
                    return (false, "Моделот може да биде haiku, sonnet или opus.", "");

                var oldVal = _settings.Model;
                _settings.SaveField("model", norm);
                PushUndo(() => { _settings.SaveField("model", oldVal); return Task.FromResult(""); });
                Logger.Info($"SettingsController: model {oldVal} -> {norm}");
                return (true, $"Моделот е поставен на {norm}. Ќе стапи во сила при следниот нов разговор или рестарт.",
                    $"го смени моделот на {norm}");
            }

            case "effort":
            {
                var norm = value.ToLowerInvariant();
                if (norm is not ("low" or "medium" or "high"))
                    return (false, "Напорот може да биде low, medium или high.", "");

                var oldVal = _settings.Effort;
                _settings.SaveField("effort", norm);
                PushUndo(() => { _settings.SaveField("effort", oldVal); return Task.FromResult(""); });
                Logger.Info($"SettingsController: effort {oldVal} -> {norm}");
                return (true, $"Напорот е поставен на {norm}. Ќе стапи во сила при следниот нов разговор или рестарт.",
                    $"го смени напорот на {norm}");
            }

            default:
                Logger.Warn($"SettingsController: refused disallowed or unknown key «{key}»");
                return (false, "Оваа поставка не може да се менува со глас.", "");
        }
    }

    (bool Ok, string Spoken, string Done) UpsertContact(string fallbackKey, string fallbackValue, JsonObject? rawArgs)
    {
        var src = rawArgs?["contact"] as JsonObject ?? rawArgs;
        var name = GetStringArg(src, "name");
        if (name.Length == 0) name = GetStringArg(rawArgs, "name");
        if (name.Length == 0) name = fallbackKey;
        if (name.Length == 0) name = fallbackValue;
        if (name.Length == 0)
            return (false, "Кажете го името на контактот.", "");

        var nicknames = GetListArg(src, "nicknames", "nickname");
        var emails = GetListArg(src, "emails", "email");
        var phones = GetListArg(src, "phones", "phone");
        var note = GetStringArg(src, "note");
        if (note.Length == 0) note = GetStringArg(rawArgs, "note");

        List<UserFiles.Contact>? before = null;
        try { before = UserFiles.LoadContacts() ?? new List<UserFiles.Contact>(); }
        catch (JsonException) { /* UpsertContact reports the exact error */ }

        var msg = UserFiles.UpsertContact(name, nicknames, emails, phones, note);
        bool ok = msg.EndsWith("е зачуван.", StringComparison.Ordinal) || msg.EndsWith("е ажуриран.", StringComparison.Ordinal);
        if (ok && before != null)
        {
            var snapshot = before;
            PushUndo(() => { UserFiles.SaveContacts(snapshot); return Task.FromResult(""); });
        }
        return (ok, msg, ok ? $"го зачува контактот {name}" : "");
    }

    (bool Ok, string Spoken, string Done) DeleteContact(string fallbackKey, string fallbackValue, JsonObject? rawArgs)
    {
        var src = rawArgs?["contact"] as JsonObject ?? rawArgs;
        var name = GetStringArg(src, "name");
        if (name.Length == 0) name = GetStringArg(rawArgs, "name");
        if (name.Length == 0) name = fallbackKey;
        if (name.Length == 0) name = fallbackValue;
        if (name.Length == 0)
            return (false, "Кажете кој контакт да го избришам.", "");

        List<UserFiles.Contact>? before = null;
        try { before = UserFiles.LoadContacts(); }
        catch (JsonException) { /* DeleteContact reports the exact error */ }

        var msg = UserFiles.DeleteContact(name);
        bool ok = msg.EndsWith("е избришан.", StringComparison.Ordinal);
        if (ok && before != null)
        {
            var snapshot = before;
            PushUndo(() => { UserFiles.SaveContacts(snapshot); return Task.FromResult(""); });
        }
        return (ok, msg, ok ? $"го избриша контактот {name}" : "");
    }

    // ------------------------------------------------------------------ Helpers

    void PushUndo(Func<Task<string>> restore)
    {
        lock (_undoGate)
        {
            _undo.AddLast(restore);
            while (_undo.Count > MaxUndo) _undo.RemoveFirst();
        }
    }

    Func<Task<string>>? PopUndo()
    {
        lock (_undoGate)
        {
            if (_undo.Count == 0) return null;
            var last = _undo.Last!.Value;
            _undo.RemoveLast();
            return last;
        }
    }

    static void WriteProfileField(string fieldName, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.ProfileFile)!);
        var text = File.Exists(AppPaths.ProfileFile) ? File.ReadAllText(AppPaths.ProfileFile) : UserFiles.ProfileTemplate;
        text = ProfileSetter.SetField(text, fieldName, value);
        var tmp = AppPaths.ProfileFile + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, AppPaths.ProfileFile, overwrite: true);
    }

    static bool TryParseSignedOffset(string value, JsonObject? rawArgs, int current, int step,
        string[] upWords, string[] downWords, int resetValue, out int result)
    {
        result = current;
        if (rawArgs?["value"] is JsonValue jv && jv.TryGetValue(out int rawInt))
        {
            result = rawInt;
            return true;
        }
        var norm = value.Trim().ToLowerInvariant();
        if (norm.Length == 0) return false;
        if (upWords.Contains(norm)) { result = current + step; return true; }
        if (downWords.Contains(norm)) { result = current - step; return true; }
        if (norm is "normal" or "reset" or "default" or "стандардно") { result = resetValue; return true; }
        if (norm.StartsWith('=') && int.TryParse(norm[1..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int eqAbs))
        {
            result = eqAbs;
            return true;
        }
        if ((norm.StartsWith('+') || norm.StartsWith('-')) &&
            int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta))
        {
            result = current + delta;
            return true;
        }
        if (int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int abs))
        {
            result = abs;
            return true;
        }
        return false;
    }

    static bool TryParseNvdaParam(string value, JsonObject? rawArgs, int min, int max, int step,
        string[] upWords, string[] downWords, out int? absolute, out int? delta)
    {
        absolute = null;
        delta = null;
        if (rawArgs?["value"] is JsonValue jv && jv.TryGetValue(out int rawInt))
        {
            absolute = Math.Clamp(rawInt, min, max);
            return true;
        }
        var norm = value.Trim().ToLowerInvariant();
        if (norm.Length == 0) return false;
        if (upWords.Contains(norm)) { delta = step; return true; }
        if (downWords.Contains(norm)) { delta = -step; return true; }
        if ((norm.StartsWith('+') || norm.StartsWith('-')) &&
            int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d))
        {
            delta = d;
            return true;
        }
        if (int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int abs))
        {
            absolute = Math.Clamp(abs, min, max);
            return true;
        }
        return false;
    }

    static bool TryParseRelativeOrAbsolute(string value, JsonObject? rawArgs, int current, out int result)
    {
        result = current;
        if (rawArgs?["value"] is JsonValue jv && jv.TryGetValue(out int rawInt))
        {
            result = rawInt;
            return true;
        }
        var norm = value.Trim();
        if (norm.Length == 0) return false;
        if ((norm.StartsWith('+') || norm.StartsWith('-')) &&
            int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta))
        {
            result = current + delta;
            return true;
        }
        if (int.TryParse(norm, NumberStyles.Integer, CultureInfo.InvariantCulture, out int abs))
        {
            result = abs;
            return true;
        }
        return false;
    }

    static bool TryParseInt(string value, JsonObject? rawArgs, out int result)
    {
        if (rawArgs?["value"] is JsonValue jv && jv.TryGetValue(out int rawInt))
        {
            result = rawInt;
            return true;
        }
        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    static bool TryParseBool(string value, JsonObject? rawArgs, out bool result)
    {
        if (rawArgs?["value"] is JsonValue jv && jv.TryGetValue(out bool rawBool))
        {
            result = rawBool;
            return true;
        }
        switch (value.Trim().ToLowerInvariant())
        {
            case "true" or "1" or "on" or "yes" or "да" or "вклучи" or "вклучено":
                result = true;
                return true;
            case "false" or "0" or "off" or "no" or "не" or "исклучи" or "исклучено":
                result = false;
                return true;
            default:
                result = false;
                return false;
        }
    }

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
