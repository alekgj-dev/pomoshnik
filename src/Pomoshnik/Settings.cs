using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// %APPDATA%\Pomoshnik\settings.json. Missing fields take defaults; unknown fields are kept on save.
/// The ElevenLabs key is stored DPAPI-protected (CurrentUser scope).
/// </summary>
sealed class Settings
{
    readonly JsonObject _json;

    Settings(JsonObject json) => _json = json;

    /// <summary>POMOSHNIK_MODEL overrides it (tests use a cheaper model).</summary>
    public string Model => Environment.GetEnvironmentVariable("POMOSHNIK_MODEL") is { Length: > 0 } m ? m : GetString("model", "sonnet");
    public string Effort => GetString("effort", "low");
    /// <summary>Optional Claude Code config folder (CLAUDE_CONFIG_DIR) for the Claude process, e.g. when the PC's default
    /// Claude login is a different account than the one Pomoshnik should use. Empty = Claude Code's default (~\.claude).</summary>
    public string ClaudeConfigDir => Environment.ExpandEnvironmentVariables(GetString("claudeConfigDir", "")).Trim();
    public string SttLanguage => GetString("sttLanguage", "mk");
    public string SttModel => GetString("sttModel", "scribe_v2");
    /// <summary>
    /// Stream the microphone to ElevenLabs realtime STT while he speaks (false: the batch request after release).
    /// On by default; the batch request is always the fallback.
    /// </summary>
    // The tray menu toggles it live («Брзо препознавање на говор», SaveField).
    public bool SttRealtime => _json["sttRealtime"] is JsonValue v && v.TryGetValue(out bool b) ? b : true;
    /// <summary>Handle common commands in the app without Claude (FastCommands.cs). Default true.</summary>
    public bool FastCommands => _json["fastCommands"] is JsonValue v && v.TryGetValue(out bool b) ? b : true;
    public string SttRealtimeModel => GetString("sttRealtimeModel", "scribe_v2_realtime");
    /// <summary>0–100: how much of their volume other programs keep while he speaks or the assistant talks (100 = off).</summary>
    public int DuckLevel => _json["duckLevel"] is JsonValue v && v.TryGetValue(out int n) ? Math.Clamp(n, 0, 100) : 15;
    public string PushToTalkKey => GetString("pushToTalkKey", "RControlKey");
    /// <summary>Load the claude.ai Gmail / Google Calendar / Google Drive connectors (false: browser only).</summary>
    public bool GoogleConnectors => _json["googleConnectors"] is JsonValue v && v.TryGetValue(out bool b) ? b : true;

    /// <summary>NVDA bridge: "pitch" = the assistant speaks with a lower pitch than NVDA (default); "same" = NVDA's voice.</summary>
    public string AssistantVoice => GetString("assistantVoice", "pitch") is "same" ? "same" : "pitch";
    /// <summary>NVDA bridge: added to his NVDA pitch (0–100 scale) for the assistant's lines (-40..40); default -12.</summary>
    public int AssistantPitchOffset => _json["assistantPitchOffset"] is JsonValue v && v.TryGetValue(out int n) ? Math.Clamp(n, -40, 40) : -12;
    /// <summary>NVDA bridge: added to his NVDA speech rate for the assistant's lines (-40..40); default 0.</summary>
    public int AssistantRateOffset => _json["assistantRateOffset"] is JsonValue v && v.TryGetValue(out int n) ? Math.Clamp(n, -40, 40) : 0;
    /// <summary>NVDA bridge: added to his NVDA volume for the assistant's lines (-50..0; 0 = as loud as NVDA); default 0.</summary>
    public int AssistantVolumeOffset => _json["assistantVolumeOffset"] is JsonValue v && v.TryGetValue(out int n) ? Math.Clamp(n, -50, 0) : 0;
    /// <summary>
    /// Confirmation categories he switched off by voice («не прашувај ме пред …»; PermissionGate.OptOutCategories).
    /// Sending, replying, forwarding, commenting, posting, deleting, sharing, paying and buying can never be listed.
    /// </summary>
    public IReadOnlyList<string> ConfirmOptOuts => _json["confirmOptOuts"] is JsonArray a
        ? a.Select(n => n is JsonValue v && v.TryGetValue(out string? s) ? s : null).Where(s => s is { Length: > 0 } && PermissionGate.OptOutCategories.ContainsKey(s)).Select(s => s!).Distinct().ToList()
        : Array.Empty<string>();
    /// <summary>NVDA bridge: after a turn, NVDA announces the focus once if it changed during the turn. Default true.</summary>
    public bool AnnounceFocusAfterTurn => _json["announceFocusAfterTurn"] is JsonValue v && v.TryGetValue(out bool b) ? b : true;
    /// <summary>0–100: volume of Pomoshnik's earcon tones (0 = muted, 100 = full). Default 100.</summary>
    public int EarconVolume => _json["earconVolume"] is JsonValue v && v.TryGetValue(out int n) ? Math.Clamp(n, 0, 100) : 100;
    /// <summary>Automatically open the microphone briefly when the assistant ends its reply with a question. Default false.</summary>
    public bool AutoListenAfterQuestion => _json["autoListenAfterQuestion"] is JsonValue v && v.TryGetValue(out bool b) && b;
    /// <summary>Reset the Claude conversation automatically after this many idle minutes (0 = off, max 240). Default 25.</summary>
    public int IdleResetMinutes => _json["idleResetMinutes"] is JsonValue v && v.TryGetValue(out int n) ? Math.Clamp(n, 0, 240) : 25;

