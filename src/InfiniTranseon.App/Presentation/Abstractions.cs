using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Contracts.Translation;
using InfiniTranseon.Core.Profiles;

namespace InfiniTranseon.App.Presentation;

public enum UiThemePreference
{
    System,
    Light,
    Dark,
}

public enum HistoryRetention
{
    Off,
    Days30,
    Days90,
}

public enum AppPerformancePreset
{
    Eco,
    Balanced,
    Performance,
}

/// <summary>Presentation mirror of <see cref="Core.Settings.OcrBackendPreference"/>.</summary>
public enum AppOcrBackend
{
    Automatic,
    Windows,
    Local,
    LocalAccurate,
}

public sealed record ApplicationSettings(
    UiThemePreference Theme,
    bool StrictOffline,
    HistoryRetention HistoryRetention,
    string UiLanguage,
    IReadOnlyList<AppHotkeyBinding>? Hotkeys = null,
    AppPerformancePreset PerformancePreset = AppPerformancePreset.Balanced,
    bool ReducedMotion = false,
    IReadOnlyDictionary<string, string>? ProviderEndpoints = null,
    bool CloseToTray = true,
    bool CloseToTrayConfirmed = false,
    IReadOnlyList<Guid>? PinnedProfileIds = null,
    AppOcrBackend OcrBackend = AppOcrBackend.Automatic,
    IReadOnlyDictionary<string, string>? ProviderModels = null,
    IReadOnlyDictionary<string, ModelReasoningEffort>? ProviderReasoningEfforts = null,
    bool CheckUpdatesOnStartup = true)
{
    public IReadOnlyList<AppHotkeyBinding> EffectiveHotkeys =>
        HotkeyDefaults.Complete(Hotkeys);

    public IReadOnlyDictionary<string, string> EffectiveProviderEndpoints =>
        ProviderEndpoints ?? new Dictionary<string, string>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> EffectiveProviderModels =>
        ProviderModels ?? new Dictionary<string, string>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, ModelReasoningEffort> EffectiveProviderReasoningEfforts =>
        ProviderReasoningEfforts ??
        new Dictionary<string, ModelReasoningEffort>(StringComparer.Ordinal);

    public IReadOnlyList<Guid> EffectivePinnedProfileIds => PinnedProfileIds ?? [];
}

/// <summary>Read-only profile-target directory for settings that store stable profile/target pairs.</summary>
public interface IProfileTargetDirectory
{
    Task<IReadOnlyList<ProfileTargetDirectoryEntry>> GetTargetsAsync(
        CancellationToken cancellationToken = default);
}

public sealed record ProfileTargetDirectoryEntry(
    Guid ProfileId,
    Guid ProfileTargetId,
    string ProfileName,
    string TargetName);

// Backing repositories are asynchronous SQLite/credential stores, so every read and mutation is
// async. View models call these from an explicit InitializeAsync/load pattern and surface failures
// as inline errors; no member blocks or swallows exceptions.
public interface IProfileService
{
    Task<IReadOnlyList<ProfileCard>> GetProfilesAsync(CancellationToken cancellationToken = default);

    // Loads an existing profile as an editable draft, or null when the id is unknown.
    Task<ProfileEditModel?> LoadForEditAsync(Guid profileId, CancellationToken cancellationToken = default);

    // Distinct provider ids the runtime would call for enabled translation channels and cloud OCR
    // regions, including fallbacks and refinement steps. The readiness check uses this before an
    // engine launch so a missing provider configuration cannot fail on the first frame.
    Task<IReadOnlyList<string>> GetRequiredProviderIdsAsync(
        Guid profileId,
        CancellationToken cancellationToken = default);

    // Persists a new (ProfileId == Guid.Empty) or existing profile and returns its id.
    Task<Guid> SaveAsync(ProfileEditModel profile, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid profileId, CancellationToken cancellationToken = default);

    Task ExportAsync(
        Guid profileId,
        Stream destination,
        CancellationToken cancellationToken = default);

    Task<Guid> ImportAsync(Stream source, CancellationToken cancellationToken = default);
}

