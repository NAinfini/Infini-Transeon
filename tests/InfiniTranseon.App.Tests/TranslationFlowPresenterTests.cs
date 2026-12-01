using InfiniTranseon.App.Presentation;
using InfiniTranseon.App.State;
using InfiniTranseon.Contracts.Runtime;

namespace InfiniTranseon.App.Tests;

public sealed class TranslationFlowPresenterTests
{
    private static string Text(string key) => key switch
    {
        "TranslationFlowCounts" => "{0}/{1}: {2}",
        "TranslationFlowCooldown" => "cooldown {0}s",
        _ => key,
    };

    [Fact]
    public void CountdownUsesDeadlineAndNeverClaimsCompletionWhenServiceIsRecovering()
    {
        var now = DateTimeOffset.UtcNow;
        var progress = new RuntimeTranslationProgress(Guid.NewGuid(), new(Guid.NewGuid()), Guid.NewGuid(),
            TranslationFlowPhase.CoolingDown, 12, 18, now.AddSeconds(40));
        Assert.Equal("12/18: cooldown 40s", TranslationFlowPresenter.Format([progress], false, true, now, Text));
        Assert.Equal("12/18: cooldown 1s", TranslationFlowPresenter.Format([progress], false, true, now.AddSeconds(39.1), Text));
        Assert.Contains("TranslationFlowResuming", TranslationFlowPresenter.Format([progress], false, true, now.AddSeconds(41), Text));
        Assert.Contains("TranslationFlowPaused", TranslationFlowPresenter.Format([progress], true, true, now, Text));
        Assert.Contains("TranslationFlowHidden", TranslationFlowPresenter.Format([progress], false, false, now, Text));
        Assert.Contains("TranslationFlowFailed", TranslationFlowPresenter.Format([
            progress with { Phase = TranslationFlowPhase.Failed, RetryAtUtc = null }], false, true, now, Text));
    }

    [Fact]
    public void ProgressIsRetainedForLateSubscribersWithoutFloodingActivityHistory()
    {
        var hub = new RuntimeEventHub();
        var progress = new RuntimeTranslationProgress(Guid.NewGuid(), new(Guid.NewGuid()), Guid.NewGuid(),
            TranslationFlowPhase.Translating, 0, 18, null);
        for (int i = 0; i <= 18; i++)
            hub.PublishDiagnosticRaised(new("pipeline.translation.progress", "pipeline.translation.progress",
                RuntimeDiagnosticSeverity.Information, DateTimeOffset.UtcNow)
                { TranslationProgress = progress with { TranslatedLines = i } });
        Assert.Equal(18, Assert.Single(hub.TranslationProgress()).TranslatedLines);
        Assert.Empty(hub.Snapshot());
        hub.ClearTranslationProgress();
        Assert.Empty(hub.TranslationProgress());
    }
}
