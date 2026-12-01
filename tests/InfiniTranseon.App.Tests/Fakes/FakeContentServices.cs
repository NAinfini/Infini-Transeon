using InfiniTranseon.App.Controls;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Contracts.Translation;
using InfiniTranseon.Core.Runtime;

namespace InfiniTranseon.App.Presentation.Fakes;

// Fakes stand in for backend-integrated services in unit tests and for the seams whose real
// counterparts are owned by another work package. They are seeded with the content that previously
// lived in DesignData/SampleData.cs so the testable presentation graph stays deterministic. The real
// composition does NOT register these; production data comes exclusively from the real services.

public sealed class FakeRuntimeControlService : IRuntimeControlService
{
    private static readonly IReadOnlyList<RunningTarget> Seed =
    [
        new("Elden Ring — JP main story", "ELDEN RING™", "Healthy", StatusSeverity.Success, "212 ms", "6 / 6"),
        new("Persona 5 Royal", "P5R", "Degraded — OCR interval raised", StatusSeverity.Warning, "348 ms", "10 / 12"),
    ];

    public EngineRuntimeStatus Status { get; private set; } = EngineRuntimeStatus.Stopped;

    public EngineRuntimeStatusChange? LastChange { get; private set; }

    public bool IsPaused { get; private set; }

    public bool IsOverlayVisible { get; private set; } = true;

    public int SettingsApplyCount { get; private set; }

    public event EventHandler<EngineRuntimeStatusChange>? StatusChanged;

    public event EventHandler? TargetsChanged;

    public IReadOnlyList<RunningTarget> GetRunningTargets() =>
        Status == EngineRuntimeStatus.Running ? Seed : [];

    public Task StartAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty)
        {
            throw new ArgumentException("Profile ID cannot be empty.", nameof(profileId));
        }
        SetStatus(EngineRuntimeStatus.Locating);
        SetStatus(EngineRuntimeStatus.Starting);
        SetStatus(EngineRuntimeStatus.Running);
        TargetsChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Status != EngineRuntimeStatus.Stopped)
        {
            SetStatus(EngineRuntimeStatus.Stopping);
            SetStatus(EngineRuntimeStatus.Stopped);
            TargetsChanged?.Invoke(this, EventArgs.Empty);
        }
        return Task.CompletedTask;
    }

    public Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default)
    {
        IsPaused = paused;
        return Task.CompletedTask;
    }

    public Task SetOverlayVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        IsOverlayVisible = visible;
        return Task.CompletedTask;
    }

    public Task RequestManualOcrAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task DismissOnDemandAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<bool> ToggleHistoryPanelAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<bool> ReplaySpeechAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<IReadOnlyList<string>> GetRecentSourceTextAsync(
        Guid profileId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<ProfileRuntimeApplyResult> ApplyProfileAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            Status == EngineRuntimeStatus.Running
                ? ProfileRuntimeApplyResult.HotApplied
                : ProfileRuntimeApplyResult.SavedOnly);
    }

    public Task<ProfileRuntimeApplyResult> ApplySettingsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SettingsApplyCount++;
        return Task.FromResult(
            Status == EngineRuntimeStatus.Running
                ? ProfileRuntimeApplyResult.Restarted
                : ProfileRuntimeApplyResult.SavedOnly);
    }

    public Task<RuntimeThumbnail?> RequestThumbnailAsync(
        Guid targetId,
        int maximumLongEdge,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<RuntimeThumbnail?>(null);

    private void SetStatus(EngineRuntimeStatus status)
    {
        Status = status;
        var change = new EngineRuntimeStatusChange(status, DateTimeOffset.UtcNow);
        LastChange = change;
        StatusChanged?.Invoke(this, change);
    }
}

public sealed class FakeSettingsService : ISettingsService
{
    private static readonly IReadOnlyList<ProviderRow> Providers =
    [
        new("DeepL", "NMT · cloud", "Connected", StatusSeverity.Success, "API key stored in Windows Credential Manager")
        {
            Id = "translation.deepl",
            Credentials = [new("api-key", "API key", true)],
        },
        new("OpenAI compatible", "LLM · cloud", "Connected", StatusSeverity.Success, "Custom endpoint · streaming")
        {
            Id = "llm.openai",
            Credentials = [new("openai-api-key", "API key", true)],
        },
        new("Local MADLAD-400 3B", "NMT · local", "Not installed", StatusSeverity.Neutral, "4.1 GB download · Apache-2.0")
        {
            IsSelectable = false,
            IsLocalModel = true,
            CanDownloadModel = false,
        },
        new("Baidu Translate", "NMT · cloud", "Credential missing", StatusSeverity.Warning, "Add credentials to enable")
        {
            Id = "translation.baidu",
            Credentials =
            [
                new("translation.baidu.app-id", "APP ID", false),
                new("translation.baidu.secret", "Secret", false),
            ],
        },
    ];

    private ApplicationSettings _settings = new(
        UiThemePreference.System,
        StrictOffline: false,
        HistoryRetention.Days30,
        UiLanguage: "en-US");

    public Task<ApplicationSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_settings);

    public Task UpdateAsync(ApplicationSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ProviderRow>> GetProvidersAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Providers);

    public Task<ProviderRow> ImportRestAdapterAsync(
        Stream source,
        CancellationToken cancellationToken = default) =>
        Task.FromException<ProviderRow>(
            new NotSupportedException("Fake settings does not persist custom REST adapters."));

    public Task<ProviderRow> AddOpenAiCompatibleProviderAsync(
        string displayName,
        Uri endpoint,
        string model,
        ModelReasoningEffort? reasoningEffort,
        CancellationToken cancellationToken = default) =>
        Task.FromException<ProviderRow>(
            new NotSupportedException("Fake settings does not persist custom providers."));

    public Task RemoveCustomProviderAsync(
        string providerId,
        CancellationToken cancellationToken = default) =>
        Task.FromException(
            new NotSupportedException("Fake settings does not persist custom REST adapters."));
}

public sealed class FakeSecretReferenceService : ISecretReferenceService
{
    private readonly Dictionary<string, bool> _presence = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DeepL"] = true,
        ["OpenAI compatible"] = true,
        ["Baidu Translate"] = false,
    };

    public Task<IReadOnlyList<SecretReference>> GetReferencesAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<SecretReference> references =
        [
            new("deepl-api-key", "DeepL", "Windows Credential Manager", _presence["DeepL"]),
            new("openai-api-key", "OpenAI compatible", "Windows Credential Manager", _presence["OpenAI compatible"]),
            new("baidu-api-key", "Baidu Translate", "Windows Credential Manager", _presence["Baidu Translate"]),
        ];
        return Task.FromResult(references);
    }

    public Task<bool> HasSecretAsync(string providerId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        return Task.FromResult(_presence.TryGetValue(providerId, out bool present) && present);
    }

    public Task SetSecretAsync(string providerId, string secret, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        _presence[providerId] = true;
        return Task.CompletedTask;
    }

    public Task SetSecretAsync(
        string providerId,
        string credentialReference,
        string secret,
        CancellationToken cancellationToken = default) =>
        SetSecretAsync(providerId, secret, cancellationToken);

    public Task ClearSecretAsync(string providerId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        _presence[providerId] = false;
        return Task.CompletedTask;
    }

    public Task ClearSecretAsync(
        string providerId,
        string credentialReference,
        CancellationToken cancellationToken = default) =>
        ClearSecretAsync(providerId, cancellationToken);
}
