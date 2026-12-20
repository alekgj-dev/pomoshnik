using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pomoshnik;

/// <summary>
/// Pomoshnik.exe --set-profile key=value [key=value ...]: the installer's "who to call for help" page writes the
/// helper's name and phone and his city into profile.json. Only these string fields can be set, an empty value
/// leaves a field as it is, and the file's // comments and other fields are kept (the value is replaced in place).
/// </summary>
static class ProfileSetter
{
    static readonly string[] Allowed = ["helperName", "helperPhone", "name", "city"];

    public static int Run(string[] pairs)
    {
        var values = new Dictionary<string, string>();
        foreach (var pair in pairs)
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0 || !Allowed.Contains(pair[..eq]))
            {
                Console.WriteLine($"Usage: Pomoshnik.exe --set-profile key=value ... (keys: {string.Join(", ", Allowed)})");
                return 1;
            }
            var value = pair[(eq + 1)..].Trim();
            if (value.Length > 0) values[pair[..eq]] = value;
        }
        if (values.Count == 0) return 0;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.ProfileFile)!);
            var text = File.Exists(AppPaths.ProfileFile) ? File.ReadAllText(AppPaths.ProfileFile) : UserFiles.ProfileTemplate;
            foreach (var (key, value) in values) text = SetField(text, key, value);
            File.WriteAllText(AppPaths.ProfileFile, text, new UTF8Encoding(false));
            Logger.Info($"--set-profile: set {string.Join(", ", values.Keys)}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Error("--set-profile failed", ex);
            Console.WriteLine(ex.Message);
            return 3;
        }
    }

    /// <summary>Replaces "key": "…" in place (skipping // comment lines), or adds the field right after the first non-comment {.</summary>
    internal static string SetField(string text, string key, string value)
    {
        var encoded = JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var pattern = new Regex("(\"" + Regex.Escape(key) + "\"\\s*:\\s*)\"(?:[^\"\\\\]|\\\\.)*\"");
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
            if (!pattern.IsMatch(lines[i])) continue;
            lines[i] = pattern.Replace(lines[i], m => m.Groups[1].Value + encoded, 1);
            return string.Join('\n', lines);
        }
        // Not there yet: add it after the first { that is not inside a // comment.
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
            int brace = lines[i].IndexOf('{');
            if (brace < 0) continue;
            lines[i] = lines[i][..(brace + 1)] + $"\n  \"{key}\": {encoded}," + lines[i][(brace + 1)..];
            return string.Join('\n', lines);
        }
        return "{\n  \"" + key + "\": " + encoded + "\n}\n";
    }
}
