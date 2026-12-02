using InfiniTranseon.App.Controls;
using InfiniTranseon.Contracts.Translation;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Profiles;

namespace InfiniTranseon.App.Presentation;

// Presentation contracts for the control UI. They carry IDs, metadata, and display
// strings only — never full capture frames or secret values (see frontend plan Task 1).

// Properties are declared settable in the body (rather than left as positional init-only) because the
// WinUI x:Bind XAML compiler emits get+set accessors in XamlTypeInfo for every bound member of an
// x:DataType; init-only setters fail CS8852 there. Positional construction, `with`, and record value
// equality are all preserved by initializing each settable property from its positional parameter.
/// <summary>
/// Whether the profile's capture target is something this machine is showing right now. Stored
/// configuration cannot answer this on its own: a window title recorded last week names nothing until
/// that game is running again. The badge on the card and the readiness checklist in the workspace are
/// both this one fact, so neither infers it from the other's wording.
/// </summary>
public enum ProfileTargetMatchState
{
    /// <summary>The profile has no capture target yet.</summary>
    NotConfigured,

    /// <summary>Every capture target the profile names was found.</summary>
    Matched,

    /// <summary>At least one capture target names something this machine is not showing.</summary>
    Missing,
}

public sealed record ProfileCard(
    Guid ProfileId,
    string Name,
    string TargetDescription,
    string Resolution,
    string Languages,
    int RegionCount,
    int ChannelCount,
    ProfileTargetMatchState MatchState,
    string MatchStateText,
    StatusSeverity MatchSeverity,
    string PrimaryAction,
    bool IsPinned = false,
    // Identity of the live target the card's first profile target currently resolves to, so the
    // card can show a frame of it. Zero while nothing on this machine matches, which is the same
    // condition MatchState reports as Missing.
    Guid TargetProbeId = default,
    ulong TargetNativeHandle = 0,
    string TargetProbeKind = "")
{
    public Guid ProfileId { get; set; } = ProfileId;
    public string Name { get; set; } = Name;
    public string TargetDescription { get; set; } = TargetDescription;
    public string Resolution { get; set; } = Resolution;
    public string Languages { get; set; } = Languages;
    public int RegionCount { get; set; } = RegionCount;
    public int ChannelCount { get; set; } = ChannelCount;
    public ProfileTargetMatchState MatchState { get; set; } = MatchState;
    public string MatchStateText { get; set; } = MatchStateText;
    public StatusSeverity MatchSeverity { get; set; } = MatchSeverity;
    public string PrimaryAction { get; set; } = PrimaryAction;
    public bool IsPinned { get; set; } = IsPinned;
    public Guid TargetProbeId { get; set; } = TargetProbeId;
    public ulong TargetNativeHandle { get; set; } = TargetNativeHandle;
    public string TargetProbeKind { get; set; } = TargetProbeKind;
}

public enum RegionPriorityLevel
{
    P0,
    P1,
    P2,
    P3,
}

public enum RegionContextRole
{
    None,
    Speaker,
    Scene,
    Dialogue,
}

// A single OCR region as entered in the setup wizard or edited in the workbench. Identity and
// normalized bounds travel with the draft so saving metadata never resets a calibrated region.
public sealed record ProfileRegionDraft(
    string Name,
    RegionPriorityLevel Priority,
    Guid RegionId = default,
    double X = 0,
    double Y = 0,
    double Width = 1,
    double Height = 1,
    RegionContextRole ContextRole = RegionContextRole.None,
    RegionTriggerMode TriggerMode = RegionTriggerMode.Continuous);

public sealed record ProfileCaptureTargetDraft(
    Guid TargetId,
    string Name,
    string Kind,
    string Resolution,
    OverlayPixelRect? DesktopRegion = null);

// Presentation-level profile draft. The wizard builds this from purely presentation/contract types;
// the real profile service maps it to a Core ProfileDocument so no view model touches Core types.
public sealed record ProfileEditModel(
    Guid ProfileId,
    string Name,
    string SourceLanguage,
    string TargetLanguage,
    Guid TargetId,
    string TargetName,
    string TargetKind,
    string Resolution,
    string TranslationProviderId,
    IReadOnlyList<ProfileRegionDraft> Regions,
    OverlayPixelRect? DesktopRegion = null,
    IReadOnlyList<ProfileCaptureTargetDraft>? CaptureTargets = null,
    string? CloudOcrProviderId = null)
{
    public IReadOnlyList<ProfileCaptureTargetDraft> EffectiveCaptureTargets =>
        CaptureTargets is { Count: > 0 }
            ? CaptureTargets
            :
            [
                new ProfileCaptureTargetDraft(
                    TargetId,
                    TargetName,
                    TargetKind,
                    Resolution,
                    DesktopRegion),
            ];
}

