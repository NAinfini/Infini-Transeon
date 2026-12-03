using InfiniTranseon.App.Presentation;
using InfiniTranseon.App.Presentation.Services;
using InfiniTranseon.Contracts.Translation;

namespace InfiniTranseon.App.Bridge;

// Wire shapes of src/InfiniTranseon.Web/src/bridge/protocol.ts. Serialized with BridgeProtocol.Json
// (camelCase names, camelCase enum values).

public sealed record EmptyParams;

public sealed record HotkeyTargetRefDto(string ProfileId, string ProfileTargetId);

public sealed record HotkeyDto(
    string Action,
    string Gesture,
    bool Enabled,
    AppHotkeyScope Scope,
    IReadOnlyList<HotkeyTargetRefDto> Targets);

public sealed record HotkeyTargetDto(string ProfileId, string ProfileTargetId, string ProfileName, string TargetName);

public sealed record SettingsDto(
    UiThemePreference Theme,
    string UiLanguage,
    bool CheckUpdatesOnStartup,
    bool CloseToTray,
    bool StrictOffline,
    HistoryRetention HistoryRetention,
    IReadOnlyList<HotkeyDto> Hotkeys,
    AppOcrBackend OcrBackend);

public sealed record SettingsPatch(
    UiThemePreference? Theme,
    string? UiLanguage,
    bool? CheckUpdatesOnStartup,
    bool? CloseToTray,
    bool? StrictOffline,
    HistoryRetention? HistoryRetention,
    IReadOnlyList<HotkeyDto>? Hotkeys,
    AppOcrBackend? OcrBackend = null);

public sealed record HelloDto(int ProtocolVersion, string AppVersion, SettingsDto Settings);

public sealed record CloseChoiceParams(string Choice, bool Remember);

public sealed record LanguageDto(string Code, string Name);

public sealed record LanguagesDto(IReadOnlyList<LanguageDto> Source, IReadOnlyList<LanguageDto> Target);

public sealed record CaptureTargetDto(
    string Id,
    string Name,
    string Kind,
    string? ProcessName,
    int Width,
    int Height,
    bool Capturable,
    string? ErrorCode);

public sealed record TargetParams(string TargetId);

public sealed record SnapshotDto(string ImageUrl, int Width, int Height);

public sealed record CredentialDto(string ReferenceId, string Name, bool Present);

public sealed record ProviderDto(
    string Id,
    string Name,
    string Kind,
    bool Ready,
    bool Selectable,
    bool Translation,
    bool Vision,
    IReadOnlyList<CredentialDto> Credentials,
    bool RequiresEndpoint,
    string? Endpoint,
    string? DefaultEndpoint,
    bool CanOverrideEndpoint,
    string? Model,
    string? DefaultModel,
    bool CanOverrideModel,
    ModelReasoningEffort? ReasoningEffort,
    bool CanOverrideReasoningEffort,
    bool Ocr,
    string? ModelId,
    string? ModelVersion);

/// <summary>
/// Endpoint and model overrides of one provider; null restores the provider's default. ApiKey is
/// needed only when the endpoint moves to another origin.
/// </summary>
public sealed record ProviderConfigureParams(
    string ProviderId,
    string? Endpoint,
    string? Model,
    ModelReasoningEffort? ReasoningEffort,
    string? ApiKey);

public sealed record AddCustomProviderParams(
    string Name,
    string Endpoint,
    string Model,
    ModelReasoningEffort? ReasoningEffort,
    string ApiKey);

public sealed record ProviderIdParams(string ProviderId);

public sealed record ImportedProviderDto(ProviderDto? Provider);

public sealed record LocalModelDto(
    string ModelId,
    string Version,
    string Name,
    string Kind,
    LocalModelInstallState State,
    long DownloadBytes,
    string License,
    string Runtime,
    IReadOnlyList<string> SourceLanguages,
    IReadOnlyList<string> TargetLanguages,
    bool CanInstall,
    bool CanRemove)
{
    public string? Tier { get; init; }
    public bool PrefersGpu { get; init; }
}

public sealed record LocalModelsDto(
    LocalModelCatalogState CatalogState,
    string? Problem,
    bool StrictOffline,
    IReadOnlyList<LocalModelDto> Models);

public sealed record ModelParams(string ModelId, string Version);

public sealed record ModelProgressDto(
    string ModelId,
    string Version,
    string File,
    int CompletedFiles,
    int TotalFiles,
    long BytesReceived,
    long TotalBytes);

public sealed record SavedDto(bool Saved);

public sealed record ImportedProfileDto(string? ProfileId);

public sealed record OcrTestParams(string TargetId, RectDto Region, string SourceLanguage);

public sealed record OcrTestDto(string Text, double LatencyMs, string? EngineLanguage);

/// <summary>Tier is "fast" (Windows), "balanced" or "accurate" (PP-OCR); null asks for the saved choice.</summary>
public sealed record OcrPlanParams(string SourceLanguage, string? Tier = null);

/// <summary>
/// What local text recognition runs for one source language at one tier: Windows (with the
/// recognizer tag it holds) or PP-OCR (with the catalog packages it needs); "none" when Windows has
/// no recognizer for the language at the fast tier, or the catalog publishes no PP-OCR recognizer
/// for it at the others.
/// </summary>
public sealed record OcrPlanDto(string Engine, string? RecognizerTag, IReadOnlyList<LocalModelDto> Models, string Tier);