public interface IWorkbenchService
{
    Task<WorkbenchProfileDraft?> LoadAsync(
        Guid profileId,
        CancellationToken cancellationToken = default);

    Task<ProfileRuntimeApplyResult> SaveAndApplyAsync(
        WorkbenchProfileDraft profile,
        CancellationToken cancellationToken = default);
}

public enum RuntimeTargetSelectionMode
{
    AllTargets,
    ExplicitTargets,
}

/// <summary>
/// A runtime target selection preserves the important difference between all active targets and
/// an explicit empty result (for example, when no active target owns the foreground window).
/// </summary>
public sealed record RuntimeTargetSelection
{
    private RuntimeTargetSelection(
        RuntimeTargetSelectionMode mode,
        IReadOnlyList<AppHotkeyTargetReference> targets)
    {
        Mode = mode;
        Targets = targets;
    }

    public static RuntimeTargetSelection All { get; } =
        new(RuntimeTargetSelectionMode.AllTargets, []);

    public RuntimeTargetSelectionMode Mode { get; }

    public IReadOnlyList<AppHotkeyTargetReference> Targets { get; }

    public static RuntimeTargetSelection Explicit(
        IEnumerable<AppHotkeyTargetReference> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        AppHotkeyTargetReference[] owned = targets.ToArray();
        if (owned.Length > 128 ||
            owned.Any(target => target.ProfileId == Guid.Empty ||
                target.ProfileTargetId == Guid.Empty) ||
            owned.Distinct().Count() != owned.Length)
        {
            throw new ArgumentException(
                "Explicit runtime targets must be unique valid profile-target references.",
                nameof(targets));
        }
        return new RuntimeTargetSelection(
            RuntimeTargetSelectionMode.ExplicitTargets,
            Array.AsReadOnly(owned));
    }
}

public sealed record RuntimeTargetDescriptor(
    AppHotkeyTargetReference Reference,
    TargetInstanceId TargetInstanceId,
    RuntimeCaptureTargetKind Kind,
    ulong NativeHandle);

public sealed record RuntimeScopedControlResult(
    bool Applied,
    string ReasonCode,
    int ResolvedTargetCount);

public sealed record TranslationGroupOption(Guid TranslationGroupId, string Name);

public sealed record TranslationGroupSwitchResult(
    bool Applied,
    string StatusCode,
    int ReplayedTargetCount,
    int WaitingTargetCount);

// Facade over the EngineHost runtime lifecycle for the UI. Status mirrors the Contracts
// EngineRuntimeStatus state machine verbatim (including ExecutableNotFound carrying the searched
// paths in LastChange). Control calls propagate real failures — notably
// EngineRuntimeUnsupportedOperationException for operations protocol v1 does not carry — so view
// models surface them instead of pretending success.
public interface IRuntimeControlService
{
    EngineRuntimeStatus Status { get; }

    // The most recent status transition (error code, searched paths); null before the first start.
    EngineRuntimeStatusChange? LastChange { get; }

    bool IsPaused { get; }

    bool IsOverlayVisible { get; }

    // True while the engine runs but every window of the running profile has closed, so nothing
    // is captured until the user stops and starts the profile again.
    bool IsTargetClosed => false;

    // True once a local model worker reported that its models run on the CPU, or local OCR fell
    // back from the GPU vision model to the CPU recognizer.
    bool LocalModelsOnCpu => false;

    // Why the local model worker did not start (a local.* error code), while that is the case.
    string? LocalModelsError => null;

    event EventHandler<EngineRuntimeStatusChange>? StatusChanged;

    // Raised whenever the running capture-target set or its user-visible control state changes.
    event EventHandler? TargetsChanged;

    IReadOnlyList<RunningTarget> GetRunningTargets();

    IReadOnlyList<RuntimeTargetDescriptor> GetRuntimeTargetDescriptors() => [];