public sealed record WorkbenchChannelDraft(
    Guid ChannelId,
    string ProviderId,
    string Label,
    bool Enabled,
    int DisplayOrder,
    IReadOnlyList<string>? RefinementProviderIds = null,
    int AttemptTimeoutMilliseconds = 30_000,
    int RetryCount = 0,
    IReadOnlyList<string>? FallbackProviderIds = null,
    bool IncludeGameContext = true,
    bool IncludeRecentContext = true,
    bool MemoryCacheEnabled = true,
    bool PersistentCacheEnabled = false,
    Guid TranslationGroupId = default)
{
    // XAML 类型信息生成器会为 init-only 属性发出赋值代码(CS8852),故按本文件既有模式
    // (HistoryEvent/ProviderRow)重声明为可写属性。
    public Guid ChannelId { get; set; } = ChannelId;

    public string ProviderId { get; set; } = ProviderId;

    public string Label { get; set; } = Label;

    public bool Enabled { get; set; } = Enabled;

    public int DisplayOrder { get; set; } = DisplayOrder;

    public IReadOnlyList<string>? RefinementProviderIds { get; set; } = RefinementProviderIds;
    public int AttemptTimeoutMilliseconds { get; set; } = AttemptTimeoutMilliseconds;
    public int RetryCount { get; set; } = RetryCount;
    public IReadOnlyList<string>? FallbackProviderIds { get; set; } = FallbackProviderIds;
    public bool IncludeGameContext { get; set; } = IncludeGameContext;
    public bool IncludeRecentContext { get; set; } = IncludeRecentContext;
    public bool MemoryCacheEnabled { get; set; } = MemoryCacheEnabled;
    public bool PersistentCacheEnabled { get; set; } = PersistentCacheEnabled;
    public Guid TranslationGroupId { get; set; } = TranslationGroupId;

    public IReadOnlyList<string> EffectiveRefinementProviderIds =>
        RefinementProviderIds ?? [];
    public IReadOnlyList<string> EffectiveFallbackProviderIds => FallbackProviderIds ?? [];

    public string RefinementSummary =>
        string.Join(" → ", EffectiveRefinementProviderIds);
}

public sealed record WorkbenchRegionDraft(
    Guid RegionId,
    string Name,
    bool Enabled,
    double X,
    double Y,
    double Width,
    double Height,
    RegionPriorityLevel Priority,
    int RecognitionIntervalMilliseconds,
    string OcrProviderId,
    string RecognitionLanguage,
    double DetectionScale,
    bool DetectOrientation,
    bool UseCloudOcr,
    long CloudConsentPolicyRevision,
    bool TranslationEnabled,
    IReadOnlyList<WorkbenchChannelDraft> Channels,
    string LineBreakMode,
    string? CustomLineSeparator,
    int MaximumLines,
    string LineAlignment,
    RegionContextRole ContextRole,
    string OverlayMode,
    string OverlayBackgroundMode,
    string? BackgroundColor,
    string? TextColor,
    double OverlayOpacity,
    double BlurRadius,
    bool LockDegradation,
    double PreferredFontSize = 24,
    string? OutlineColor = null,
    double OutlineWidth = 1,
    int OverlayMaximumHeight = 0,
    bool OverlayAutomaticShrink = true,
    bool OverlayNoScrollOverflow = true,
    RegionTriggerMode TriggerMode = RegionTriggerMode.Continuous,
    bool VisionFallbackEnabled = false,
    string VisionFallbackProviderId = "",
    double VisionFallbackMinimumConfidence = 0.6);

public sealed record WorkbenchTargetDraft(
    Guid TargetId,
    string Name,
    string Kind,
    bool Enabled,
    int DetectionLongEdge,
    bool ScanRemainingArea,
    int RemainingAreaIntervalMilliseconds,
    IReadOnlyList<WorkbenchRegionDraft> Regions);

public sealed record WorkbenchTranslationGroupDraft(Guid TranslationGroupId, string Name);

public sealed record WorkbenchProfileDraft(
    Guid ProfileId,
    string Name,
    string SourceLanguage,
    string TargetLanguage,
    string GameName,
    string GameDescription,
    int RecentLineCount,
    IReadOnlyList<WorkbenchTargetDraft> Targets,
    IReadOnlyList<WorkbenchTranslationGroupDraft>? TranslationGroups = null,
    Guid ActiveTranslationGroupId = default,
    bool SpeechEnabled = false,
    string SpeechVoiceId = "",
    bool HistoryEnabled = false,
    int HistoryPanelEntryCount = 8)
{
    public IReadOnlyList<WorkbenchTranslationGroupDraft> EffectiveTranslationGroups =>
        TranslationGroups is { Count: > 0 }
            ? TranslationGroups
            : [new(ProfileDocument.DefaultTranslationGroupId, "Default")];
}

public sealed record GlossaryState(
    IReadOnlyList<ProfileGlossaryEntry> Entries,
    IReadOnlyList<GlossarySuggestion> PendingSuggestions,
    IReadOnlyList<ProfileStylePromptVersion> StylePrompts,
    int ActiveStylePrompt);

