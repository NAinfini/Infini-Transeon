using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Runtime;

namespace InfiniTranseon.Core.Tests.Runtime;

public sealed class IncrementalTranslationRegionTests
{
    private readonly TranslationChannelDefinition _channel = new(new(Guid.NewGuid()), "test", [], [],
        new(false, false, false), new(true, false, false), new(Guid.NewGuid(), 0, "Primary"));

    [Fact]
    public void BatchesOnlyMissingLabelsAndKeepsMostRecentlyUsedCacheWithinCapacity()
    {
        var source = Source("Label 0");
        var region = new IncrementalTranslationRegion(source, true);
        for (int i = 0; i < IncrementalTranslationRegion.CacheCapacity; i++)
        {
            source = Source($"Label {i}");
            region.Update(source, false);
            Assert.True(region.Accept(source, Output(source)));
        }
        region.Update(Source("Label 0"), false); // Touch the oldest entry before eviction.
        source = Source("Extra");
        region.Update(source, false);
        region.Accept(source, Output(source));
        region.Update(Source("Label 0"), false);
        Assert.Null(region.CreateRequest(region.Latest, [_channel], DateTimeOffset.UtcNow));
        region.Update(Source("Label 1"), false);
        Assert.Equal("Label 1", region.CreateRequest(region.Latest, [_channel], DateTimeOffset.UtcNow)!.SourceText);

        source = Source(Enumerable.Range(0, 80).Select(i => $"New {i}").Append("Label 0").ToArray());
        region.Update(source, false);
        var request = region.CreateRequest(source, [_channel], DateTimeOffset.UtcNow)!;
        Assert.Equal(32, request.Lines.Count);
        Assert.DoesNotContain(request.Lines, line => line.Text == "Label 0");
    }

    [Fact]
    public void DisabledCacheForgetsOffscreenLabelsAndRefreshKeepsValidVisibleTranslation()
    {
        var source = Source("Menu");
        var region = new IncrementalTranslationRegion(source, false);
        region.Accept(source, Output(source));
        region.Update(source, true);
        Assert.Null(region.CreateRequest(source, [_channel], DateTimeOffset.UtcNow));
        region.ClearVisible();
        region.Update(source, false);
        Assert.NotNull(region.CreateRequest(source, [_channel], DateTimeOffset.UtcNow));
    }

    [Fact]
    public void SharedBackButtonDoesNotRetainObsoletePageButChangingCounterDoes()
    {
        var oldPage = Source("Audio", "Back");
        var region = new IncrementalTranslationRegion(Source("Graphics", "Back"), true);
        Assert.False(region.SharesSceneWith(oldPage));
        region.Update(Source("Menu", "Time 31"), false);
        Assert.True(region.SharesSceneWith(Source("Menu", "Time 10")));
    }

    private TranslationOutput Output(TextGeneration source)
    {
        var stage = new StageExecutionToken(new(source.SourceToken, _channel.Id, Guid.NewGuid(),
            _channel.DisplaySlot.SlotId), Guid.NewGuid(), 1, 1, 1);
        return new(_channel.Id, stage, _channel.DisplaySlot.SlotId, stage.StageId, 1, 1,
            TranslationStage.Initial, "译:" + source.SourceText, "test", TimeSpan.Zero, null, null,
            false, true, null, null, null);
    }

    private static TextGeneration Source(params string[] labels) => new(new(Guid.NewGuid()),
        new(Guid.NewGuid(), new(Guid.NewGuid()), CaptureAreaKey.RemainingArea, new(Guid.NewGuid()), 1, 1),
        new(Guid.NewGuid()), new(0, 0, 1, 1), string.Join('\n', labels),
        labels.Select(text => new TextLine(text, new(0, 0, .5, .1), .99)).ToArray(), DateTimeOffset.UtcNow, 1, 1);
}
