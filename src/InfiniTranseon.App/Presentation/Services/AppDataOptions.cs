namespace InfiniTranseon.App.Presentation.Services;

/// <summary>
/// Filesystem locations for the control app's real data stores, rooted under a single directory
/// (%LOCALAPPDATA%\InfiniTranseon by default, or INFINITRANSEON_DATA_DIR). The directory is created explicitly at composition;
/// any failure to create it or open the database propagates so startup opens the recovery window
/// instead of silently falling back to in-memory data.
/// </summary>
public sealed record AppDataOptions(string RootDirectory)
{
    public string DatabasePath => Path.Combine(RootDirectory, "infini-transeon.db");

    // User-authored declarative REST adapters. Definitions contain templates and credential
    // references only; secret values remain in Windows Credential Manager.
    public string CustomRestAdaptersPath => Path.Combine(RootDirectory, "rest-adapters.json");

    // Where the runtime status reporter writes JSONL status events that the diagnostics page reads.
    public string LogDirectory => Path.Combine(RootDirectory, "logs");

    // Metadata-only local crash reports. No dump or upload endpoint is created by default.
    public string CrashReportDirectory => Path.Combine(RootDirectory, "crash-reports");

    // Verified update installers and the monotonic signed release sequence state.
    public string UpdateDownloadDirectory => Path.Combine(RootDirectory, "updates");

    public string UpdateSequencePath => Path.Combine(RootDirectory, "update-sequence.json");

    // Optional local model packages live outside the application install and are populated only
    // after an explicit user-approved download from a separately signed model catalog.
    public string ModelDirectory => Path.Combine(RootDirectory, "models");

    public string ModelCatalogSequencePath => Path.Combine(
        ModelDirectory,
        "catalog-sequence.json");

    /// <summary>Overrides the data root, so automated end-to-end runs never touch a player's real data.</summary>
    public const string DataDirectoryVariable = "INFINITRANSEON_DATA_DIR";

    public static AppDataOptions Default => new(
        Environment.GetEnvironmentVariable(DataDirectoryVariable) is { Length: > 0 } overridden
            ? Path.GetFullPath(overridden)
            : PlayerRootDirectory);

    private static string PlayerRootDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InfiniTranseon");

    /// <summary>
    /// Null for the player's own data root, so API keys keep their real Credential Manager names.
    /// Any other root (INFINITRANSEON_DATA_DIR, tests) gets a short hash of its path, so such runs
    /// never read, spend or overwrite the player's keys.
    /// </summary>
    public string? CredentialNamespace
    {
        get
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RootDirectory));
            if (string.Equals(root, PlayerRootDirectory, StringComparison.OrdinalIgnoreCase))
                return null;
            byte[] hash = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(root.ToUpperInvariant()));
            return "data-" + Convert.ToHexString(hash)[..12].ToLowerInvariant();
        }
    }

    public void EnsureRootExists() => Directory.CreateDirectory(RootDirectory);
}