public sealed record RunningTarget(
    string ProfileName,
    string WindowTitle,
    string HealthText,
    StatusSeverity HealthSeverity,
    string LatencyP95,
    string ActiveRegions);

public sealed record ProfileHistoryConfiguration(
    Guid ProfileId,
    bool Enabled,
    int MaxAgeDays,
    long MaxBytes);

public sealed record HistoryEvent(
    string Timestamp,
    string SourceText,
    string Region,
    IReadOnlyList<ChannelResult> Channels,
    Guid ProfileId = default,
    Guid SourceEventId = default,
    string ProfileName = "")
{
    public string Timestamp { get; set; } = Timestamp;
    public string SourceText { get; set; } = SourceText;
    public string Region { get; set; } = Region;
    public IReadOnlyList<ChannelResult> Channels { get; set; } = Channels;
    public Guid ProfileId { get; set; } = ProfileId;
    public Guid SourceEventId { get; set; } = SourceEventId;
    public string ProfileName { get; set; } = ProfileName;
    public DateTimeOffset CapturedAtUtc { get; set; }
}

public sealed record ChannelResult(
    string ChannelLabel,
    string Provider,
    string Text,
    string StateText,
    StatusSeverity StateSeverity,
    string Latency);

public sealed record ProviderRow(
    string Name,
    string Kind,
    string StateText,
    StatusSeverity StateSeverity,
    string Detail)
{
    public string Name { get; set; } = Name;
    public string Kind { get; set; } = Kind;
    public string StateText { get; set; } = StateText;
    public StatusSeverity StateSeverity { get; set; } = StateSeverity;
    public string Detail { get; set; } = Detail;
    public string Id { get; set; } = Name;
    public bool IsSelectable { get; set; } = true;
    public bool IsTranslationProvider { get; set; } = true;
    public bool IsOcrProvider { get; set; }
    public bool IsCustom { get; set; }
    public bool IsLocalModel { get; set; }
    public bool CanDownloadModel { get; set; }
    public bool CanRemoveModel { get; set; }
    public string? ModelId { get; set; }
    public string? ModelVersion { get; set; }
    public string? ModelLicense { get; set; }
    public string? ModelRuntime { get; set; }
    public string? ModelPackageDirectory { get; set; }
    public string? ModelDownloadSize { get; set; }
    public bool RequiresEndpoint { get; set; }
    public string? Endpoint { get; set; }
    public string? EndpointPlaceholder { get; set; }
    public string? DefaultEndpoint { get; set; }
    public string? Model { get; set; }
    public string? DefaultModel { get; set; }
    public bool CanOverrideEndpoint { get; set; }
    public bool CanOverrideModel { get; set; }
    public bool IsEndpointOverridden { get; set; }
    public bool IsModelOverridden { get; set; }
    public ModelReasoningEffort? ReasoningEffort { get; set; }
    public bool CanOverrideReasoningEffort { get; set; }
    public bool IsReasoningEffortOverridden { get; set; }
    public bool AcceptsImageInput { get; set; }
    public IReadOnlyList<ProviderCredentialField> Credentials { get; set; } = [];
    public bool CanConfigure =>
        Credentials.Count > 0 || RequiresEndpoint || DefaultEndpoint is not null ||
        DefaultModel is not null || CanOverrideReasoningEffort;
    public bool IsReady =>
        IsSelectable &&
        (!RequiresEndpoint || !string.IsNullOrWhiteSpace(Endpoint)) &&
        (Credentials.Count == 0 || Credentials.All(credential => credential.IsPresent));
}

public sealed record ProviderCredentialField(
    string ReferenceId,
    string DisplayName,
    bool IsPresent)
{
    public string ReferenceId { get; set; } = ReferenceId;
    public string DisplayName { get; set; } = DisplayName;
    public bool IsPresent { get; set; } = IsPresent;
}

/// <summary>
/// One persisted status-log entry, still in the log's own machine vocabulary. Localization is the
/// page's job because the resource loader follows the user's language, and the log does not: pre-
/// rendering prose here would freeze an event into whatever language was active when it was read.
/// <see cref="StatusEventPresenter"/> turns <see cref="Category"/> and <see cref="MessageKey"/> into
/// resource keys; <see cref="ErrorCode"/> stays verbatim as the diagnosable detail.
/// </summary>
public sealed record DiagnosticEvent(
    DateTimeOffset OccurredAtUtc,
    string Category,
    string ErrorCode,
    string MessageKey,
    StatusSeverity Severity);

// Handle to a secret held by the OS credential store. The UI never receives the value.
public sealed record SecretReference(
    string ReferenceId,
    string ProviderId,
    string StorageLocation,
    bool IsPresent);

public enum AppUpdateStatus
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    ReadyToInstall,
    DisabledByOfflineMode,
    Failed,
}

public sealed record AppUpdateSnapshot(
    AppUpdateStatus Status,
    string CurrentVersion,
    string? AvailableVersion = null,
    string? InstallerPath = null,
    string? ErrorCode = null,
    bool InstallerIsAuthenticodeSigned = false);
