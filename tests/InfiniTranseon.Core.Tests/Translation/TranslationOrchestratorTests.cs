using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Contracts.Translation;
using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Translation;

namespace InfiniTranseon.Core.Tests.Translation;

public sealed class TranslationOrchestratorTests
{
    [Theory]
    [InlineData(0, 60)]
    [InlineData(120, 120)]
    public async Task RateLimitBlocksNewBatchesAndRetriesUntilProviderCooldownExpires(int retryAfter, int cooldown)
    {
        int calls = 0;
        var clock = new AdjustableClock();
        using var providers = new OnlineProviderService(new ProviderRegistry([
            new ProviderRegistration(ProviderDescriptor.Online("primary", ProviderKind.Translation),
                () => new ScriptProvider(_ => ++calls == 1
                    ? [new ProviderWireFailure("provider.http429", true) { RetryAfter = TimeSpan.FromSeconds(retryAfter) }]
                    : Success("译文")))]), new ProviderServiceLimits(), clock);
        var retry = new RecordingRetryPolicy();
        var runner = new TranslationChannelRunner(providers, retryPolicy: retry);
        var channel = CreateChannel("primary", 0);
        for (int i = 0; i < 20; i++)
        {
            var output = await CollectAsync(runner.RunAsync(CreateSource(), channel, CreateOptions(), TestContext.Current.CancellationToken));
            Assert.Equal("provider.http429", Assert.Single(output).TerminalErrorCode);
        }
        Assert.Equal(1, calls);
        Assert.Empty(retry.FailedAttempts);
        clock.Now += TimeSpan.FromSeconds(cooldown - 1);
        await CollectAsync(runner.RunAsync(CreateSource(), channel, CreateOptions(), TestContext.Current.CancellationToken));
        Assert.Equal(1, calls);
        clock.Now += TimeSpan.FromSeconds(1);
        var resumed = await CollectAsync(runner.RunAsync(CreateSource(), channel, CreateOptions(), TestContext.Current.CancellationToken));
        Assert.Equal(2, calls);
        Assert.True(resumed[^1].StreamCompleted);
    }

    private sealed class AdjustableClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentifiedStreamPublishesCompleteItemsBeforeFinishAndWithdrawsDuplicateIds(bool duplicate)
    {
        const string first = "```json\n{\"translations\":[{\"id\":1,\"text\":\"退出\"}";
        string remainder = duplicate
            ? ",{\"id\":1,\"text\":\"矛盾\"},{\"id\":0,\"text\":\"开始\"}]}\n```"
            : ",{\"id\":0,\"text\":\"开始\"}]}\n```";
        ProviderWireEvent[] events = [
            .. (first + remainder).Select((character, index) => new ProviderDelta(index + 1, character.ToString())),
            new ProviderDone(first.Length + remainder.Length, ProviderUsage.None)];
        using var providers = new OnlineProviderService(new ProviderRegistry([
            new ProviderRegistration(ProviderDescriptor.Online("llm", ProviderKind.LargeLanguageModel),
                () => new ScriptProvider(_ => events))]), new ProviderServiceLimits());
        var runner = new TranslationChannelRunner(providers);
        var outputs = await CollectAsync(runner.RunAsync(CreateSource() with
        {
            SourceText = "Start\nQuit", TranslateLinesIndependently = true,
        }, CreateChannel("llm", 0), CreateOptions(), TestContext.Current.CancellationToken));

        Assert.Equal("退出", outputs[0].Text);
        Assert.False(outputs[0].StreamCompleted);
        Assert.Equal(1, Assert.Single(outputs[0].SourceLines!).SourceIndex);
        Assert.Equal(duplicate ? "开始" : "开始\n退出", outputs[^1].Text);
        Assert.Equal(!duplicate, outputs[^1].StreamCompleted);
        Assert.Equal(duplicate ? "provider.translation.incompleteBatch" : null, outputs[^1].TerminalErrorCode);
        if (duplicate) Assert.Contains(outputs, output => output.SourceLines is { Count: 0 });
    }