public sealed record SetKeyParams(string ProviderId, string? ReferenceId, string Secret);

public sealed record ClearKeyParams(string ProviderId, string? ReferenceId);

public sealed record ProviderTestParams(string ProviderId, string SourceLanguage, string TargetLanguage);

public sealed record ProviderTestDto(bool Ok, string? Text, double? LatencyMs, string? ErrorCode);

public sealed record RectDto(double X, double Y, double Width, double Height);

public sealed record QuickProfileParams(
    string? ProfileId,
    string Name,
    string TargetId,
    IReadOnlyList<RectDto> Regions,
    string ProviderId,
    string SourceLanguage,
    string TargetLanguage,
    string TriggerMode,
    string? OcrProviderId = null);

public sealed record ProfileIdDto(string ProfileId);

public sealed record ProfileSummaryDto(
    string Id,
    string Name,
    string TargetName,
    bool TargetAvailable,
    string? LiveTargetId,
    string SourceLanguage,
    string TargetLanguage,
    string ProviderId,
    int RegionCount);

public sealed record RegionSettingsDto(
    string RegionId,
    string Name,
    bool Enabled,
    double X,
    double Y,
    double Width,
    double Height,
    int Priority,
    int IntervalMs,
    string TriggerMode,
    bool TranslationEnabled,
    string ProviderId,
    string OverlayMode,
    string BackgroundMode,
    double BlurRadius,
    string? BackgroundColor,
    double Opacity,
    string? OutlineColor,
    double OutlineWidth,
    double PreferredFontSize,
    bool LockDegradation,
    bool VisionFallbackEnabled,
    string VisionFallbackProviderId,
    double VisionFallbackMinimumConfidence,
    IReadOnlyList<ChannelDto> Channels);

/// <summary>One translation channel of an area: its service, refinement steps and fallbacks.</summary>
public sealed record ChannelDto(
    string ChannelId,
    string TranslationGroupId,
    string ProviderId,
    string Label,
    bool Enabled,
    IReadOnlyList<string> RefinementProviderIds,
    IReadOnlyList<string> FallbackProviderIds,
    int RetryCount,
    int AttemptTimeoutMs,
    bool IncludeGameContext,
    bool IncludeRecentContext,
    bool MemoryCache,
    bool PersistentCache);

public sealed record TranslationGroupDto(string Id, string Name);

public sealed record TargetSettingsDto(string TargetId, string Name, IReadOnlyList<RegionSettingsDto> Regions);

public sealed record ProfileSettingsDto(
    string ProfileId,
    string Name,
    string SourceLanguage,
    string TargetLanguage,
    string GameName,
    string GameDescription,
    bool HistoryEnabled,
    int HistoryPanelEntryCount,
    bool SpeechEnabled,
    string SpeechVoiceId,
    IReadOnlyList<TranslationGroupDto> TranslationGroups,
    string ActiveTranslationGroupId,
    IReadOnlyList<TargetSettingsDto> Targets);

public sealed record RuntimeStateDto(
    string Phase,
    bool Paused,
    bool OverlayVisible,
    string? ProfileId,
    string? ProfileName,
    string? ErrorCode,
    bool TargetClosed,
    bool LocalModelsOnCpu,
    string? LocalModelsError);

public sealed record PausedParams(bool Paused);

public sealed record VisibleParams(bool Visible);

public sealed record VisibleDto(bool Visible);

public sealed record SpokenDto(bool Spoken);

public sealed record HistoryTranslationDto(string Label, string Provider, string Text);

public sealed record HistoryItemDto(
    string Id,
    string Time,
    string SourceText,
    string Region,
    IReadOnlyList<HistoryTranslationDto> Translations);

public sealed record GlossaryEntryDto(string Source, string Target, string Notes);

public sealed record GlossarySuggestionDto(string Source, string Kind, int Occurrences);

public sealed record StylePromptDto(int Version, string Name, string Template, string CreatedAt);

public sealed record GlossaryViewDto(
    IReadOnlyList<GlossaryEntryDto> Entries,
    IReadOnlyList<GlossarySuggestionDto> Suggestions,
    IReadOnlyList<StylePromptDto> StylePrompts,
    int ActiveStylePrompt);

public sealed record StylePromptSaveParams(string ProfileId, string Name, string Template);

public sealed record StylePromptActivateParams(string ProfileId, int Version);

public sealed record GlossaryUpsertParams(string ProfileId, GlossaryEntryDto Entry, string? Replacing);

public sealed record GlossarySourceParams(string ProfileId, string Source);

public sealed record GlossaryAcceptParams(string ProfileId, string Source, string Target);

public sealed record DiagnosticDto(string Time, string Severity, string Code, string Message);

public sealed record VoiceDto(string Id, string Name, string Language);

public sealed record UpdateStateDto(
    AppUpdateStatus Status,
    string CurrentVersion,
    string? AvailableVersion,
    bool Signed,
    string? ErrorCode);

public sealed record UpdateRespondParams(bool Accept);

public sealed record OpenProfileEvent(string ProfileId, bool Start);
