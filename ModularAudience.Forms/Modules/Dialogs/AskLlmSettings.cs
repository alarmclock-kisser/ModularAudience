using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModularAudience.Llama;

namespace ModularAudience.Forms.Modules.Dialogs;

/// <summary>
/// Persisted configuration for the "Ask LLM" slice-splitting feature.
/// The API key is DPAPI-protected, never written in plaintext
/// (same pattern as <see cref="BreakbeatLlmSettings"/>).
/// </summary>
public sealed class AskLlmSettings
{
    private static readonly ILlmSecretProtector Protector = new WindowsLlmSecretProtector();

    /// <summary>OpenAI-compatible API base URL, e.g. https://api.openai.com/v1.</summary>
    public string Url { get; set; } = "https://api.openai.com/v1";

    public string Model { get; set; } = "gpt-4o-mini";

    /// <summary>Bearer token for the API. Never written in plaintext.</summary>
    [JsonIgnore]
    public string ApiKey { get; set; } = "";

    /// <summary>DPAPI-protected form of <see cref="ApiKey"/> that is persisted.</summary>
    public string ProtectedApiKey { get; set; } = "";

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ModularAudience", "ask-llm-settings.json");

    public void Normalize()
    {
        Url ??= "https://api.openai.com/v1";
        Model ??= "gpt-4o-mini";
    }

    public static AskLlmSettings Load(string? path = null)
    {
        path ??= SettingsPath;
        var result = File.Exists(path)
            ? JsonSerializer.Deserialize<AskLlmSettings>(File.ReadAllText(path)) ?? new()
            : new();
        result.Normalize();
        try
        {
            result.ApiKey = LlamaHttp.NormalizeApiKey(Protector.Unprotect(result.ProtectedApiKey));
        }
        catch (CryptographicException)
        {
            result.ApiKey = "";
        }
        return result;
    }

    public void Save(string? path = null)
    {
        path ??= SettingsPath;
        Normalize();
        ProtectedApiKey = Protector.Protect(LlamaHttp.NormalizeApiKey(ApiKey));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
