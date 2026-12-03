using System.Runtime.CompilerServices;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Contracts.Translation;
using InfiniTranseon.Core.Ocr;
using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Runtime;
using InfiniTranseon.Core.Scheduling;
using InfiniTranseon.Core.Translation;

namespace InfiniTranseon.Core.Tests.Runtime;

public sealed class RuntimeTranslationPipelineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CooldownRecoversOnlyLatestScreenAndStopCancelsRecovery(bool stop)
    {
        var clock = new InfiniTranseon.Testing.Fakes.ManualClock();
        var provider = new RecoveringProvider();
        using var providers = new OnlineProviderService(new ProviderRegistry([
            new ProviderRegistration(ProviderDescriptor.Online("recover", ProviderKind.Translation), () => provider)]),
            new ProviderServiceLimits(), clock);
        var cooled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new RecordingOverlaySink();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)), sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) => ValueTask.CompletedTask, timeProvider: clock,
            progress: progress => { if (progress.Phase == TranslationFlowPhase.CoolingDown) cooled.TrySetResult(); });
        var target = Target("recover");
        pipeline.Register(target);
        var original = Result(target, "Old page");
        await pipeline.EnqueueAsync(original, TestContext.Current.CancellationToken);
        await cooled.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var token = original.ExecutionToken.Source;
        await pipeline.EnqueueAsync(original with
        {
            ExecutionToken = new OcrExecutionToken(new SourceGenerationToken(token.RuntimeEpoch, token.TargetInstanceId,
                token.Area, token.TextTrackId, 2, token.ProfileRevision), Guid.NewGuid(), 1, 1),
            Lines = [new("Current page", new NormalizedRect(0, 0, .5, .1), .99)],
        }, TestContext.Current.CancellationToken);
        for (int i = 0; i < 200 && clock.PendingTimers == 0; i++)
            await Task.Delay(5, TestContext.Current.CancellationToken);
        Assert.True(clock.PendingTimers > 0);
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Single(provider.Sources);
        if (stop) pipeline.Unregister(target.TargetInstanceId);
        clock.Advance(TimeSpan.FromSeconds(1));
        await pipeline.DrainAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        Assert.Equal(stop ? ["Old page"] : ["Old page", "Current page"], provider.Sources);
        if (!stop) Assert.Equal("译:Current page", sink.States.Last().Regions.Single().OrderedSlots.Single().Text);
        Assert.Equal(0, clock.PendingTimers);
    }

    private sealed class RecoveringProvider : ITranslationProvider
    {
        public List<string> Sources { get; } = [];
        public async IAsyncEnumerable<ProviderWireEvent> StreamAsync(TranslationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Sources.Add(request.SourceText);
            await Task.Yield();
            if (Sources.Count == 1) yield return new ProviderWireFailure("provider.http429", true);
            else
            {
                yield return new ProviderDelta(1, "译:" + request.SourceText);
                yield return new ProviderDone(1, ProviderUsage.None);
            }
        }
    }

    [Fact]
    public async Task ReturningToMenuReusesLabelsEvenAfterAnEmptyFrame()
    {
        var provider = new ControlledProvider();
        using var providers = new OnlineProviderService(new ProviderRegistry([
            new ProviderRegistration(ProviderDescriptor.Online("cache", ProviderKind.Translation), () => provider)]), new ProviderServiceLimits());
        var sink = new RecordingOverlaySink();
        await using var pipeline = new RuntimeTranslationPipeline(new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            sink, new OcrTextGenerationGate(new TextStabilizerOptions(1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) => ValueTask.CompletedTask);
        var target = Target("cache");
        pipeline.Register(target);
        var original = Result(target, "Menu");
        long sequence = 0;
        async Task Observe(string text)
        {
            var token = original.ExecutionToken.Source;
            await pipeline.EnqueueAsync(original with
            {
                ExecutionToken = new OcrExecutionToken(new SourceGenerationToken(token.RuntimeEpoch, token.TargetInstanceId,
                    token.Area, token.TextTrackId, ++sequence, token.ProfileRevision), Guid.NewGuid(), 1, 1),
                Lines = text.Length == 0 ? [] : [new(text, new NormalizedRect(0, 0, .5, .1), .99)],
            }, TestContext.Current.CancellationToken);
        }
        await Observe("Menu");
        (await provider.NextAsync()).Reply.SetResult("菜单");
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        await Observe("Other page");
        (await provider.NextAsync()).Reply.SetResult("其他页面");
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        await Observe("");
        await Observe("Menu");
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, provider.Started);
        Assert.Equal("菜单", sink.States.Last().Regions.Single().OrderedSlots.Single().Text);
    }

    [Fact]
    public async Task IncompleteBatchDoesNotResubmitFailedVisibleLabelsWhenNewTextArrives()
    {
        var provider = new ControlledProvider();
        using var providers = new OnlineProviderService(new ProviderRegistry([
            new ProviderRegistration(new ProviderDescriptor("controlled", ProviderKind.LargeLanguageModel,
                false, true, true, false), () => provider)]), new ProviderServiceLimits());
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)), new RecordingOverlaySink(),
            new OcrTextGenerationGate(new TextStabilizerOptions(1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) => ValueTask.CompletedTask);
        var target = Target("controlled");
        pipeline.Register(target);
        var original = Result(target, "Start");
        await pipeline.EnqueueAsync(original, TestContext.Current.CancellationToken);
        (await provider.NextAsync()).Reply.SetResult("invalid batch");
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        var source = original.ExecutionToken.Source;
        var changed = original with
        {
            ExecutionToken = new OcrExecutionToken(new SourceGenerationToken(source.RuntimeEpoch,
                source.TargetInstanceId, source.Area, source.TextTrackId, 2, source.ProfileRevision), Guid.NewGuid(), 1, 1),
            Lines = [new("Start", new NormalizedRect(0, 0, .5, .1), .99),
                new("Quit", new NormalizedRect(0, .5, .5, .1), .99)],
        };
        await pipeline.EnqueueAsync(changed, TestContext.Current.CancellationToken);
        var second = await provider.NextAsync();
        Assert.Equal("Quit", second.Source);
        second.Reply.SetResult("{\"translations\":[{\"id\":0,\"text\":\"退出\"}]}");
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        await pipeline.EnqueueAsync(changed with
        {
            ExecutionToken = new OcrExecutionToken(changed.ExecutionToken.Source, Guid.NewGuid(), 1, 1, true),
        }, TestContext.Current.CancellationToken);
        var manual = await provider.NextAsync();
        Assert.Equal("Start", manual.Source);
        manual.Reply.SetResult("{\"translations\":[{\"id\":0,\"text\":\"开始\"}]}");
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, provider.Started);
    }

    [Theory]
    [InlineData("{\"translations\":[{\"id\":1,\"text\":\"退出\\n游戏\"},{\"id\":0,\"text\":\"开始\"}]}", "开始\n退出 游戏", null)]
    [InlineData("{\"translations\":[{\"id\":1,\"text\":\"退出\"}]}", "退出", "provider.translation.incompleteBatch")]
    [InlineData("{\"translations\":[{\"id\":0,\"text\":\"错误\"},{\"id\":0,\"text\":\"重复\"},{\"id\":1,\"text\":\"退出\"},{\"id\":99,\"text\":\"无关\"}]}", "退出", "provider.translation.incompleteBatch")]
    [InlineData("unstructured text", "", "provider.translation.invalidBatch")]
    [InlineData("{\"translations\":[{\"id\":1,\"text\":\"退出\"},{\"id\":0,\"text\":\"未完", "退出", "provider.openai.finish.length", true)]
    public async Task IdentifiedBatchPlacesReorderedItemsAndKeepsValidItemsWhenOthersAreMissing(
        string response, string expected, string? error, bool truncated = false)
    {
        var provider = new ControlledProvider(truncated ? error : null);
        using var providers = new OnlineProviderService(new ProviderRegistry(
        [new ProviderRegistration(new ProviderDescriptor("controlled", ProviderKind.LargeLanguageModel,
            false, true, true, false), () => provider)]), new ProviderServiceLimits());
        var sink = new RecordingOverlaySink();
        var failures = new List<RuntimePipelineFailure>();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)), sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (failure, _) => { failures.Add(failure); return ValueTask.CompletedTask; });
        RuntimeTranslationTarget target = Target("controlled");
        pipeline.Register(target);
        await pipeline.EnqueueAsync(Result(target, "Start") with
        {
            Lines = [new("Start", new NormalizedRect(0, 0, .5, .1), .99),
                new("Quit", new NormalizedRect(0, .5, .5, .1), .99)],
        }, TestContext.Current.CancellationToken);
        var request = await provider.NextAsync();
        Assert.True(provider.LastRequest!.ReturnLineIds);
        request.Reply.SetResult(response);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        var slot = sink.States.Last().Regions.Single().OrderedSlots.Single();
        Assert.Equal(expected, slot.Text);
        if (expected.StartsWith("退出", StringComparison.Ordinal))
            Assert.Equal(new OverlayPixelRect(192, 863, 768, 23), Assert.Single(slot.Lines).Bounds);
        if (error is null) Assert.Empty(failures);
        else Assert.Equal(error, Assert.Single(failures).ErrorCode);
        Assert.DoesNotContain(sink.States.SelectMany(state => state.Regions)
            .SelectMany(region => region.OrderedSlots), item => item.Text.Contains("translations", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingCounterKeepsBatchAliveCoalescesLatestAndReusesMovedLabels(bool automatic)
    {
        var provider = new ControlledProvider();
        using var providers = new OnlineProviderService(new ProviderRegistry(
        [new ProviderRegistration(new ProviderDescriptor("controlled", ProviderKind.Translation,
            false, true, true, false), () => provider)]), new ProviderServiceLimits());
        var sink = new RecordingOverlaySink();
        var failures = new List<RuntimePipelineFailure>();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)), sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (failure, _) => { failures.Add(failure); return ValueTask.CompletedTask; });
        RuntimeTranslationTarget target = automatic ? RemainingTarget("controlled") : Target("controlled");
        pipeline.Register(target);
        OcrResultSnapshot original = Result(target, "Menu");
        SourceGenerationToken token = original.ExecutionToken.Source;
        long sequence = 0;
        async Task Observe(string counter, double y = 0.1, string label = "Menu")
        {
            var source = new SourceGenerationToken(token.RuntimeEpoch, token.TargetInstanceId,
                automatic ? CaptureAreaKey.RemainingArea : token.Area, token.TextTrackId,
                ++sequence, token.ProfileRevision);
            await pipeline.EnqueueAsync(original with
            {
                ExecutionToken = new OcrExecutionToken(source, Guid.NewGuid(), 1, 1),
                Lines = [new(label, new NormalizedRect(0.8, y, 0.1, 0.04), 0.99),
                    new(counter, new NormalizedRect(0.8, y + 0.1, 0.1, 0.04), 0.99)],
            }, TestContext.Current.CancellationToken);
        }

        await Observe("Time 10");
        var first = await provider.NextAsync();
        Assert.Equal("Menu\nTime 10", first.Source);
        for (int i = 11; i <= 30; i++) await Observe($"Time {i}");
        Assert.Equal(0, provider.Cancelled);
        Assert.Equal(1, provider.Started);
        first.Reply.SetResult("菜单\n时间10");
        var second = await provider.NextAsync();
        Assert.Equal("Time 30", second.Source);
        Assert.Equal("菜单", sink.States.Last().Regions.Single().OrderedSlots.Single().Text);
        Assert.DoesNotContain("时间10", sink.States.Last().Regions.Single().OrderedSlots.Single().Text);
        second.Reply.SetResult("时间30");
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        Assert.Equal("菜单\n时间30", sink.States.Last().Regions.Single().OrderedSlots.Single().Text);

        var beforeMove = sink.States.Last().Regions.Single().OrderedSlots.Single().Lines[0].Bounds;
        await Observe("Time 30", y: 0.2);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, provider.Started);
        Assert.True(sink.States.Last().Regions.Single().OrderedSlots.Single().Lines[0].Bounds.Y > beforeMove.Y);

        await Observe("Time 31");
        var obsolete = await provider.NextAsync();
        await Observe("Quit", label: "New scene");
        var replacement = await provider.NextAsync();
        Assert.Equal("New scene\nQuit", replacement.Source);
        Assert.Empty(sink.States.Last().Regions.Single().OrderedSlots.Single().Lines);
        replacement.Reply.SetResult("新场景\n退出");
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        Assert.Equal("新场景\n退出", sink.States.Last().Regions.Single().OrderedSlots.Single().Text);
        Assert.Equal(1, provider.Cancelled);
        Assert.Empty(failures);
    }

    private sealed class ControlledProvider(string? terminalError = null) : ITranslationProvider
    {
        private readonly System.Threading.Channels.Channel<(string Source, TaskCompletionSource<string> Reply)> _requests =
            System.Threading.Channels.Channel.CreateUnbounded<(string, TaskCompletionSource<string>)>();
        public int Started;
        public int Cancelled;
        public TranslationRequest? LastRequest;
        public async Task<(string Source, TaskCompletionSource<string> Reply)> NextAsync() =>
            await _requests.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        public async IAsyncEnumerable<ProviderWireEvent> StreamAsync(TranslationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            LastRequest = request;
            Interlocked.Increment(ref Started);
            await _requests.Writer.WriteAsync((request.SourceText, reply), cancellationToken);
            string text;
            try { text = await reply.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { Interlocked.Increment(ref Cancelled); throw; }
            yield return new ProviderDelta(1, text);
            if (terminalError is not null) yield return new ProviderWireFailure(terminalError, false);
            else yield return new ProviderDone(1, ProviderUsage.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateLabelsShareTranslationAndMalformedBatchNeverCoversUnrelatedLines(bool duplicate)
    {
        var provider = new ControlledProvider();
        using var providers = new OnlineProviderService(new ProviderRegistry(
        [new ProviderRegistration(new ProviderDescriptor("controlled", ProviderKind.Translation,
            false, true, true, false), () => provider)]), new ProviderServiceLimits());
        var sink = new RecordingOverlaySink();
        var failures = new List<RuntimePipelineFailure>();
        var activity = new List<string>();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)), sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (failure, _) => { failures.Add(failure); return ValueTask.CompletedTask; }, activity: activity.Add);
        RuntimeTranslationTarget target = Target("controlled");
        pipeline.Register(target);
        await pipeline.EnqueueAsync(Result(target, "Menu") with
        {
            Lines = [new("Menu", new NormalizedRect(0, 0, .5, .1), .99),
                new(duplicate ? "Menu" : "Quit", new NormalizedRect(0, .5, .5, .1), .99)],
        }, TestContext.Current.CancellationToken);
        var request = await provider.NextAsync();
        Assert.Equal(duplicate ? "Menu" : "Menu\nQuit", request.Source);
        request.Reply.SetResult("菜单");
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        var lines = sink.States.Last().Regions.Single().OrderedSlots.Single().Lines;
        if (duplicate)
        {
            Assert.Equal(2, lines.Count);
            Assert.All(lines, line => Assert.Equal("菜单", line.Text));
            Assert.NotEqual(lines[0].Bounds, lines[1].Bounds);
            Assert.Empty(failures);
        }
        else
        {
            Assert.Empty(lines);
            Assert.Equal("pipeline.translation.lineCountMismatch", Assert.Single(failures).ErrorCode);
            Assert.DoesNotContain("pipeline.translation.completed", activity);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsProgressAndProviderFailureWithoutClaimingSuccess(bool fail)
    {
        const string providerId = "test.provider";
        using var providers = new OnlineProviderService(new ProviderRegistry(
        [
            new ProviderRegistration(new ProviderDescriptor(providerId, ProviderKind.Translation,
                false, true, true, false), () => fail ? new RateLimitedProvider() : new PrefixProvider("译:")),
        ]), new ProviderServiceLimits());
        var failures = new List<RuntimePipelineFailure>();
        var activity = new List<string>();
        var cooled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)), new RecordingOverlaySink(),
            new OcrTextGenerationGate(new TextStabilizerOptions(1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (failure, _) => { failures.Add(failure); return ValueTask.CompletedTask; }, activity: activity.Add,
            progress: state => { if (state.Phase == TranslationFlowPhase.CoolingDown) cooled.TrySetResult(); });
        RuntimeTranslationTarget target = Target(providerId);
        pipeline.Register(target);
        await pipeline.EnqueueAsync(Result(target, "Menu"), TestContext.Current.CancellationToken);
        if (fail)
        {
            await cooled.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            pipeline.Unregister(target.TargetInstanceId);
        }
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        Assert.Equal("pipeline.translation.started", activity[0]);
        if (fail)
        {
            Assert.Single(activity);
            Assert.Equal("provider.http429", Assert.Single(failures).ErrorCode);
        }
        else
        {
            Assert.Empty(failures);
            Assert.Equal(["pipeline.translation.started", "pipeline.translation.completed"], activity);
        }
    }

    private sealed class RateLimitedProvider : ITranslationProvider
    {
        public async IAsyncEnumerable<ProviderWireEvent> StreamAsync(TranslationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return new ProviderWireFailure("provider.http429", false);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleMissedFrameDoesNotClearOrRetranslateVisibleText(bool automatic)
    {
        const string providerId = "test.provider";
        using var providers = new OnlineProviderService(new ProviderRegistry(
        [
            new ProviderRegistration(new ProviderDescriptor(providerId, ProviderKind.Translation,
                false, true, true, false), () => new PrefixProvider("译:")),
        ]), new ProviderServiceLimits());
        var sink = new RecordingOverlaySink();
        var records = new RecordingTranslationRecordSink();
        var failures = new List<RuntimePipelineFailure>();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)), sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(2, TimeSpan.Zero, TimeSpan.FromSeconds(2))),
            (failure, _) => { failures.Add(failure); return ValueTask.CompletedTask; }, records);
        RuntimeTranslationTarget target = automatic ? RemainingTarget(providerId) : Target(providerId);
        pipeline.Register(target);
        OcrResultSnapshot result = Result(target, "menu");
        SourceGenerationToken original = result.ExecutionToken.Source;
        long generation = 0;
        TextLine[] lines = automatic
            ? [new("menu", new NormalizedRect(0.8, 0.1, 0.1, 0.05), 0.9),
               new("quest", new NormalizedRect(0.55, 0.2, 0.2, 0.05), 0.9)]
            : result.Lines.ToArray();
        async Task Observe(bool empty)
        {
            var source = new SourceGenerationToken(original.RuntimeEpoch, original.TargetInstanceId,
                automatic ? CaptureAreaKey.RemainingArea : original.Area, original.TextTrackId,
                ++generation, original.ProfileRevision);
            await pipeline.EnqueueAsync(result with
            {
                ExecutionToken = new OcrExecutionToken(source, Guid.NewGuid(), 1, 1),
                Lines = empty ? [] : lines,
            }, TestContext.Current.CancellationToken);
            await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        }

        await Observe(false);
        await Observe(false);
        int count = sink.States.Count;
        Assert.Single(records.Items);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var failedSource = new SourceGenerationToken(original.RuntimeEpoch, original.TargetInstanceId,
                automatic ? CaptureAreaKey.RemainingArea : original.Area, original.TextTrackId,
                ++generation, original.ProfileRevision);
            await pipeline.EnqueueAsync(result with
            {
                ExecutionToken = new OcrExecutionToken(failedSource, Guid.NewGuid(), 1, 1),
                Lines = [],
                TerminalErrorCode = "ocr.windows.runtimeFailed",
            }, TestContext.Current.CancellationToken);
        }
        Assert.Equal(2, failures.Count);
        Assert.All(failures, failure => Assert.Equal("ocr.windows.runtimeFailed", failure.ErrorCode));
        Assert.Equal(count, sink.States.Count);
        await Observe(true);
        Assert.Equal(count, sink.States.Count);
        await Observe(false);
        await Observe(false);
        Assert.Equal(count, sink.States.Count);
        Assert.Single(records.Items);
        await Observe(true);
        Assert.Equal(count, sink.States.Count);
        await Observe(true);
        Assert.Empty(sink.States.Last().Regions);
        RuntimeVisibleReplayResult replay = await pipeline.ReplayVisibleAsync(
            [target.TargetInstanceId], TestContext.Current.CancellationToken);
        Assert.Equal(0, replay.ReplayedTargetCount);
        await Observe(false);
        await Observe(false);
        Assert.Equal(lines.Length, Assert.Single(sink.States.Last().Regions).OrderedSlots.Single().Lines.Count);
        Assert.Single(records.Items);
    }

    [Fact]
    public async Task DisposeDoesNotHideAPipelineFailureWhenFailureReportingAlsoFails()
    {
        const string providerId = "test.provider";
        using var providers = new OnlineProviderService(
            new ProviderRegistry(
            [
                new ProviderRegistration(
                    new ProviderDescriptor(providerId, ProviderKind.Translation, false,
                        false, false, false),
                    () => new PrefixProvider("译:")),
            ]),
            new ProviderServiceLimits());
        var reportAttempted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            new ThrowingOverlaySink(),
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) =>
            {
                reportAttempted.TrySetResult();
                return ValueTask.FromException(
                    new InvalidOperationException("failure reporter unavailable"));
            });
        RuntimeTranslationTarget registration = Target(providerId);
        pipeline.Register(registration);
        await pipeline.EnqueueAsync(
            Result(registration, "text"), TestContext.Current.CancellationToken);
        await reportAttempted.Task.WaitAsync(
            TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        AggregateException failure = await Assert.ThrowsAsync<AggregateException>(
            () => pipeline.DisposeAsync().AsTask());

        Assert.Contains(failure.Flatten().InnerExceptions, exception =>
            exception.Message == "failure reporter unavailable");
    }

    [Fact]
    public async Task RejectedOverlayWritesAreReportedOnceWhileRunningAndNotHeldUntilStop()
    {
        const string providerId = "test.provider";
        using var providers = new OnlineProviderService(
            new ProviderRegistry(
            [
                new ProviderRegistration(
                    new ProviderDescriptor(providerId, ProviderKind.Translation, false,
                        false, false, false),
                    () => new PrefixProvider("译:")),
            ]),
            new ProviderServiceLimits());
        var reported = new List<string>();
        var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            new ThrowingOverlaySink(),
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (failure, _) =>
            {
                lock (reported) reported.Add(failure.ErrorCode);
                return ValueTask.CompletedTask;
            });
        RuntimeTranslationTarget registration = Target(providerId);
        pipeline.Register(registration);
        foreach (string text in new[] { "one", "two", "three" })
        {
            await pipeline.EnqueueAsync(
                Result(registration, text), TestContext.Current.CancellationToken);
            await pipeline.DrainAsync(TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }

        lock (reported)
            Assert.Single(reported, code => code == "pipeline.overlayUpdateFailed");
        await pipeline.DisposeAsync();
    }

    [Fact]
    public async Task StableOcrFlowsThroughTranslationIntoFixedOverlaySlot()
    {
        const string providerId = "test.provider";
        using var providers = new OnlineProviderService(
            new ProviderRegistry(
            [
                new ProviderRegistration(
                    new ProviderDescriptor(
                        providerId,
                        ProviderKind.Translation,
                        RequiresNetwork: false,
                        SupportsStreaming: true,
                        SupportsContext: true,
                        SupportsGlossary: false),
                    () => new PrefixProvider("译:")),
            ]),
            new ProviderServiceLimits());
        var orchestrator = new TranslationOrchestrator(new TranslationChannelRunner(providers));
        var sink = new RecordingOverlaySink();
        var records = new RecordingTranslationRecordSink();
        var failures = new List<RuntimePipelineFailure>();
        await using var pipeline = new RuntimeTranslationPipeline(
            orchestrator,
            sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (failure, _) =>
            {
                lock (failures) failures.Add(failure);
                return ValueTask.CompletedTask;
            },
            records);
        RuntimeTranslationTarget registration = Target(providerId);
        pipeline.Register(registration);
        OcrResultSnapshot observed = Result(registration, "攻撃:100");

        await pipeline.EnqueueAsync(
            observed,
            TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);

        Assert.Empty(failures);
        Assert.True(sink.States.Count >= 2);
        OverlaySlotSnapshot initial = Assert.Single(sink.States.First().Regions.Single().OrderedSlots);
        OverlaySlotSnapshot final = Assert.Single(sink.States.Last().Regions.Single().OrderedSlots);
        Assert.Equal(OverlaySlotState.Waiting, initial.State);
        Assert.Equal(OverlaySlotState.Success, final.State);
        Assert.Equal("译:攻撃:100", final.Text);
        Assert.True(sink.States.Last().OverlayRevision > sink.States.First().OverlayRevision);
        Assert.Single(records.Items);
        Assert.Equal("攻撃:100", records.Items[0].Source.SourceText);
        Assert.Equal(
            ProfileOverlaySnapshotFactory.ToPixels(records.Items[0].Source.SourceBounds,
                registration.TargetPixelWidth, registration.TargetPixelHeight),
            sink.States.Last().Regions.Single().Bounds);
        Assert.Equal("Dialogue", records.Items[0].RegionName);
        Assert.Contains(records.Items[0].Outputs, item =>
            item.StreamCompleted && item.Text == "译:攻撃:100");

        // The captured frame shrinks (window resized, DPI or monitor changed) while the text only
        // scales with it; the next observation re-places the overlay at the new pixel size.
        int width = registration.TargetPixelWidth / 2, height = registration.TargetPixelHeight / 2;
        pipeline.UpdateTargetSize(registration.TargetInstanceId, width, height);
        SourceGenerationToken first = observed.ExecutionToken.Source;
        await pipeline.EnqueueAsync(observed with
        {
            ExecutionToken = new OcrExecutionToken(new SourceGenerationToken(first.RuntimeEpoch,
                first.TargetInstanceId, first.Area, first.TextTrackId, 2, first.ProfileRevision), Guid.NewGuid(), 1, 1),
        }, TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        Assert.Empty(failures);
        Assert.Equal(
            ProfileOverlaySnapshotFactory.ToPixels(records.Items[0].Source.SourceBounds, width, height),
            sink.States.Last().Regions.Single().Bounds);
    }

    [Fact]
    public async Task ProductionStabilizationTranslatesBeforeSlowNativeConfirmationAndDeduplicatesIt()
    {
        const string providerId = "test.provider";
        using var providers = new OnlineProviderService(
            new ProviderRegistry(
            [
                new ProviderRegistration(
                    new ProviderDescriptor(providerId, ProviderKind.Translation, false,
                        true, true, false),
                    () => new PrefixProvider("译:")),
            ]),
            new ProviderServiceLimits());
        var sink = new RecordingOverlaySink();
        var records = new RecordingTranslationRecordSink();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero));
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(
                StableFrameCount: 2,
                MinimumDelay: TimeSpan.FromMilliseconds(150),
                MaximumWait: TimeSpan.FromSeconds(2))),
            (_, _) => ValueTask.CompletedTask,
            records,
            clock);
        RuntimeTranslationTarget registration = Target(providerId);
        pipeline.Register(registration);
        OcrResultSnapshot first = RuntimeOcrResultPayloadCodec.Decode(
            RuntimeOcrResultPayloadCodec.Encode(Result(registration, "静かな夜だ")));

        await pipeline.EnqueueAsync(first, TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);

        Assert.Single(records.Items);
        clock.Advance(TimeSpan.FromSeconds(4));
        SourceGenerationToken source = first.ExecutionToken.Source;
        var confirmationSource = new SourceGenerationToken(
            source.RuntimeEpoch,
            source.TargetInstanceId,
            source.Area,
            source.TextTrackId,
            source.SourceGeneration + 1,
            source.ProfileRevision);

        OcrResultSnapshot confirmation = RuntimeOcrResultPayloadCodec.Decode(
            RuntimeOcrResultPayloadCodec.Encode(first with
            {
                ExecutionToken = new OcrExecutionToken(
                    confirmationSource, Guid.NewGuid(), 1, 1),
            }));
        await pipeline.EnqueueAsync(
            confirmation, TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);

        Assert.Single(records.Items);
        OverlaySlotSnapshot translated = Assert.Single(
            sink.States.Last().Regions.Single().OrderedSlots);
        Assert.Equal(OverlaySlotState.Success, translated.State);
        Assert.Equal("译:静かな夜だ", translated.Text);
    }

    [Fact]
    public async Task OnHotkeyRegionHoldsItsManualResultUntilDismissedBesideTheHistoryPanel()
    {
        const string providerId = "test.provider";
        using var providers = new OnlineProviderService(
            new ProviderRegistry(
            [
                new ProviderRegistration(
                    new ProviderDescriptor(providerId, ProviderKind.Translation, false,
                        true, true, false),
                    () => new PrefixProvider("译:")),
            ]),
            new ProviderServiceLimits());
        var sink = new RecordingOverlaySink();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) => ValueTask.CompletedTask);
        RuntimeTranslationTarget continuous = Target(providerId);
        ProfileTarget onHotkeyTarget = continuous.ProfileTarget with
        {
            Regions = [continuous.ProfileTarget.Regions[0] with { TriggerMode = RegionTriggerMode.OnHotkey }],
        };
        var registration = new RuntimeTranslationTarget(
            continuous.RuntimeEpoch, continuous.TargetInstanceId, continuous.CaptureTargetId,
            continuous.ProfileRevision, continuous.Profile with { Targets = [onHotkeyTarget] },
            onHotkeyTarget, continuous.TargetPixelWidth, continuous.TargetPixelHeight,
            continuous.RunOptions);
        pipeline.Register(registration);
        OcrResultSnapshot automatic = Result(registration, "一度だけ");
        OcrExecutionToken token = automatic.ExecutionToken;

        await pipeline.EnqueueAsync(automatic with
        {
            ExecutionToken = new OcrExecutionToken(token.Source, token.OcrRunId, 1, 1, isManual: true),
        }, TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        Assert.Single(sink.States.Last().Regions);

        // The history panel lists the session's pairs as one more overlay region.
        Assert.True(await pipeline.ToggleHistoryPanelAsync(TestContext.Current.CancellationToken));
        OverlayRegionSnapshot panel = Assert.Single(sink.States.Last().Regions,
            region => region.RegionId == OverlayHistoryPanel.RegionId);
        Assert.Equal("一度だけ\n译:一度だけ", Assert.Single(panel.OrderedSlots).Text);

        Assert.Equal(1, await pipeline.DismissOnDemandAsync(TestContext.Current.CancellationToken));
        Assert.Equal(OverlayHistoryPanel.RegionId, Assert.Single(sink.States.Last().Regions).RegionId);
        Assert.Equal(0, await pipeline.DismissOnDemandAsync(TestContext.Current.CancellationToken));
        Assert.False(await pipeline.ToggleHistoryPanelAsync(TestContext.Current.CancellationToken));
        Assert.Empty(sink.States.Last().Regions);
    }

    [Fact]
    public async Task EmptyOcrClearsTheOverlayAndTheSameTextCanAppearAgain()
    {
        const string providerId = "test.provider";
        using var providers = new OnlineProviderService(
            new ProviderRegistry(
            [
                new ProviderRegistration(
                    new ProviderDescriptor(providerId, ProviderKind.Translation, false,
                        true, true, false),
                    () => new PrefixProvider("译:")),
            ]),
            new ProviderServiceLimits());
        var sink = new RecordingOverlaySink();
        var records = new RecordingTranslationRecordSink();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) => ValueTask.CompletedTask,
            records);
        RuntimeTranslationTarget registration = Target(providerId);
        pipeline.Register(registration);
        OcrResultSnapshot appeared = Result(registration, "同じ文");
        SourceGenerationToken source = appeared.ExecutionToken.Source;

        await pipeline.EnqueueAsync(appeared, TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        var disappearedSource = WithGeneration(source, 2);
        await pipeline.EnqueueAsync(
            appeared with
            {
                ExecutionToken = new OcrExecutionToken(
                    disappearedSource, Guid.NewGuid(), 1, 1),
                Lines = Array.Empty<TextLine>(),
            },
            TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);

        Assert.Empty(sink.States.Last().Regions);
        RuntimeVisibleReplayResult replay = await pipeline.ReplayVisibleAsync(
            [registration.TargetInstanceId], TestContext.Current.CancellationToken);
        Assert.Equal(0, replay.ReplayedTargetCount);
        Assert.Equal(1, replay.WaitingTargetCount);

        var returnedSource = WithGeneration(source, 3);
        await pipeline.EnqueueAsync(
            appeared with
            {
                ExecutionToken = new OcrExecutionToken(
                    returnedSource, Guid.NewGuid(), 1, 1),
            },
            TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);

        Assert.Single(sink.States.Last().Regions);
        Assert.Single(records.Items);

        static SourceGenerationToken WithGeneration(
            SourceGenerationToken value,
            long generation) => new(
                value.RuntimeEpoch,
                value.TargetInstanceId,
                value.Area,
                value.TextTrackId,
                generation,
                value.ProfileRevision);
    }

    [Fact]
    public async Task UnknownTargetIsReportedWithoutStartingProviderWork()
    {
        using var providers = new OnlineProviderService(
            new ProviderRegistry([]),
            new ProviderServiceLimits());
        var failures = new List<RuntimePipelineFailure>();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            new RecordingOverlaySink(),
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (failure, _) =>
            {
                failures.Add(failure);
                return ValueTask.CompletedTask;
            });
        RuntimeTranslationTarget registration = Target("missing");

        await pipeline.EnqueueAsync(
            Result(registration, "text"),
            TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);

        RuntimePipelineFailure failure = Assert.Single(failures);
        Assert.Equal("pipeline.targetNotRegistered", failure.ErrorCode);
    }

    [Fact]
    public async Task RemainingAreaUsesDetectedBoundsAndExcludesUserRegions()
    {
        const string providerId = "test.provider";
        using var providers = new OnlineProviderService(
            new ProviderRegistry(
            [
                new ProviderRegistration(
                    new ProviderDescriptor(providerId, ProviderKind.Translation, false,
                        true, true, false),
                    () => new PrefixProvider("译:")),
            ]),
            new ProviderServiceLimits());
        var sink = new RecordingOverlaySink();
        var records = new RecordingTranslationRecordSink();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) => ValueTask.CompletedTask,
            records);
        RuntimeTranslationTarget registration = RemainingTarget(providerId);
        pipeline.Register(registration);

        var source = new SourceGenerationToken(
            registration.RuntimeEpoch,
            registration.TargetInstanceId,
            CaptureAreaKey.RemainingArea,
            new TextTrackId(Guid.NewGuid()),
            1,
            registration.ProfileRevision);
        await pipeline.EnqueueAsync(
            new OcrResultSnapshot(
                new OcrExecutionToken(source, Guid.NewGuid(), 1, 1),
                [
                    new TextLine("duplicate", new NormalizedRect(0.2, 0.75, 0.2, 0.05), 0.9),
                    new TextLine("menu", new NormalizedRect(0.8, 0.1, 0.1, 0.05), 0.9),
                    new TextLine("quest", new NormalizedRect(0.55, 0.2, 0.2, 0.05), 0.9),
                ],
                "test.ocr", "1", true, null),
            TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);

        Assert.Equal("menu\nquest", Assert.Single(records.Items).Source.SourceText);
        OverlayRegionSnapshot overlay = Assert.Single(sink.States.Last().Regions);
        Assert.Equal(source.TextTrackId.Value, overlay.RegionId);
        Assert.Equal(new OverlayPixelRect(1536, 108, 192, 54),
            overlay.OrderedSlots.Single().Lines[0].Bounds);
    }

    [Fact]
    public async Task RemainingAreaRemovesAutomaticTracksThatDisappear()
    {
        const string providerId = "test.provider";
        using var providers = new OnlineProviderService(
            new ProviderRegistry(
            [
                new ProviderRegistration(
                    new ProviderDescriptor(providerId, ProviderKind.Translation, false,
                        true, true, false),
                    () => new PrefixProvider("译:")),
            ]),
            new ProviderServiceLimits());
        var sink = new RecordingOverlaySink();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            sink,
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) => ValueTask.CompletedTask);
        RuntimeTranslationTarget registration = RemainingTarget(providerId);
        pipeline.Register(registration);
        var source = new SourceGenerationToken(
            registration.RuntimeEpoch,
            registration.TargetInstanceId,
            CaptureAreaKey.RemainingArea,
            new TextTrackId(Guid.NewGuid()),
            1,
            registration.ProfileRevision);
        var first = new OcrResultSnapshot(
            new OcrExecutionToken(source, Guid.NewGuid(), 1, 1),
            [
                new TextLine("menu", new NormalizedRect(0.8, 0.1, 0.1, 0.05), 0.9),
                new TextLine("quest", new NormalizedRect(0.55, 0.2, 0.2, 0.05), 0.9),
            ],
            "test.ocr", "1", true, null);

        await pipeline.EnqueueAsync(first, TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, Assert.Single(sink.States.Last().Regions).OrderedSlots.Single().Lines.Count);
        Guid menuRegionId = Assert.Single(sink.States.Last().Regions).RegionId;

        var secondSource = new SourceGenerationToken(
            source.RuntimeEpoch,
            source.TargetInstanceId,
            source.Area,
            source.TextTrackId,
            2,
            source.ProfileRevision);
        await pipeline.EnqueueAsync(
            first with
            {
                ExecutionToken = new OcrExecutionToken(
                    secondSource, Guid.NewGuid(), 1, 1),
                Lines = Array.AsReadOnly(
                ([new TextLine("menu", new NormalizedRect(0.8, 0.1, 0.1, 0.05), 0.9)])),
            },
            TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);

        OverlayRegionSnapshot remaining = Assert.Single(sink.States.Last().Regions);
        Assert.Equal(menuRegionId, remaining.RegionId);
        Assert.Equal("译:menu", Assert.Single(remaining.OrderedSlots).Text);
    }

    [Fact]
    public async Task ActivePerformancePolicyPausesOnlyOptionalRefinement()
    {
        const string providerId = "test.provider";
        int calls = 0;
        using var providers = new OnlineProviderService(
            new ProviderRegistry(
            [
                new ProviderRegistration(
                    new ProviderDescriptor(providerId, ProviderKind.LargeLanguageModel, false,
                        true, true, false),
                    () => new CountingProvider(() => calls++)),
            ]),
            new ProviderServiceLimits());
        RuntimeTranslationTarget original = Target(providerId);
        ProfileRegion originalRegion = Assert.Single(original.ProfileTarget.Regions);
        ProfileTranslationChannel originalChannel = Assert.Single(
            originalRegion.TranslationChannels);
        ProfileRegion region = originalRegion with
        {
            TranslationChannels =
            [
                originalChannel with
                {
                    RefinementSteps =
                    [
                        new ProfileRefinementStep
                        {
                            ProviderId = providerId,
                            PromptTemplateId = "polish",
                        },
                    ],
                },
            ],
        };
        ProfileTarget profileTarget = original.ProfileTarget with { Regions = [region] };
        ProfileDocument profile = original.Profile with { Targets = [profileTarget] };
        var registration = new RuntimeTranslationTarget(
            original.RuntimeEpoch, original.TargetInstanceId, original.CaptureTargetId,
            original.ProfileRevision, profile, profileTarget,
            original.TargetPixelWidth, original.TargetPixelHeight, original.RunOptions);
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            new RecordingOverlaySink(),
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) => ValueTask.CompletedTask,
            degradationPolicy: new PausedRefinementPolicy(region.RegionId));
        pipeline.Register(registration);

        await pipeline.EnqueueAsync(
            Result(registration, "text"), TestContext.Current.CancellationToken);
        await pipeline.DrainAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RecentSessionDataClearsOnlyAfterLastTargetForProfileStops()
    {
        using var providers = new OnlineProviderService(
            new ProviderRegistry([]), new ProviderServiceLimits());
        var records = new RecordingTranslationRecordSink();
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            new RecordingOverlaySink(),
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) => ValueTask.CompletedTask,
            records);
        RuntimeTranslationTarget first = Target("unused");
        var second = new RuntimeTranslationTarget(
            first.RuntimeEpoch,
            new TargetInstanceId(Guid.NewGuid()),
            first.CaptureTargetId,
            first.ProfileRevision,
            first.Profile,
            first.ProfileTarget,
            first.TargetPixelWidth,
            first.TargetPixelHeight,
            first.RunOptions);
        pipeline.Register(first);
        pipeline.Register(second);

        pipeline.Unregister(first.TargetInstanceId);
        Assert.Empty(records.StoppedProfiles);
        pipeline.Unregister(second.TargetInstanceId);
        Assert.Equal([first.Profile.ProfileId], records.StoppedProfiles);
    }

    [Fact]
    public async Task Replay_reports_exact_visible_and_waiting_target_counts()
    {
        using var providers = new OnlineProviderService(
            new ProviderRegistry([]), new ProviderServiceLimits());
        await using var pipeline = new RuntimeTranslationPipeline(
            new TranslationOrchestrator(new TranslationChannelRunner(providers)),
            new RecordingOverlaySink(),
            new OcrTextGenerationGate(new TextStabilizerOptions(
                1, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
            (_, _) => ValueTask.CompletedTask);
        RuntimeTranslationTarget original = Target("unused");
        pipeline.Register(original);

        RuntimeVisibleReplayResult waiting = await pipeline.ReplayVisibleAsync(
            [original.TargetInstanceId], TestContext.Current.CancellationToken);
        Assert.Equal(0, waiting.ReplayedTargetCount);
        Assert.Equal(1, waiting.WaitingTargetCount);

        await pipeline.EnqueueAsync(Result(original, "visible"), TestContext.Current.CancellationToken);
        RuntimeTranslationTarget replacement = new(
            original.RuntimeEpoch,
            original.TargetInstanceId,
            original.CaptureTargetId,
            original.ProfileRevision + 1,
            original.Profile,
            original.ProfileTarget,
            original.TargetPixelWidth,
            original.TargetPixelHeight,
            original.RunOptions);
        await pipeline.ReplaceAsync(replacement, TestContext.Current.CancellationToken);

        RuntimeVisibleReplayResult replayed = await pipeline.ReplayVisibleAsync(
            [replacement.TargetInstanceId], TestContext.Current.CancellationToken);
        Assert.Equal(1, replayed.ReplayedTargetCount);
        Assert.Equal(0, replayed.WaitingTargetCount);
    }

    private static RuntimeTranslationTarget Target(string providerId)
    {
        Guid epoch = Guid.NewGuid();
        var instance = new TargetInstanceId(Guid.NewGuid());
        Guid regionId = Guid.NewGuid();
        ProfileTranslationChannel channel = ProfileTranslationChannel.Create(providerId) with
        {
            ChannelId = Guid.NewGuid(),
            DisplayOrder = 0,
            DisplayLabel = "Primary",
            RetryCount = 0,
        };
        ProfileRegion region = ProfileRegion.Create(
            "Dialogue", new NormalizedRect(0.1, 0.7, 0.8, 0.2)) with
        {
            RegionId = regionId,
            TranslationChannels = [channel],
        };
        ProfileTarget target = ProfileTarget.Create("Game", CaptureTargetKind.Window) with
        {
            TargetId = Guid.NewGuid(),
            Regions = [region],
        };
        ProfileDocument profile = ProfileDocument.Create("Game", "ja", "zh-Hans") with
        {
            ProfileId = Guid.NewGuid(),
            Targets = [target],
        };
        return new RuntimeTranslationTarget(
            epoch,
            instance,
            new CaptureTargetId(target.TargetId),
            profileRevision: 1,
            profile,
            target,
            targetPixelWidth: 1920,
            targetPixelHeight: 1080,
            ProfileTranslationFactory.CreateRunOptions(
                profile,
                scene: null,
                speaker: null,
                recentSource: [],
                recentTranslation: [],
                attemptTimeout: TimeSpan.FromSeconds(2),
                maximumOutputCharacters: 1000,
                maximumOutputTokens: 500));
    }

    private static RuntimeTranslationTarget RemainingTarget(string providerId)
    {
        RuntimeTranslationTarget baseTarget = Target(providerId);
        ProfileRegion user = Assert.Single(baseTarget.ProfileTarget.Regions);
        ProfileTranslationChannel channel = Assert.Single(user.TranslationChannels);
        ProfileRegion automatic = ProfileRegion.Create(
            "Automatic", new NormalizedRect(0, 0, 1, 1)) with
        {
            AreaMode = CaptureAreaKind.RemainingArea,
            TranslationChannels = [channel with { ChannelId = Guid.NewGuid() }],
        };
        ProfileTarget profileTarget = baseTarget.ProfileTarget with
        {
            ScanRemainingArea = true,
            RemainingAreaRegion = automatic,
        };
        ProfileDocument profile = baseTarget.Profile with { Targets = [profileTarget] };
        return new RuntimeTranslationTarget(
            baseTarget.RuntimeEpoch,
            baseTarget.TargetInstanceId,
            baseTarget.CaptureTargetId,
            baseTarget.ProfileRevision,
            profile,
            profileTarget,
            baseTarget.TargetPixelWidth,
            baseTarget.TargetPixelHeight,
            baseTarget.RunOptions);
    }

    private static OcrResultSnapshot Result(RuntimeTranslationTarget target, string text)
    {
        ProfileRegion region = Assert.Single(target.ProfileTarget.Regions);
        var source = new SourceGenerationToken(
            target.RuntimeEpoch,
            target.TargetInstanceId,
            CaptureAreaKey.UserRegion(new RegionId(region.RegionId)),
            new TextTrackId(Guid.NewGuid()),
            1,
            target.ProfileRevision);
        return new OcrResultSnapshot(
            new OcrExecutionToken(source, Guid.NewGuid(), 1, 1),
            [new TextLine(text, new NormalizedRect(0, 0, 1, 1), 0.9)],
            "test.ocr",
            "1",
            true,
            null);
    }

    private sealed class RecordingOverlaySink : IRuntimeOverlaySink
    {
        private readonly object _gate = new();
        private readonly List<OverlayDesiredState> _states = [];
        public IReadOnlyList<OverlayDesiredState> States
        {
            get { lock (_gate) return _states.ToArray(); }
        }

        public ValueTask ApplyAsync(
            OverlayDesiredState state,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate) _states.Add(state);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingOverlaySink : IRuntimeOverlaySink
    {
        public ValueTask ApplyAsync(
            OverlayDesiredState state,
            CancellationToken cancellationToken) =>
            ValueTask.FromException(new IOException("overlay pipe unavailable"));
    }

    private sealed class PrefixProvider(string prefix) : ITranslationProvider
    {
        public async IAsyncEnumerable<ProviderWireEvent> StreamAsync(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text = prefix + request.SourceText;
            yield return new ProviderDelta(1, text);
            await Task.Yield();
            yield return new ProviderDone(1, ProviderUsage.None);
        }
    }

    private sealed class CountingProvider(Action count) : ITranslationProvider
    {
        public async IAsyncEnumerable<ProviderWireEvent> StreamAsync(
            TranslationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            count();
            yield return new ProviderDelta(1, request.SourceText);
            await Task.Yield();
            yield return new ProviderDone(1, ProviderUsage.None);
        }
    }

    private sealed class PausedRefinementPolicy(Guid regionId) : ITranslationDegradationPolicy
    {
        public bool ShouldPauseOptionalRefinement(Guid candidate) => candidate == regionId;
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan duration) => now += duration;
    }

    private sealed class RecordingTranslationRecordSink :
        IRuntimeTranslationRecordSink,
        IRuntimeTranslationSessionSink
    {
        private readonly object _gate = new();
        private readonly List<(Guid ProfileId, TextGeneration Source, string RegionName,
            IReadOnlyList<TranslationOutput> Outputs)> _items = [];
        public IReadOnlyList<(Guid ProfileId, TextGeneration Source, string RegionName,
            IReadOnlyList<TranslationOutput> Outputs)> Items
        {
            get { lock (_gate) return _items.ToArray(); }
        }
        public List<Guid> StoppedProfiles { get; } = [];

        public ValueTask SaveAsync(
            Guid profileId,
            TextGeneration source,
            string regionName,
            IReadOnlyList<TranslationOutput> outputs,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate) _items.Add((profileId, source, regionName, outputs));
            return ValueTask.CompletedTask;
        }

        public void ProfileStopped(Guid profileId) => StoppedProfiles.Add(profileId);
    }
}