    Task StartAsync(Guid profileId, CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);

    Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default);

    Task SetOverlayVisibleAsync(bool visible, CancellationToken cancellationToken = default);

    Task RequestManualOcrAsync(CancellationToken cancellationToken = default);

    // Clears the held results of on-hotkey regions.
    Task DismissOnDemandAsync(CancellationToken cancellationToken = default) =>
        Task.FromException(new NotSupportedException("engine.runtime.unsupported.dismissOnDemand"));

    // Shows or hides the in-game history panel; returns whether it is now shown.
    Task<bool> ToggleHistoryPanelAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<bool>(new NotSupportedException("engine.runtime.unsupported.toggleHistoryPanel"));

    // Reads the last spoken translation aloud again; false when nothing was spoken yet.
    Task<bool> ReplaySpeechAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<bool>(new NotSupportedException("engine.runtime.unsupported.replaySpeech"));

    // Source text the running profile translated this session, newest first; empty when the
    // profile is not running.
    Task<IReadOnlyList<string>> GetRecentSourceTextAsync(
        Guid profileId,
        CancellationToken cancellationToken = default) =>
        Task.FromException<IReadOnlyList<string>>(new NotSupportedException("engine.runtime.unsupported.recentSourceText"));

    Task<RuntimeScopedControlResult> TogglePausedAsync(
        RuntimeTargetSelection selection,
        CancellationToken cancellationToken = default) =>
        Task.FromException<RuntimeScopedControlResult>(
            new NotSupportedException("engine.runtime.unsupported.targetScopedPause"));

    Task<RuntimeScopedControlResult> ToggleOverlayAsync(
        RuntimeTargetSelection selection,
        CancellationToken cancellationToken = default) =>
        Task.FromException<RuntimeScopedControlResult>(
            new NotSupportedException("engine.runtime.unsupported.targetScopedOverlay"));

    Task<RuntimeScopedControlResult> RequestManualOcrAsync(
        RuntimeTargetSelection selection,
        CancellationToken cancellationToken = default) =>
        Task.FromException<RuntimeScopedControlResult>(
            new NotSupportedException("engine.runtime.unsupported.targetScopedManualOcr"));

    Task<ProfileRuntimeApplyResult> ApplyProfileAsync(
        Guid profileId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ProfileRuntimeApplyResult.SavedOnly);

    Task<ProfileRuntimeApplyResult> ApplySettingsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ProfileRuntimeApplyResult.SavedOnly);

    Task<RuntimeThumbnail?> RequestThumbnailAsync(
        Guid targetId,
        int maximumLongEdge,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<RuntimeThumbnail?>(null);

    Task<IReadOnlyList<TranslationGroupOption>> GetActiveTranslationGroupsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TranslationGroupOption>>([]);

    Task<TranslationGroupSwitchResult> SwitchTranslationGroupAsync(
        Guid translationGroupId,
        CancellationToken cancellationToken = default) =>
        Task.FromException<TranslationGroupSwitchResult>(
            new NotSupportedException("engine.runtime.unsupported.translationGroup"));
}

public enum ProfileRuntimeApplyResult
{
    SavedOnly,
    HotApplied,
    Restarted,
}

public interface IHistoryService
{
    void SelectProfile(Guid? profileId);

    Task<ProfileHistoryConfiguration?> GetProfileConfigurationAsync(
        CancellationToken cancellationToken = default);

    Task UpdateProfileConfigurationAsync(
        ProfileHistoryConfiguration configuration,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<HistoryEvent>> GetEventsAsync(CancellationToken cancellationToken = default);

    Task SaveCorrectionAsync(
        HistoryEvent historyEvent,
        string correctedText,
        CancellationToken cancellationToken = default);
}

public interface IDiagnosticsService
{
    Task<IReadOnlyList<DiagnosticEvent>> GetEventsAsync(CancellationToken cancellationToken = default);
}

// The glossary and its pending name suggestions live in the profile document; every change is
// saved and re-applied to a running runtime.
public interface IGlossaryService
{
    Task<GlossaryState> GetAsync(Guid profileId, CancellationToken cancellationToken = default);

    Task<GlossaryState> UpsertAsync(
        Guid profileId,
        ProfileGlossaryEntry entry,
        string? replacingSource,
        CancellationToken cancellationToken = default);

