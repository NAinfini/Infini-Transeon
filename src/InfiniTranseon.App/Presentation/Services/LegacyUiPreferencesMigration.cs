using System.Text.Json;

namespace InfiniTranseon.App.Presentation.Services;

public sealed record UiPreferences(bool CheckUpdatesOnStartup = true);

/// <summary>
/// Preferences that only the App reads, in a small JSON file beside the database. The Core
/// application-settings schema has no field for them; a missing or unreadable file means defaults,
/// and that fallback is reported once through <paramref name="recordFallback"/>.
/// </summary>
public sealed class UiPreferencesStore(string path, Action<string>? recordFallback = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path = path ?? throw new ArgumentNullException(nameof(path));

    public UiPreferences Load()
    {
        if (!File.Exists(_path))
            return new UiPreferences();
        try
        {
            return JsonSerializer.Deserialize<UiPreferences>(File.ReadAllText(_path), Json) ?? new UiPreferences();
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            recordFallback?.Invoke(exception.GetType().Name);
            return new UiPreferences();
        }
    }

    public void Save(UiPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(preferences, Json));
        File.Move(temporary, _path, overwrite: true);
    }
}
