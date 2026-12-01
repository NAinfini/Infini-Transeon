using InfiniTranseon.App.Presentation;

namespace InfiniTranseon.App.Bridge;

// Wire shapes of src/InfiniTranseon.Web/src/bridge/protocol.ts. Serialized with BridgeProtocol.Json
// (camelCase names, camelCase enum values).

public sealed record EmptyParams;

public sealed record HotkeyDto(string Action, string Gesture, bool Enabled);

public sealed record SettingsDto(
    UiThemePreference Theme,
    string UiLanguage,
    bool CheckUpdatesOnStartup,
    bool CloseToTray,
    bool StrictOffline,
    HistoryRetention HistoryRetention,
    IReadOnlyList<HotkeyDto> Hotkeys);

public sealed record SettingsPatch(
    UiThemePreference? Theme,
    string? UiLanguage,
    bool? CheckUpdatesOnStartup,
    bool? CloseToTray,
    bool? StrictOffline,
    HistoryRetention? HistoryRetention,
    IReadOnlyList<HotkeyDto>? Hotkeys);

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
    string? Endpoint);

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
    string TriggerMode);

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
    double VisionFallbackMinimumConfidence);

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
    IReadOnlyList<TargetSettingsDto> Targets);

public sealed record RuntimeStateDto(
    string Phase,
    bool Paused,
    bool OverlayVisible,
    string? ProfileId,
    string? ProfileName,
    string? ErrorCode);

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

public sealed record GlossaryViewDto(
    IReadOnlyList<GlossaryEntryDto> Entries,
    IReadOnlyList<GlossarySuggestionDto> Suggestions);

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