    Task<GlossaryState> RemoveAsync(Guid profileId, string source, CancellationToken cancellationToken = default);

    Task<GlossaryState> SuggestAsync(Guid profileId, CancellationToken cancellationToken = default);

    Task<GlossaryState> AcceptSuggestionAsync(
        Guid profileId,
        ProfileGlossaryEntry entry,
        CancellationToken cancellationToken = default);

    Task<GlossaryState> RejectSuggestionAsync(
        Guid profileId,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>Merges a glossary file (.itrglossary) into the profile; an imported term replaces one with the same source.</summary>
    Task<GlossaryState> ImportAsync(Guid profileId, Stream source, CancellationToken cancellationToken = default);

    Task ExportAsync(Guid profileId, Stream destination, CancellationToken cancellationToken = default);

    /// <summary>Saves a new style prompt version and makes it the active one.</summary>
    Task<GlossaryState> SaveStylePromptAsync(
        Guid profileId,
        string name,
        string template,
        CancellationToken cancellationToken = default);

    Task<GlossaryState> ActivateStylePromptAsync(
        Guid profileId,
        int version,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves a resource key to text in the language currently in effect. Services that assemble
/// display rows take this rather than a <c>ResourceLoader</c>: the loader is a WinRT activation that
/// is not registered in every host these services run in, and the indirection lets a test assert on
/// the text a row will actually show without standing up the resource system.
/// </summary>
public delegate string ResourceTextLookup(string resourceKey);

public interface ISettingsService
{
    Task<ApplicationSettings> GetSettingsAsync(CancellationToken cancellationToken = default);

    Task UpdateAsync(ApplicationSettings settings, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProviderRow>> GetProvidersAsync(CancellationToken cancellationToken = default);

    Task<ProviderRow> ImportRestAdapterAsync(
        Stream source,
        CancellationToken cancellationToken = default);

    Task<ProviderRow> AddOpenAiCompatibleProviderAsync(
        string displayName,
        Uri endpoint,
        string model,
        ModelReasoningEffort? reasoningEffort,
        CancellationToken cancellationToken = default);

    Task RemoveCustomProviderAsync(
        string providerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets or clears (null) a provider's endpoint, model and reasoning-effort overrides. A value equal
    /// to the provider's default clears the override. Moving the endpoint to another origin needs the
    /// key entered again (<paramref name="apiKey"/>), because a stored key is bound to its origin.
    /// </summary>
    Task<ProviderRow> ConfigureProviderAsync(
        string providerId,
        string? endpoint,
        string? model,
        ModelReasoningEffort? reasoningEffort,
        string? apiKey,
        CancellationToken cancellationToken = default) =>
        Task.FromException<ProviderRow>(new NotSupportedException("settings.unsupported.configureProvider"));
}

// Update metadata and progress only. Release manifests and downloaded binaries are verified by the
// Core update service before this presentation seam reports an installer as ready.
public interface IAppUpdateService
{
    AppUpdateSnapshot Snapshot { get; }

    event EventHandler? Changed;

    Task CheckAsync(
        bool explicitUserAction,
        bool mainUiVisible,
        CancellationToken cancellationToken = default);

    Task DownloadInstallerAsync(
        bool userApproved,
        CancellationToken cancellationToken = default);
}

// References and presence only; the secret value never crosses into the presentation layer. Set/Clear
// write straight through to the OS credential store. HasSecret returns presence without exposing value.
public interface ISecretReferenceService
{
    Task<IReadOnlyList<SecretReference>> GetReferencesAsync(CancellationToken cancellationToken = default);

    Task<bool> HasSecretAsync(string providerId, CancellationToken cancellationToken = default);

    Task SetSecretAsync(string providerId, string secret, CancellationToken cancellationToken = default);

    Task SetSecretAsync(
        string providerId,
        string credentialReference,
        string secret,
        CancellationToken cancellationToken = default);

    Task ClearSecretAsync(string providerId, CancellationToken cancellationToken = default);

    Task ClearSecretAsync(
        string providerId,
        string credentialReference,
        CancellationToken cancellationToken = default);
}
