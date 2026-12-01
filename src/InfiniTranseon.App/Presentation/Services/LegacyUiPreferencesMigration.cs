using System.Text.Json;
using InfiniTranseon.Core.Settings;

namespace InfiniTranseon.App.Presentation.Services;

/// <summary>
/// Moves the "check for updates on startup" choice from the retired ui-preferences.json beside the
/// database into the Core application settings, then deletes the file. A file that cannot be read is
/// left in place and reported, so the choice is never lost silently.
/// </summary>
public static class LegacyUiPreferencesMigration
{
    public const string FileName = "ui-preferences.json";

    private sealed record LegacyPreferences(bool CheckUpdatesOnStartup = true);

    /// <returns>The failure type when the legacy file exists but could not be migrated; otherwise null.</returns>
    public static async Task<string?> RunAsync(
        string rootDirectory,
        ApplicationSettingsRepository settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(settings);
        string path = Path.Combine(rootDirectory, FileName);
        if (!File.Exists(path))
            return null;
        try
        {
            LegacyPreferences legacy = JsonSerializer.Deserialize<LegacyPreferences>(
                await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new LegacyPreferences();
            Core.Settings.ApplicationSettings current = await settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            await settings.SaveAsync(
                current with { CheckUpdatesOnStartup = legacy.CheckUpdatesOnStartup },
                cancellationToken).ConfigureAwait(false);
            File.Delete(path);
            return null;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return exception.GetType().Name;
        }
    }
}
