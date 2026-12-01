using InfiniTranseon.Contracts.Runtime;

namespace InfiniTranseon.App.Presentation;

public static class TranslationFlowPresenter
{
    public static string Format(IReadOnlyList<RuntimeTranslationProgress> regions, bool paused,
        bool overlayVisible, DateTimeOffset now, Func<string, string> text)
    {
        int translated = regions.Sum(region => region.TranslatedLines);
        int total = regions.Sum(region => region.TotalLines);
        string state;
        if (paused) state = text("TranslationFlowPaused");
        else if (regions.Any(region => region.Phase == TranslationFlowPhase.CoolingDown))
        {
            DateTimeOffset until = regions.Where(region => region.RetryAtUtc is not null)
                .Min(region => region.RetryAtUtc!.Value);
            int seconds = (int)Math.Max(0, Math.Ceiling((until - now).TotalSeconds));
            state = seconds > 0 ? string.Format(text("TranslationFlowCooldown"), seconds) : text("TranslationFlowResuming");
        }
        else if (regions.Any(region => region.Phase == TranslationFlowPhase.Translating)) state = text("TranslationFlowTranslating");
        else if (regions.Any(region => region.Phase == TranslationFlowPhase.Queued)) state = text("TranslationFlowQueued");
        else if (regions.Any(region => region.Phase == TranslationFlowPhase.Failed)) state = text("TranslationFlowFailed");
        else state = text(total > 0 ? "TranslationFlowReady" : "TranslationFlowScanning");
        string result = total > 0 ? string.Format(text("TranslationFlowCounts"), translated, total, state) : state;
        return overlayVisible ? result : result + " · " + text("TranslationFlowHidden");
    }
}
