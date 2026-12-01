using InfiniTranseon.App.Presentation;
using InfiniTranseon.App.Presentation.Fakes;
using InfiniTranseon.App.Presentation.Services;
using InfiniTranseon.App.State;
using InfiniTranseon.Contracts.Probes;
using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Privacy;
using InfiniTranseon.Core.Profiles;
using InfiniTranseon.Core.Runtime;
using InfiniTranseon.Core.Storage;

namespace InfiniTranseon.App.Tests;

/// <summary>
/// Exercises the real UI runtime facade end-to-end against a real SQLite profile store and a
/// scripted engine, so target resolution, one-shot engine replacement, and every explicit
/// failure reason code are covered without launching the native EngineHost.
/// </summary>
public sealed class RealRuntimeControlServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "infini-transeon-tests", Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup; leftover temp files must never fail the test run.
        }
    }

    private static CaptureProbeTarget Window(string name, ulong handle = 0x1234) =>
        new(new CaptureTargetId(Guid.NewGuid()), name, "Window", 1920, 1080, 96, Capturable: true, ErrorCode: null)
        {
            NativeHandle = handle,
        };

    private async Task<(RealRuntimeControlService Service, Guid ProfileId, ScriptedEngine Engine)> BuildAsync(
        IReadOnlyList<CaptureProbeTarget> probeTargets,
        CancellationToken ct,
        string targetKind = "Window",
        OverlayPixelRect? desktopRegion = null,
        bool failStart = false)
    {
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine, _, _) =
            await BuildWithRuntimeAsync(probeTargets, ct, targetKind, desktopRegion, failStart);
        return (service, profileId, engine);
    }

    /// <summary>Like <see cref="BuildAsync"/> but also exposes the RuntimeStateStore/RuntimeEventHub
    /// instances wired into the service, for tests that assert on the C2 live-event data path.</summary>
    private async Task<(
        RealRuntimeControlService Service,
        Guid ProfileId,
        ScriptedEngine Engine,
        RuntimeStateStore RuntimeState,
        RuntimeEventHub EventHub)> BuildWithRuntimeAsync(
        IReadOnlyList<CaptureProbeTarget> probeTargets,
        CancellationToken ct,
        string targetKind = "Window",
        OverlayPixelRect? desktopRegion = null,
        bool failStart = false,
        IReadOnlyList<ProfileCaptureTargetDraft>? captureTargets = null,
        ApplicationSettings? applicationSettings = null,
        Func<ProfileDocument, ProfileDocument>? transformProfile = null,
        Action<ProfileDocument, RuntimeProfileBinding, IRuntimeTranslationRecordSink?, ApplicationSettings>?
            observeLaunch = null,
        Action<FakeSettingsService>? observeSettings = null,
        Func<ISecretReferenceService, CancellationToken, Task>? configureSecrets = null)
    {
        var options = new AppDataOptions(_root);
        options.EnsureRootExists();
        var repository = new ProfileRepository(options.DatabasePath);
        var profileService = new RealProfileService(repository, new FakeCaptureProbe(), TestResourceText.Lookup, options.DatabasePath);
        Guid profileId = await profileService.SaveAsync(
            new ProfileEditModel(
                Guid.Empty, "Visual novel", "ja", "zh-Hans", Guid.NewGuid(), "Notepad", targetKind,
                "1920x1080", "translation.deepl",
                [new ProfileRegionDraft("Dialogue", RegionPriorityLevel.P0)],
                desktopRegion,
                captureTargets),
            ct);

        if (transformProfile is not null)
        {
            ProfileDocument stored = await repository.LoadAsync(profileId, ct) ??
                throw new InvalidOperationException("Test profile was not persisted.");
            await repository.SaveAsync(transformProfile(stored), ct);
        }

        var engine = new ScriptedEngine { FailStart = failStart };
        var runtimeState = new RuntimeStateStore();
        var eventHub = new RuntimeEventHub();
        var settings = new FakeSettingsService();
        observeSettings?.Invoke(settings);
        if (applicationSettings is not null)
        {
            await settings.UpdateAsync(applicationSettings, ct);
        }
        var credentials = new InMemoryCredentialStore();
        var secrets = new RealSecretReferenceService(credentials, ProviderCatalog.Default);
        await secrets.SetSecretAsync("translation.deepl", "test-key", ct);
        if (configureSecrets is not null)
        {
            await configureSecrets(secrets, ct);
        }
        var service = new RealRuntimeControlService(
            repository,
            new ScriptedCaptureProbe(probeTargets),
            settings,
            secrets,
            credentials,
            new RuntimeCapabilitiesService(),
            runtimeState,
            eventHub,
            options,
            (profile, binding, history, launchSettings) =>
            {
                observeLaunch?.Invoke(profile, binding, history, launchSettings);
                engine.Binding = binding;
                return engine;
            });
        return (service, profileId, engine, runtimeState, eventHub);
    }

    private async Task<Guid> AddAlternateTranslationGroupAsync(
        Guid profileId,
        CancellationToken cancellationToken)
    {
        var repository = new ProfileRepository(new AppDataOptions(_root).DatabasePath);
        ProfileDocument profile = await repository.LoadAsync(profileId, cancellationToken)
            ?? throw new InvalidOperationException("Test profile was not persisted.");
        Guid alternateGroupId = Guid.NewGuid();
        ProfileTarget target = profile.Targets[0];
        ProfileRegion region = target.Regions[0];
        ProfileTranslationChannel alternateChannel =
            ProfileTranslationChannel.Create("translation.deepl") with
            {
                TranslationGroupId = alternateGroupId,
            };
        ProfileDocument updated = profile with
        {
            TranslationGroups =
            [
                .. profile.TranslationGroups,
                new ProfileTranslationGroup
                {
                    TranslationGroupId = alternateGroupId,
                    Name = "Alternate",
                },
            ],
            Targets =
            [
                target with
                {
                    Regions =
                    [
                        region with
                        {
                            TranslationChannels =
                            [
                                .. region.TranslationChannels,
                                alternateChannel,
                            ],
                        },
                    ],
                },
            ],
        };
        await repository.SaveAsync(updated, cancellationToken);
        return alternateGroupId;
    }

    [Fact]
    public async Task Translation_group_switch_persists_and_reports_exact_replay_counts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine) =
            await BuildAsync([Window("Notepad")], ct);
        Guid alternateGroupId = await AddAlternateTranslationGroupAsync(profileId, ct);
        await using (service)
        {
            await service.StartAsync(profileId, ct);
            engine.LastTranslationGroupReplay = new RuntimeVisibleReplayResult(1, 0);

            TranslationGroupSwitchResult result =
                await service.SwitchTranslationGroupAsync(alternateGroupId, ct);

            Assert.True(result.Applied);
            Assert.Equal("translationGroup.appliedAndRetranslated", result.StatusCode);
            Assert.Equal(1, result.ReplayedTargetCount);
            Assert.Equal(0, result.WaitingTargetCount);
            ProfileDocument stored = await new ProfileRepository(
                    new AppDataOptions(_root).DatabasePath)
                .LoadAsync(profileId, ct) ??
                throw new InvalidOperationException("Test profile disappeared.");
            Assert.Equal(alternateGroupId, stored.ActiveTranslationGroupId);
            Assert.Equal(alternateGroupId, engine.Binding!.Profile.ActiveTranslationGroupId);
        }
    }

    [Fact]
    public async Task Failed_translation_group_switch_restores_the_persisted_group()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine) =
            await BuildAsync([Window("Notepad")], ct);
        Guid alternateGroupId = await AddAlternateTranslationGroupAsync(profileId, ct);
        await using (service)
        {
            await service.StartAsync(profileId, ct);
            engine.FailHotApply = true;
            engine.FailStart = true;

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.SwitchTranslationGroupAsync(alternateGroupId, ct));

            ProfileDocument stored = await new ProfileRepository(
                    new AppDataOptions(_root).DatabasePath)
                .LoadAsync(profileId, ct) ??
                throw new InvalidOperationException("Test profile disappeared.");
            Assert.Equal(ProfileDocument.DefaultTranslationGroupId, stored.ActiveTranslationGroupId);
        }
    }

    [Fact]
    public async Task Scoped_controls_affect_only_the_explicit_runtime_target()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Guid firstProfileTarget = Guid.NewGuid();
        Guid secondProfileTarget = Guid.NewGuid();
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine, _, _) =
            await BuildWithRuntimeAsync(
                [Window("Notepad"), Window("Calculator", handle: 0xCA1C)],
                ct,
                captureTargets:
                [
                    new ProfileCaptureTargetDraft(
                        firstProfileTarget,
                        "Notepad",
                        "Window",
                        "1920x1080"),
                    new ProfileCaptureTargetDraft(
                        secondProfileTarget,
                        "Calculator",
                        "Window",
                        "1920x1080"),
                ]);
        await using (service)
        {
            await service.StartAsync(profileId, ct);
            RuntimeTargetDescriptor[] descriptors =
                service.GetRuntimeTargetDescriptors().ToArray();
            Assert.Equal(2, descriptors.Length);
            RuntimeTargetDescriptor first = Assert.Single(
                descriptors,
                target => target.Reference.ProfileTargetId == firstProfileTarget);
            RuntimeTargetDescriptor second = Assert.Single(
                descriptors,
                target => target.Reference.ProfileTargetId == secondProfileTarget);

            RuntimeScopedControlResult paused = await service.TogglePausedAsync(
                RuntimeTargetSelection.Explicit([second.Reference]),
                ct);
            Assert.True(paused.Applied);
            Assert.Equal(1, paused.ResolvedTargetCount);
            Assert.Equal([second.TargetInstanceId], engine.PausedTargets);
            Assert.False(service.IsPaused);

            await service.ToggleOverlayAsync(
                RuntimeTargetSelection.Explicit([first.Reference]),
                ct);
            Assert.Equal([first.TargetInstanceId], engine.HiddenTargets);
            Assert.False(service.IsOverlayVisible);

            await service.RequestManualOcrAsync(
                RuntimeTargetSelection.Explicit([second.Reference]),
                ct);
            RuntimeManualOcrRequest request = Assert.Single(engine.ScopedManualOcrRequests);
            Assert.Equal(RuntimeManualOcrScope.ExplicitTargets, request.Scope);
            Assert.Equal([second.TargetInstanceId], request.TargetInstanceIds);

            RuntimeScopedControlResult noMatch = await service.TogglePausedAsync(
                RuntimeTargetSelection.Explicit(
                    [new AppHotkeyTargetReference(profileId, Guid.NewGuid())]),
                ct);
            Assert.False(noMatch.Applied);
            Assert.Equal("runtime.control.noMatchingTarget", noMatch.ReasonCode);
            Assert.Equal([second.TargetInstanceId], engine.PausedTargets);

            await service.TogglePausedAsync(
                RuntimeTargetSelection.Explicit([second.Reference]),
                ct);
            Assert.Empty(engine.PausedTargets);
        }
    }

    [Fact]
    public async Task Start_resolves_window_target_and_reports_running_targets()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine) =
            await BuildAsync([Window("Notepad — untitled", handle: 0xBEEF)], ct);
        await using (service)
        {
            await service.StartAsync(profileId, ct);

            Assert.Equal(EngineRuntimeStatus.Running, service.Status);
            Assert.NotNull(engine.Binding);
            RuntimeTargetBinding bound = Assert.Single(engine.Binding!.Targets);
            Assert.Equal(0xBEEFUL, bound.NativeHandle);
            Assert.Equal(1920, bound.TargetPixelWidth);
            Assert.Equal(1080, bound.TargetPixelHeight);

            RunningTarget target = Assert.Single(service.GetRunningTargets());
            Assert.Equal("Visual novel", target.ProfileName);
            Assert.Equal("Notepad", target.WindowTitle);
            // Protocol v1 publishes no latency metric; the value must be the placeholder, never a number.
            Assert.Equal("—", target.LatencyP95);

            await service.SetPausedAsync(true, ct);
            Assert.True(service.IsPaused);
            Assert.True(engine.Paused);

            await service.RequestManualOcrAsync(ct);
            Assert.Equal(1, engine.ManualOcrRequests);

            // A closed game window leaves the engine running with nothing to capture; the UI
            // must hear about it instead of still reporting a live translation.
            Assert.False(service.IsTargetClosed);
            engine.RaiseTargetClosed(bound);
            Assert.True(service.IsTargetClosed);

            await service.StopAsync(ct);
            Assert.False(service.IsTargetClosed);
            Assert.Equal(EngineRuntimeStatus.Stopped, service.Status);
            Assert.Empty(service.GetRunningTargets());
            Assert.True(engine.Disposed);
        }
    }

    [Fact]
    public async Task Global_strict_offline_is_applied_to_the_runtime_profile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ProfileDocument? launchedProfile = null;
        RuntimeProfileBinding? launchedBinding = null;
        (RealRuntimeControlService service, Guid profileId, _, _, _) =
            await BuildWithRuntimeAsync(
                [Window("Notepad")],
                ct,
                applicationSettings: new ApplicationSettings(
                    UiThemePreference.System,
                    StrictOffline: true,
                    HistoryRetention.Days30,
                    "en-US"),
                observeLaunch: (profile, binding, _, _) =>
                {
                    launchedProfile = profile;
                    launchedBinding = binding;
                });

        await using (service)
        {
            await service.StartAsync(profileId, ct);

            Assert.True(launchedProfile?.StrictOffline);
            Assert.True(launchedBinding?.Profile.StrictOffline);
            Assert.All(launchedBinding!.Targets, target => Assert.True(target.RunOptions.StrictOffline));
        }
    }

    [Fact]
    public async Task Runtime_settings_change_rebuilds_the_running_engine_with_the_new_policy()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeSettingsService? settings = null;
        int launchCount = 0;
        RuntimeProfileBinding? latestBinding = null;
        (RealRuntimeControlService service, Guid profileId, _, _, _) =
            await BuildWithRuntimeAsync(
                [Window("Notepad")],
                ct,
                observeLaunch: (_, binding, _, _) =>
                {
                    launchCount++;
                    latestBinding = binding;
                },
                observeSettings: value => settings = value);

        await using (service)
        {
            await service.StartAsync(profileId, ct);
            Assert.False(latestBinding!.Profile.StrictOffline);

            ApplicationSettings current = await settings!.GetSettingsAsync(ct);
            await settings.UpdateAsync(current with { StrictOffline = true }, ct);
            ProfileRuntimeApplyResult result = await service.ApplySettingsAsync(ct);

            Assert.Equal(ProfileRuntimeApplyResult.Restarted, result);
            Assert.Equal(2, launchCount);
            Assert.True(latestBinding!.Profile.StrictOffline);
        }
    }

    [Fact]
    public async Task Profile_history_consent_is_required_even_when_global_retention_is_enabled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IRuntimeTranslationRecordSink? launchedHistory = null;
        (RealRuntimeControlService service, Guid profileId, _, _, _) =
            await BuildWithRuntimeAsync(
                [Window("Notepad")],
                ct,
                observeLaunch: (_, _, history, _) => launchedHistory = history);

        await using (service)
        {
            await service.StartAsync(profileId, ct);
            Assert.Null(launchedHistory);
        }
    }

    [Fact]
    public async Task Profile_history_retention_overrides_the_global_default()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IRuntimeTranslationRecordSink? launchedHistory = null;
        (RealRuntimeControlService service, Guid profileId, _, _, _) =
            await BuildWithRuntimeAsync(
                [Window("Notepad")],
                ct,
                applicationSettings: new ApplicationSettings(
                    UiThemePreference.System,
                    StrictOffline: false,
                    HistoryRetention.Days90,
                    "en-US"),
                transformProfile: profile => profile with
                {
                    History = new ProfileHistorySettings
                    {
                        Enabled = true,
                        MaxAgeDays = 1,
                        MaxBytes = 2 * 1024,
                    },
                },
                observeLaunch: (_, _, history, _) => launchedHistory = history);

        await using (service)
        {
            await service.StartAsync(profileId, ct);
            Assert.NotNull(launchedHistory);

            await launchedHistory!.SaveAsync(
                profileId,
                Generation(DateTimeOffset.UtcNow.AddDays(-2)),
                "Dialogue",
                [],
                ct);

            var repository = new HistoryRepository(
                new AppDataOptions(_root).DatabasePath,
                new HistoryOptions(Enabled: true, Retention: TimeSpan.FromDays(365)));
            HistoryPage page = await repository.ReadPageAsync(profileId, 10, null, ct);
            Assert.Empty(page.Items);
        }
    }

    [Fact]
    public async Task Start_rejects_unknown_profile_with_stable_reason_code()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, _, _) = await BuildAsync([Window("Notepad")], ct);
        await using (service)
        {
            EngineStartException error = await Assert.ThrowsAsync<EngineStartException>(
                () => service.StartAsync(Guid.NewGuid(), ct));
            Assert.Equal("profileNotFound", error.ReasonCode);
            Assert.Equal("engine.start.profileNotFound", error.LocalizationKey);
        }
    }

    [Fact]
    public async Task Start_rejects_unmatched_window_with_the_wanted_title_in_detail()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, Guid profileId, _) =
            await BuildAsync([Window("Calculator")], ct);
        await using (service)
        {
            EngineStartException error = await Assert.ThrowsAsync<EngineStartException>(
                () => service.StartAsync(profileId, ct));
            Assert.Equal("targetNotFound", error.ReasonCode);
            Assert.Equal("Notepad", error.Detail);
            Assert.Equal(EngineRuntimeStatus.Stopped, service.Status);
        }
    }

    [Fact]
    public async Task Start_rejects_missing_cloud_ocr_credential_before_creating_the_engine()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int factoryCalls = 0;
        (RealRuntimeControlService service, Guid profileId, _, _, _) =
            await BuildWithRuntimeAsync(
                [Window("Notepad")],
                ct,
                transformProfile: profile => WithCloudOcr(profile, "ocr.google-cloud-vision"),
                observeLaunch: (_, _, _, _) => factoryCalls++);

        await using (service)
        {
            EngineStartException error = await Assert.ThrowsAsync<EngineStartException>(
                () => service.StartAsync(profileId, ct));

            Assert.Equal("providerNotReady", error.ReasonCode);
            Assert.Equal(0, factoryCalls);
        }
    }

    [Fact]
    public async Task Apply_rejects_missing_cloud_ocr_credential_before_hot_apply_or_restart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int factoryCalls = 0;
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine, _, _) =
            await BuildWithRuntimeAsync(
                [Window("Notepad")],
                ct,
                observeLaunch: (_, _, _, _) => factoryCalls++);

        await using (service)
        {
            await service.StartAsync(profileId, ct);
            var repository = new ProfileRepository(new AppDataOptions(_root).DatabasePath);
            ProfileDocument stored = await repository.LoadAsync(profileId, ct) ??
                throw new InvalidOperationException("Test profile disappeared.");
            await repository.SaveAsync(WithCloudOcr(stored, "ocr.google-cloud-vision"), ct);

            EngineStartException error = await Assert.ThrowsAsync<EngineStartException>(
                () => service.ApplyProfileAsync(profileId, ct));

            Assert.Equal("providerNotReady", error.ReasonCode);
            Assert.Equal(1, factoryCalls);
            Assert.False(engine.Binding!.Profile.Targets[0].Regions[0].Ocr.UseCloudOcr);
        }
    }

    [Fact]
    public async Task Start_continues_after_the_selected_cloud_ocr_credential_is_configured()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int factoryCalls = 0;
        (RealRuntimeControlService service, Guid profileId, _, _, _) =
            await BuildWithRuntimeAsync(
                [Window("Notepad")],
                ct,
                transformProfile: profile => WithCloudOcr(profile, "ocr.google-cloud-vision"),
                observeLaunch: (_, _, _, _) => factoryCalls++,
                configureSecrets: (secrets, token) => secrets.SetSecretAsync(
                    "ocr.google-cloud-vision", "test-key", token));

        await using (service)
        {
            await service.StartAsync(profileId, ct);

            Assert.Equal(EngineRuntimeStatus.Running, service.Status);
            Assert.Equal(1, factoryCalls);
        }
    }

    [Fact]
    public async Task Start_binds_desktop_region_without_a_native_handle()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var region = new OverlayPixelRect(-1920, 120, 1280, 720);
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine) =
            await BuildAsync([], ct, targetKind: "DesktopFixedRegion", desktopRegion: region);
        await using (service)
        {
            await service.StartAsync(profileId, ct);

            RuntimeTargetBinding binding = Assert.Single(engine.Binding!.Targets);
            Assert.Equal(0UL, binding.NativeHandle);
            Assert.Equal(region, binding.DesktopRegion);
            Assert.Equal(1280, binding.TargetPixelWidth);
            Assert.Equal(720, binding.TargetPixelHeight);
        }
    }

    [Fact]
    public async Task Start_rejects_second_start_while_engine_is_running()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, Guid profileId, _) =
            await BuildAsync([Window("Notepad")], ct);
        await using (service)
        {
            await service.StartAsync(profileId, ct);
            EngineStartException error = await Assert.ThrowsAsync<EngineStartException>(
                () => service.StartAsync(profileId, ct));
            Assert.Equal("alreadyRunning", error.ReasonCode);
        }
    }

    [Fact]
    public async Task Failed_launch_keeps_executable_not_found_status_and_allows_a_fresh_start()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine) =
            await BuildAsync([Window("Notepad")], ct, failStart: true);
        await using (service)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(profileId, ct));

            // The last transition (with the searched paths) must survive engine disposal so the
            // UI banner can show what was probed.
            Assert.Equal(EngineRuntimeStatus.ExecutableNotFound, service.Status);
            Assert.NotNull(service.LastChange);
            Assert.Contains(@"C:\probed\EngineHost.exe", service.LastChange!.SearchedPaths);
            Assert.True(engine.Disposed);
            Assert.Empty(service.GetRunningTargets());

            // A fresh start must be possible: the one-shot faulted instance is replaced.
            engine.FailStart = false;
            await service.StartAsync(profileId, ct);
            Assert.Equal(EngineRuntimeStatus.Running, service.Status);
        }
    }

    [Fact]
    public async Task Failing_stop_still_releases_the_engine_so_the_profile_can_start_again()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine) =
            await BuildAsync([Window("Notepad")], ct);
        await using (service)
        {
            await service.StartAsync(profileId, ct);
            engine.FailStop = true;

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StopAsync(ct));

            Assert.True(engine.Disposed);
            Assert.Empty(service.GetRunningTargets());

            engine.FailStop = false;
            await service.StartAsync(profileId, ct);
            Assert.Equal(EngineRuntimeStatus.Running, service.Status);
        }
    }

    // --- C2: engine live events -> RuntimeStateStore admission -> RuntimeEventHub -----------------

    private static readonly TargetInstanceId LiveTarget =
        new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly TextTrackId LiveTrack =
        new(Guid.Parse("22222222-2222-2222-2222-222222222222"));
    private static readonly TranslationChannelId LiveChannel =
        new(Guid.Parse("33333333-3333-3333-3333-333333333333"));
    private static readonly Guid LiveSlot = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid LiveStage = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static SourceGenerationToken LiveSource(
        Guid epoch, long generation, long profileRevision = 1) =>
        new(epoch, LiveTarget, CaptureAreaKey.FullTarget, LiveTrack, generation, profileRevision);

    private static EngineOcrResultEvent LiveOcrEvent(SourceGenerationToken source, long resultSequence = 1) =>
        new(
            new OcrResultSnapshot(
                new OcrExecutionToken(source, Guid.NewGuid(), 1, resultSequence),
                [new TextLine("こんにちは", new NormalizedRect(0, 0, 0.5, 0.2), 0.97)],
                "paddle-ocr",
                "1.0",
                true,
                null),
            DateTimeOffset.UtcNow);

    private static EngineTranslationOutputEvent LiveTranslationEvent(
        Guid profileId, ChannelExecutionToken channel, int stageSequence, int attempt, long streamSequence, string text) =>
        new(
            profileId,
            new TranslationOutput(
                LiveChannel,
                new StageExecutionToken(channel, LiveStage, stageSequence, attempt, streamSequence),
                channel.ImmutableSlotId,
                LiveStage,
                0,
                attempt,
                TranslationStage.Initial,
                text,
                "deepl",
                TimeSpan.FromMilliseconds(120),
                null,
                null,
                false,
                true,
                null,
                null,
                null),
            DateTimeOffset.UtcNow);

    private static TextGeneration Generation(DateTimeOffset capturedAtUtc)
    {
        var source = new SourceGenerationToken(
            Guid.NewGuid(),
            new TargetInstanceId(Guid.NewGuid()),
            CaptureAreaKey.FullTarget,
            new TextTrackId(Guid.NewGuid()),
            1,
            1);
        return new TextGeneration(
            new CaptureTargetId(Guid.NewGuid()),
            source,
            new SourceEventId(Guid.NewGuid()),
            new NormalizedRect(0, 0, 1, 1),
            "old source",
            [new TextLine("old source", new NormalizedRect(0, 0, 1, 1), 1)],
            capturedAtUtc,
            1,
            1);
    }

    private static ProfileDocument WithCloudOcr(ProfileDocument profile, string providerId)
    {
        ProfileTarget target = profile.Targets[0];
        ProfileRegion region = target.Regions[0];
        return profile with
        {
            Targets =
            [
                target with
                {
                    Regions =
                    [
                        region with
                        {
                            Ocr = region.Ocr with
                            {
                                UseCloudOcr = true,
                                CloudConsentPolicyRevision = 1,
                                ProviderId = providerId,
                            },
                        },
                    ],
                },
            ],
        };
    }

    [Fact]
    public async Task Accepted_translation_flows_from_engine_event_through_admission_into_the_hub()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine, _, RuntimeEventHub hub) =
            await BuildWithRuntimeAsync([Window("Notepad")], ct);
        await using (service)
        {
            await service.StartAsync(profileId, ct);

            LiveTranslationReceived? received = null;
            hub.TranslationReceived += (_, payload) => received = payload;

            Guid epoch = Guid.NewGuid();
            SourceGenerationToken source = LiveSource(epoch, generation: 1);
            ChannelExecutionToken channel = new(source, LiveChannel, Guid.NewGuid(), LiveSlot);

            // The translation pipeline only ever runs against a source generation the OCR stream
            // already established; wire the OCR event through first, as the real engine would.
            engine.RaiseOcrResult(LiveOcrEvent(source));
            engine.RaiseTranslationOutput(
                LiveTranslationEvent(profileId, channel, stageSequence: 1, attempt: 1, streamSequence: 1, "Hello"));

            Assert.NotNull(received);
            Assert.Equal("Hello", received!.Text);
            Assert.Equal(profileId, received.ProfileId);
            Assert.Equal(epoch, received.RuntimeEpoch);
            Assert.Equal(LiveTarget, received.TargetInstanceId);
            Assert.Equal(LiveTrack, received.TextTrackId);
            Assert.Equal(channel.ChannelRunId, received.ChannelRunId);
            Assert.Equal(0, hub.TotalAdmissionRejectedCount);

            IReadOnlyList<RuntimeHubEvent> snapshot = hub.Snapshot();
            Assert.Equal(2, snapshot.Count);
            Assert.Equal(RuntimeHubEventKind.OcrRecognized, snapshot[0].Kind);
            Assert.Equal(RuntimeHubEventKind.TranslationReceived, snapshot[1].Kind);
        }
    }

    [Fact]
    public async Task Stale_translation_from_a_superseded_generation_is_rejected_and_counted_not_published()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine, _, RuntimeEventHub hub) =
            await BuildWithRuntimeAsync([Window("Notepad")], ct);
        await using (service)
        {
            await service.StartAsync(profileId, ct);

            var receivedTranslations = new List<LiveTranslationReceived>();
            hub.TranslationReceived += (_, payload) => receivedTranslations.Add(payload);

            Guid epoch = Guid.NewGuid();
            SourceGenerationToken oldSource = LiveSource(epoch, generation: 1);
            ChannelExecutionToken oldChannel = new(oldSource, LiveChannel, Guid.NewGuid(), LiveSlot);

            engine.RaiseOcrResult(LiveOcrEvent(oldSource));
            engine.RaiseTranslationOutput(
                LiveTranslationEvent(profileId, oldChannel, stageSequence: 1, attempt: 1, streamSequence: 1, "Hello"));

            // A newer source generation supersedes the old one in RuntimeStateStore.
            SourceGenerationToken newSource = LiveSource(epoch, generation: 2);
            engine.RaiseOcrResult(LiveOcrEvent(newSource, resultSequence: 2));

            // A late translation result still referencing the superseded generation must be rejected,
            // not published, and counted.
            engine.RaiseTranslationOutput(
                LiveTranslationEvent(profileId, oldChannel, stageSequence: 1, attempt: 1, streamSequence: 2, "Late"));

            Assert.Single(receivedTranslations);
            Assert.Equal("Hello", receivedTranslations[0].Text);
            Assert.Equal(
                1,
                hub.GetAdmissionRejectedCount(RuntimeStateAdmission.RejectedStaleSourceGeneration));
            Assert.Equal(1, hub.TotalAdmissionRejectedCount);

            // Only the two accepted events (OCR gen1, translation gen1) plus the accepted OCR gen2
            // reach the ring buffer; the rejected late translation does not.
            Assert.Equal(3, hub.Snapshot().Count);
        }
    }

    [Fact]
    public async Task Epoch_advance_on_restart_rejects_prior_run_tokens()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RealRuntimeControlService service, Guid profileId, ScriptedEngine engine, RuntimeStateStore runtimeState, RuntimeEventHub hub) =
            await BuildWithRuntimeAsync([Window("Notepad")], ct);
        await using (service)
        {
            await service.StartAsync(profileId, ct);

            Guid firstRunEpoch = Guid.NewGuid();
            SourceGenerationToken firstRunSource = LiveSource(firstRunEpoch, generation: 1);
            engine.RaiseOcrResult(LiveOcrEvent(firstRunSource));
            Assert.Equal(firstRunEpoch, runtimeState.CurrentEpoch);
            Assert.Equal(0, hub.TotalAdmissionRejectedCount);

            // Simulate an EngineHost restart: stop, then start again. RealRuntimeControlService
            // re-subscribes the (scripted) engine and arms a pending epoch advance for the new run.
            await service.StopAsync(ct);
            await service.StartAsync(profileId, ct);

            Guid secondRunEpoch = Guid.NewGuid();
            SourceGenerationToken secondRunSource = LiveSource(secondRunEpoch, generation: 1);
            engine.RaiseOcrResult(LiveOcrEvent(secondRunSource));
            Assert.Equal(secondRunEpoch, runtimeState.CurrentEpoch);

            // A late result still carrying the first run's epoch must now be rejected as stale, even
            // though its own generation number was never before observed in the new epoch.
            engine.RaiseOcrResult(LiveOcrEvent(LiveSource(firstRunEpoch, generation: 2)));
            Assert.Equal(
                1,
                hub.GetAdmissionRejectedCount(RuntimeStateAdmission.RejectedStaleSourceGeneration));
        }
    }

    private sealed class ScriptedCaptureProbe(IReadOnlyList<CaptureProbeTarget> targets) : ICaptureProbe
    {
        public ValueTask<CaptureProbeResult> ProbeAsync(
            CaptureProbeRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new CaptureProbeResult(targets));
    }

    private sealed class InMemoryCredentialStore : IBoundCredentialStore
    {
        private readonly Dictionary<string, (string Secret, CredentialBinding Binding)> _store = [];

        public ValueTask WriteAsync(
            string reference, string secret, CredentialBinding binding, CancellationToken cancellationToken)
        {
            _store[reference] = (secret, binding);
            return ValueTask.CompletedTask;
        }

        public ValueTask<string?> ReadAsync(
            string reference, CredentialBinding expectedBinding, CancellationToken cancellationToken) =>
            ValueTask.FromResult(_store.TryGetValue(reference, out var entry) ? entry.Secret : null);

        public ValueTask DeleteAsync(string reference, CancellationToken cancellationToken)
        {
            _store.Remove(reference);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Deterministic engine double that mirrors the real facade's event ordering.</summary>
    private sealed class ScriptedEngine :
        IEngineRuntime,
        ITargetScopedEngineRuntime,
        IHotConfigurableEngineRuntime,
        ITranslationGroupReplayResultSource
    {
        private readonly List<TargetSnapshot> _snapshots = [];

        public RuntimeProfileBinding? Binding { get; set; }

        public bool FailStart { get; set; }
        public bool FailStop { get; set; }
        public bool FailHotApply { get; set; }
        public RuntimeVisibleReplayResult? LastTranslationGroupReplay { get; set; }

        public bool Paused { get; private set; }
        public int ManualOcrRequests { get; private set; }
        public List<TargetInstanceId> PausedTargets { get; } = [];
        public List<TargetInstanceId> HiddenTargets { get; } = [];
        public List<RuntimeManualOcrRequest> ScopedManualOcrRequests { get; } = [];

        public bool Disposed { get; private set; }

        public EngineRuntimeStatus Status { get; private set; } = EngineRuntimeStatus.Stopped;

        public IReadOnlyList<TargetSnapshot> TargetSnapshots => _snapshots;

        public event EventHandler<EngineRuntimeStatusChange>? StatusChanged;

        public event EventHandler<EngineTargetSnapshotEvent>? TargetsChanged;

        public event EventHandler<EngineOcrResultEvent>? OcrResultReceived;

        public event EventHandler<EngineTranslationOutputEvent>? TranslationOutputReceived;

        public event EventHandler<EngineBudgetEvent>? BudgetUpdated;

        public event EventHandler<EngineDiagnostic>? DiagnosticRaised;

        public ValueTask StartAsync(CancellationToken cancellationToken)
        {
            Transition(EngineRuntimeStatus.Locating);
            if (FailStart)
            {
                Status = EngineRuntimeStatus.ExecutableNotFound;
                StatusChanged?.Invoke(this, new EngineRuntimeStatusChange(
                    EngineRuntimeStatus.ExecutableNotFound,
                    DateTimeOffset.UtcNow,
                    "engine.runtime.executableNotFound",
                    [@"C:\probed\EngineHost.exe"]));
                throw new InvalidOperationException("engine.runtime.executableNotFound");
            }
            Transition(EngineRuntimeStatus.Starting);
            foreach (RuntimeTargetBinding target in Binding?.Targets ?? [])
            {
                _snapshots.Add(new TargetSnapshot(
                    target.TargetInstanceId,
                    new CaptureTargetId(target.ProfileTarget.TargetId),
                    TargetLifecycleState.Running,
                    target.TargetPixelWidth,
                    target.TargetPixelHeight,
                    96));
            }
            Transition(EngineRuntimeStatus.Running);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            Transition(EngineRuntimeStatus.Stopping);
            _snapshots.Clear();
            if (FailStop) throw new InvalidOperationException("scripted.stopFailed");
            Transition(EngineRuntimeStatus.Stopped);
            return ValueTask.CompletedTask;
        }

        public ValueTask PauseAllAsync(CancellationToken cancellationToken)
        {
            Paused = true;
            PausedTargets.Clear();
            PausedTargets.AddRange(
                Binding?.Targets.Select(target => target.TargetInstanceId) ?? []);
            return ValueTask.CompletedTask;
        }

        public ValueTask ResumeAllAsync(CancellationToken cancellationToken)
        {
            Paused = false;
            PausedTargets.Clear();
            return ValueTask.CompletedTask;
        }

        public ValueTask SetOverlayVisibleAsync(bool visible, CancellationToken cancellationToken)
        {
            HiddenTargets.Clear();
            if (!visible)
            {
                HiddenTargets.AddRange(
                    Binding?.Targets.Select(target => target.TargetInstanceId) ?? []);
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask RequestManualOcrAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ManualOcrRequests++;
            return ValueTask.CompletedTask;
        }

        public ValueTask SetTargetsPausedAsync(
            IReadOnlyCollection<TargetInstanceId> targetInstanceIds,
            bool paused,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (TargetInstanceId target in targetInstanceIds)
            {
                if (paused)
                {
                    if (!PausedTargets.Contains(target)) PausedTargets.Add(target);
                }
                else
                {
                    PausedTargets.Remove(target);
                }
            }
            Paused = Binding is { } binding &&
                binding.Targets.All(target => PausedTargets.Contains(target.TargetInstanceId));
            return ValueTask.CompletedTask;
        }

        public ValueTask SetTargetsOverlayVisibleAsync(
            IReadOnlyCollection<TargetInstanceId> targetInstanceIds,
            bool visible,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (TargetInstanceId target in targetInstanceIds)
            {
                if (visible)
                {
                    HiddenTargets.Remove(target);
                }
                else if (!HiddenTargets.Contains(target))
                {
                    HiddenTargets.Add(target);
                }
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask RequestManualOcrAsync(
            RuntimeManualOcrRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScopedManualOcrRequests.Add(request);
            return ValueTask.CompletedTask;
        }

        public ValueTask ApplyProfileAsync(
            RuntimeProfileBinding binding,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailHotApply)
            {
                throw new InvalidOperationException("scripted.hotApplyFailed");
            }
            Binding = binding;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        /// <summary>Test seam: reports the target's window as closed, as the engine does.</summary>
        public void RaiseTargetClosed(RuntimeTargetBinding target) =>
            TargetsChanged?.Invoke(this, new EngineTargetSnapshotEvent(new TargetLifecycleEvent(
                new TargetSnapshot(
                    target.TargetInstanceId,
                    new CaptureTargetId(target.ProfileTarget.TargetId),
                    TargetLifecycleState.Closed,
                    target.TargetPixelWidth,
                    target.TargetPixelHeight,
                    96),
                LifecycleSequence: 2,
                DateTimeOffset.UtcNow,
                ErrorCode: null)));

        /// <summary>Test seam: raises OcrResultReceived exactly as the real engine would.</summary>
        public void RaiseOcrResult(EngineOcrResultEvent ocrEvent) =>
            OcrResultReceived?.Invoke(this, ocrEvent);

        /// <summary>Test seam: raises TranslationOutputReceived exactly as the real engine would.</summary>
        public void RaiseTranslationOutput(EngineTranslationOutputEvent translationEvent) =>
            TranslationOutputReceived?.Invoke(this, translationEvent);

        private void Transition(EngineRuntimeStatus status)
        {
            Status = status;
            StatusChanged?.Invoke(this, new EngineRuntimeStatusChange(status, DateTimeOffset.UtcNow));
            // Touch the unused events so the compiler treats the interface as fully implemented.
            _ = TargetsChanged;
            _ = OcrResultReceived;
            _ = TranslationOutputReceived;
            _ = BudgetUpdated;
            _ = DiagnosticRaised;
        }
    }
}