    [Fact]
    public async Task ThreeChannelsRunIndependentlyIntoFixedSlotsWithoutWinnerSelection()
    {
        using OnlineProviderService providers = CreateProviders(new Dictionary<string, Func<TranslationRequest, ProviderWireEvent[]>>
        {
            ["one"] = _ => Success("一"),
            ["two"] = _ => Success("二"),
            ["three"] = _ => Success("三"),
        });
        var orchestrator = new TranslationOrchestrator(new TranslationChannelRunner(providers));
        TranslationChannelDefinition[] channels = [CreateChannel("one", 0), CreateChannel("two", 1), CreateChannel("three", 2)];

        IReadOnlyList<TranslationOutput> output = await CollectAsync(orchestrator.RunAsync(
            CreateSource(), channels, CreateOptions(), TestContext.Current.CancellationToken));

        TranslationOutput[] completed = output.Where(item => item.StreamCompleted).ToArray();
        Assert.Equal(3, completed.Length);
        Assert.Equal(["一", "三", "二"], completed.Select(item => item.Text).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(3, completed.Select(item => item.ImmutableSlotId).Distinct().Count());
        Assert.All(completed, item => Assert.Equal(TranslationStage.Initial, item.Stage));
    }

    [Fact]
    public async Task RetryThenFallbackAndRefinementReplaceOnlyTheSameSlot()
    {
        int primaryCalls = 0;
        string? refinementInput = null;
        var retryPolicy = new RecordingRetryPolicy();
        using OnlineProviderService providers = CreateProviders(new Dictionary<string, Func<TranslationRequest, ProviderWireEvent[]>>
        {
            ["primary"] = _ =>
            {
                primaryCalls++;
                return [new ProviderWireFailure("provider.http5xx", true)];
            },
            ["fallback"] = _ => Success("基础译文"),
            ["refine"] = request =>
            {
                refinementInput = request.SourceText;
                return Success("润色译文");
            },
        });
        var channel = CreateChannel("primary", 0) with
        {
            FallbackProviderIds = ["fallback"],
            RefinementSteps = [new RefinementStepDefinition(Guid.NewGuid(), "refine", "style")],
        };
        var orchestrator = new TranslationOrchestrator(new TranslationChannelRunner(
            providers,
            retryPolicy: retryPolicy));

        IReadOnlyList<TranslationOutput> output = await CollectAsync(orchestrator.RunAsync(
            CreateSource(), [channel], CreateOptions(), TestContext.Current.CancellationToken));

        Assert.Equal(2, primaryCalls);
        Assert.Equal([1], retryPolicy.FailedAttempts);
        Assert.Equal("基础译文", refinementInput);
        TranslationOutput fallback = Assert.Single(output, item =>
            item.StreamCompleted && item.Stage == TranslationStage.Fallback);
        TranslationOutput refinement = Assert.Single(output, item =>
            item.StreamCompleted && item.Stage == TranslationStage.Refinement);
        Assert.Equal("primary", fallback.FallbackFromProviderId);
        Assert.Equal(fallback.ImmutableSlotId, refinement.ImmutableSlotId);
        Assert.Equal("润色译文", refinement.Text);
    }

    [Fact]
    public void ExponentialRetryDelayIsBoundedAndJittered()
    {
        var options = new ProviderRetryOptions(
            MaximumAttempts: 4,
            BaseDelay: TimeSpan.FromMilliseconds(100),
            MaximumDelay: TimeSpan.FromMilliseconds(350),
            JitterRatio: 0.20);

        Assert.Equal(TimeSpan.FromMilliseconds(80),
            ExponentialJitterRetryPolicy.ComputeDelay(options, 1, 0));
        Assert.Equal(TimeSpan.FromMilliseconds(240),
            ExponentialJitterRetryPolicy.ComputeDelay(options, 2, 1));
        Assert.Equal(TimeSpan.FromMilliseconds(350),
            ExponentialJitterRetryPolicy.ComputeDelay(options, 3, 1));
    }

    [Fact]
    public async Task ChannelCanDisableRetriesWithoutDisablingFallback()
    {
        int primaryCalls = 0;
        using OnlineProviderService providers = CreateProviders(new Dictionary<string, Func<TranslationRequest, ProviderWireEvent[]>>
        {
            ["primary"] = _ =>
            {
                primaryCalls++;
                return [new ProviderWireFailure("provider.http429", true)];
            },
            ["fallback"] = _ => Success("fallback"),
        });
        TranslationChannelDefinition channel = CreateChannel("primary", 0) with
        {
            RetryCount = 0,
            FallbackProviderIds = ["fallback"],
        };
        var orchestrator = new TranslationOrchestrator(new TranslationChannelRunner(providers));

        IReadOnlyList<TranslationOutput> output = await CollectAsync(orchestrator.RunAsync(
            CreateSource(), [channel], CreateOptions(), TestContext.Current.CancellationToken));

        Assert.Equal(1, primaryCalls);
        Assert.Contains(output, item => item.StreamCompleted &&
            item.Stage == TranslationStage.Fallback && item.Text == "fallback");
    }

    [Fact]
    public async Task ContextPolicyDeniesGameAndHistoryBeforeProviderDispatch()
    {
        TranslationRequest? captured = null;
        using OnlineProviderService providers = CreateProviders(new Dictionary<string, Func<TranslationRequest, ProviderWireEvent[]>>
        {
            ["capture"] = request =>
            {
                captured = request;
                return Success("ok");
            },
        });
        TranslationChannelDefinition channel = CreateChannel("capture", 0) with
        {
            Context = new ContextPolicy(false, true, false),
        };
        var orchestrator = new TranslationOrchestrator(new TranslationChannelRunner(providers));

        await CollectAsync(orchestrator.RunAsync(
            CreateSource(), [channel], CreateOptions(), TestContext.Current.CancellationToken));

        Assert.NotNull(captured);
        Assert.Null(captured.Context.GameName);
        Assert.Null(captured.Context.GameDescription);
        Assert.Equal("scene", captured.Context.Scene);
        Assert.Empty(captured.Context.RecentSource);
    }

    [Fact]
    public async Task ChannelAttemptTimeoutOverridesTheProfileDefaultBeforeProviderDispatch()
    {
        TranslationRequest? captured = null;
        using OnlineProviderService providers = CreateProviders(
            new Dictionary<string, Func<TranslationRequest, ProviderWireEvent[]>>
            {
                ["capture"] = request =>
                {
                    captured = request;
                    return Success("ok");
                },
            });
        TranslationChannelDefinition channel = CreateChannel("capture", 0) with
        {
            AttemptTimeout = TimeSpan.FromSeconds(11),
        };
        var orchestrator = new TranslationOrchestrator(new TranslationChannelRunner(providers));

        await CollectAsync(orchestrator.RunAsync(
            CreateSource(),
            [channel],
            CreateOptions() with { AttemptTimeout = TimeSpan.FromSeconds(2) },
            TestContext.Current.CancellationToken));

        Assert.NotNull(captured);
        Assert.Equal(TimeSpan.FromSeconds(11), captured.Timeout);
    }

    [Fact]
    public async Task WorstCaseCostIsReservedBeforeDispatchAndBudgetBlocksTheNextCall()
    {
        int calls = 0;
        using OnlineProviderService providers = CreateProviders(new Dictionary<string, Func<TranslationRequest, ProviderWireEvent[]>>
        {
            ["paid"] = _ =>
            {
                calls++;
                return Success("paid result");
            },
        });
        Guid profileId = Guid.NewGuid();
        using var dispatch = new ProviderDispatchCoordinator();
        dispatch.ConfigureBudget(profileId, "paid", "characters", "USD", 0.01m);
        var runner = new TranslationChannelRunner(providers, dispatch);
        TranslationRunOptions options = CreateOptions() with
        {
            ProfileId = profileId,
            MaximumCostPerAttempt = 0.01m,
            Currency = "USD",
        };

        await CollectAsync(runner.RunAsync(
            CreateSource(), CreateChannel("paid", 0), options, TestContext.Current.CancellationToken));
        IReadOnlyList<TranslationOutput> blocked = await CollectAsync(runner.RunAsync(
            CreateSource(), CreateChannel("paid", 1), options, TestContext.Current.CancellationToken));

        Assert.Equal(1, calls);
        Assert.Contains(blocked, item => item.TerminalErrorCode == "provider.costBudget");
    }

    [Fact]
    public async Task DisposingDispatchCoordinatorLetsExistingLeaseReleaseSafely()
    {
        var dispatch = new ProviderDispatchCoordinator();
        Guid profileId = Guid.NewGuid();
        var cost = new ProviderCostReservation("characters", 1, null, null);
        ProviderDispatchCoordinator.ProviderDispatchLease lease = await dispatch.AcquireAsync(
            profileId,
            "provider",
            cost,
            TestContext.Current.CancellationToken);

        dispatch.Dispose();

        await lease.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => dispatch.AcquireAsync(
            profileId,
            "provider",
            cost,
            TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ExactTranslationMemoryHitSkipsProviderAndKeepsTheConfiguredSlot()
    {
        int calls = 0;
        using OnlineProviderService providers = CreateProviders(new Dictionary<string, Func<TranslationRequest, ProviderWireEvent[]>>
        {
            ["cached"] = _ => { calls++; return Success("cache me"); },
        });
        var memory = new TranslationMemory(new TranslationMemoryOptions());
        var runner = new TranslationChannelRunner(providers, memory: memory);
        TranslationChannelDefinition channel = CreateChannel("cached", 0);
        TranslationRunOptions options = CreateOptions() with
        {
            MaximumCostPerAttempt = 0.05m,
            Currency = "USD",
        };

        await CollectAsync(runner.RunAsync(CreateSource(), channel, options, TestContext.Current.CancellationToken));
        IReadOnlyList<TranslationOutput> second = await CollectAsync(
            runner.RunAsync(CreateSource(), channel, options, TestContext.Current.CancellationToken));

        Assert.Equal(1, calls);
        TranslationOutput hit = Assert.Single(second);
        Assert.True(hit.CacheHit);
        Assert.True(hit.StreamCompleted);
        Assert.Equal(channel.DisplaySlot.SlotId, hit.ImmutableSlotId);
        Assert.Equal("cache me", hit.Text);
        Assert.Equal(0m, hit.EstimatedCost);
        Assert.Null(hit.CostCurrency);
        Assert.False(hit.EstimateOnly);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlossaryEditsInvalidateCachedTranslationsIncludingAfterReopen(bool persistent)
    {
        string directory = Path.Combine(Path.GetTempPath(), "InfiniTranseonTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            int calls = 0;
            using OnlineProviderService providers = CreateProviders(new Dictionary<string, Func<TranslationRequest, ProviderWireEvent[]>>
            {
                ["cached"] = request =>
                {
                    calls++;
                    return Success(request.Glossary.Count == 0 ? "unconstrained" : request.Glossary[0].Target);
                },
            });
            var profile = ProfileDocument.Create("Game", "en", "zh-Hans");
            TranslationRunOptions Options(string? term) => ProfileTranslationFactory.CreateRunOptions(
                profile, null, null, [], [], TimeSpan.FromSeconds(2), 1000, 500,
                term is null ? [] : [new GlossaryEntry("source", term)]);
            TranslationMemory Memory() => new(new TranslationMemoryOptions(PersistentEnabled: persistent),
                Path.Combine(directory, "memory.db"));
            var runner = new TranslationChannelRunner(providers, memory: Memory());
            TranslationChannelDefinition channel = CreateChannel("cached", 0) with
            {
                Cache = new CachePolicy(true, persistent, false),
            };
            await CollectAsync(runner.RunAsync(CreateSource(), channel, Options("旧术语"), TestContext.Current.CancellationToken));
            if (persistent) runner = new TranslationChannelRunner(providers, memory: Memory());

            var edited = await CollectAsync(runner.RunAsync(CreateSource(), channel, Options("新术语"), TestContext.Current.CancellationToken));
            Assert.Equal("新术语", edited.Last().Text);
            Assert.False(edited.Last().CacheHit);
            Assert.Equal(2, calls);

            var unchanged = await CollectAsync(runner.RunAsync(CreateSource(), channel, Options("新术语"), TestContext.Current.CancellationToken));
            Assert.True(Assert.Single(unchanged).CacheHit);
            Assert.Equal(2, calls);

            var removed = await CollectAsync(runner.RunAsync(CreateSource(), channel, Options(null), TestContext.Current.CancellationToken));
            Assert.Equal("unconstrained", removed.Last().Text);
            Assert.Equal(3, calls);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ExactManualCorrectionBypassesProvider()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "InfiniTranseonTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            int providerCalls = 0;
            using OnlineProviderService providers = CreateProviders(
                new Dictionary<string, Func<TranslationRequest, ProviderWireEvent[]>>
                {
                    ["primary"] = _ =>
                    {
                        providerCalls++;
                        return Success("provider result");
                    },
                });
            TextGeneration source = CreateSource();
            TranslationRunOptions options = CreateOptions();
            var corrections = new CorrectionStore(Path.Combine(directory, "corrections.db"));
            await corrections.AddAsync(
                new CorrectionScope(
                    options.ProfileId,
                    source.SourceToken.Area.UserRegionId!.Value,
                    options.SourceLanguage,
                    options.TargetLanguage,
                    options.GlossaryVersion),
                source.SourceText,
                "manual result",
                TestContext.Current.CancellationToken);
            var runner = new TranslationChannelRunner(providers, corrections: corrections);

            IReadOnlyList<TranslationOutput> outputs = await CollectAsync(runner.RunAsync(
                source,
                CreateChannel("primary", 0),
                options,
                TestContext.Current.CancellationToken));

            TranslationOutput result = Assert.Single(outputs);
            Assert.Equal("manual result", result.Text);
            Assert.Equal("correction.manual", result.ProviderId);
            Assert.True(result.CacheHit);
            Assert.Equal(0, providerCalls);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static OnlineProviderService CreateProviders(
        IReadOnlyDictionary<string, Func<TranslationRequest, ProviderWireEvent[]>> scripts)
    {
        ProviderRegistration[] registrations = scripts.Select(item => new ProviderRegistration(
            ProviderDescriptor.Online(item.Key, ProviderKind.Translation),
            () => new ScriptProvider(item.Value))).ToArray();
        return new OnlineProviderService(new ProviderRegistry(registrations), new ProviderServiceLimits());
    }

    private static TranslationChannelDefinition CreateChannel(string providerId, int order) => new(
        new TranslationChannelId(Guid.NewGuid()),
        providerId,
        [],
        [],
        new ContextPolicy(true, true, true),
        new CachePolicy(true, false, false),
        new DisplaySlotDefinition(Guid.NewGuid(), order, providerId));

    private static TranslationRunOptions CreateOptions() => new(
        Guid.NewGuid(),
        new TranslationContext(
            "game", "description", "scene", "speaker", ["old source"], ["old translation"]),
        [],
        TimeSpan.FromSeconds(2),
        1000,
        500,
        false,
        SourceLanguage: "en",
        TargetLanguage: "zh-Hans");

    private static TextGeneration CreateSource()
    {
        var sourceToken = new SourceGenerationToken(
            Guid.NewGuid(),
            new TargetInstanceId(Guid.NewGuid()),
            CaptureAreaKey.UserRegion(new RegionId(Guid.NewGuid())),
            new TextTrackId(Guid.NewGuid()),
            1,
            1);
        return new TextGeneration(
            new CaptureTargetId(Guid.NewGuid()),
            sourceToken,
            new SourceEventId(Guid.NewGuid()),
            new NormalizedRect(0, 0, 0.5, 0.2),
            "source",
            [],
            DateTimeOffset.UtcNow,
            1,
            1);
    }

    private static ProviderWireEvent[] Success(string text) =>
        [new ProviderDelta(1, text), new ProviderDone(1, ProviderUsage.None)];

    private static async Task<IReadOnlyList<TranslationOutput>> CollectAsync(
        IAsyncEnumerable<TranslationOutput> source)
    {
        var output = new List<TranslationOutput>();
        await foreach (TranslationOutput item in source) output.Add(item);
        return output;
    }

    private sealed class ScriptProvider(Func<TranslationRequest, ProviderWireEvent[]> script) : ITranslationProvider
    {
        public async IAsyncEnumerable<ProviderWireEvent> StreamAsync(
            TranslationRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (ProviderWireEvent item in script(request))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
                await Task.Yield();
            }
        }
    }

    private sealed class RecordingRetryPolicy : IProviderRetryPolicy
    {
        public int MaximumAttempts => 2;
        public List<int> FailedAttempts { get; } = [];

        public ValueTask WaitBeforeRetryAsync(int failedAttempt, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FailedAttempts.Add(failedAttempt);
            return ValueTask.CompletedTask;
        }
    }
}
