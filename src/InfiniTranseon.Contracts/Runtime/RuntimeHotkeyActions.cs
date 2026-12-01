namespace InfiniTranseon.Contracts.Runtime;

/// <summary>
/// Global-hotkey action ids as persisted in the hotkey settings (the App's action enum names)
/// and the <see cref="IEngineRuntime"/> command each one calls.
/// </summary>
public static class RuntimeHotkeyActions
{
    /// <summary>
    /// <see cref="IEngineRuntime.RequestManualOcrAsync"/>: one OCR pass on every region; the only
    /// trigger of on-hotkey regions.
    /// </summary>
    public const string ManualOcr = "ManualOcr";

    /// <summary><see cref="IEngineRuntime.DismissOnDemandAsync"/>: clears held on-hotkey results.</summary>
    public const string DismissTranslation = "DismissTranslation";

    /// <summary><see cref="IEngineRuntime.ToggleHistoryPanelAsync"/>: shows or hides the in-game history panel.</summary>
    public const string ToggleHistoryPanel = "ToggleHistoryPanel";

    /// <summary><see cref="IEngineRuntime.ReplaySpeechAsync"/>: reads the last spoken translation again.</summary>
    public const string ReplaySpeech = "ReplaySpeech";
}