    /// <summary>
    /// Claude starts a longer task with one short sentence restating it («Во ред, ќе ги барам документите во Faks …»);
    /// the context line carries «Потврди ја задачата.» while this is on. Default true.
    /// </summary>
    public bool AcknowledgeTasks => _json["acknowledgeTasks"] is JsonValue v && v.TryGetValue(out bool b) ? b : true;

    /// <summary>How much is said while a task runs: quiet | normal (default) | detailed (see Progress.cs).</summary>
    public ProgressDetail ProgressDetail => GetString("progressDetail", "normal").ToLowerInvariant() switch
    {
        "quiet" => ProgressDetail.Quiet,
        "detailed" => ProgressDetail.Detailed,
        _ => ProgressDetail.Normal,
    };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile) &&
                JsonNode.Parse(File.ReadAllText(AppPaths.SettingsFile)) is JsonObject obj)
                return new Settings(obj);
        }
        catch (Exception ex)
        {
            Logger.Error("settings.json could not be read, using defaults", ex);
        }
        return new Settings(new JsonObject());
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.SettingsFile)!);
        var text = _json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var tmp = AppPaths.SettingsFile + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Sets one field here and in the file on disk (read again first, so a change made meanwhile by another process,
    /// e.g. --set-elevenlabs-key from the installer, is kept).
    /// </summary>
    public void SaveField(string name, bool value) => SaveFieldNode(name, JsonValue.Create(value));

    /// <inheritdoc cref="SaveField(string, bool)"/>
    public void SaveField(string name, int value) => SaveFieldNode(name, JsonValue.Create(value));

    /// <inheritdoc cref="SaveField(string, bool)"/>
    public void SaveField(string name, string value) => SaveFieldNode(name, JsonValue.Create(value));

    /// <summary>The raw value of a field (null when missing), for the undo history of voice changes.</summary>
    public JsonNode? GetRaw(string name) => _json[name]?.DeepClone();

    /// <summary>Sets (or, with null, removes) one field here and on disk, like SaveField.</summary>
    public void SaveRaw(string name, JsonNode? value)
    {
        if (value == null)
        {
            _json.Remove(name);
            var onDisk = Load();
            onDisk._json.Remove(name);
            onDisk.Save();
            return;
        }
        SaveFieldNode(name, value);
    }

    void SaveFieldNode(string name, JsonNode? value)
    {
        _json[name] = value?.DeepClone();
        var onDisk = Load();
        onDisk._json[name] = value;
        onDisk.Save();
    }

    /// <summary>The decrypted ElevenLabs key, or null if missing or not decryptable by this Windows user.</summary>
    public string? GetElevenLabsKey()
    {
        var protectedKey = GetString("elevenLabsKeyProtected", "");
        if (protectedKey.Length == 0) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedKey), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex)
        {
            Logger.Error("Stored ElevenLabs key could not be decrypted", ex);
            return null;
        }
    }

    public void SetElevenLabsKey(string key)
    {
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser);
        _json["elevenLabsKeyProtected"] = Convert.ToBase64String(bytes);
    }

    string GetString(string name, string fallback) =>
        _json[name] is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s : fallback;
}
