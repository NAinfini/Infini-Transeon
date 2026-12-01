using InfiniTranseon.App.Presentation.Fakes;
using InfiniTranseon.App.Presentation.ViewModels;
using InfiniTranseon.Contracts.Probes;

namespace InfiniTranseon.App.Tests;

public sealed class SetupWizardTranslationTestTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changing_configuration_clears_previous_result_and_ignores_in_flight_reply(bool changeProvider)
    {
        var probe = new DeferredTranslationProbe();
        var viewModel = new SetupWizardViewModel(new FakeCaptureProbe(), new FakeOcrProbe(),
            probe, new FakeSettingsService(), new FakeSecretReferenceService(), new FakeProfileService());
        await viewModel.InitializeAsync(TestContext.Current.CancellationToken);
        viewModel.SelectedProvider = viewModel.Providers.First();
        viewModel.TranslationTestResult = "旧译文";
        viewModel.TranslationTestLatency = TimeSpan.FromSeconds(1);
        void ChangeConfiguration()
        {
            if (changeProvider)
                viewModel.SelectedProvider = viewModel.SelectedProvider! with { Id = Guid.NewGuid().ToString() };
            else
                viewModel.TargetLanguage = viewModel.TargetLanguage == "ja" ? "zh-Hans" : "ja";
        }
        ChangeConfiguration();
        Assert.Empty(viewModel.TranslationTestResult);
        Assert.Equal(TimeSpan.Zero, viewModel.TranslationTestLatency);
        Task pending = viewModel.TestTranslationCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsTranslationTestBusy);
        ChangeConfiguration();
        probe.Completion.SetResult(new TranslationProbeResult("test", "过期回复", TimeSpan.FromSeconds(1), null));
        await pending;
        Assert.Empty(viewModel.TranslationTestResult);
        Assert.Empty(viewModel.TranslationTestError);
        Assert.False(viewModel.IsTranslationTestBusy);
    }

    [Fact]
    public async Task Missing_credentials_disable_the_test_until_configured()
    {
        var viewModel = new SetupWizardViewModel(new FakeCaptureProbe(), new FakeOcrProbe(),
            new RecordingTranslationProbe(), new FakeSettingsService(), new FakeSecretReferenceService(),
            new FakeProfileService());
        await viewModel.InitializeAsync(TestContext.Current.CancellationToken);
        viewModel.SelectedProvider = viewModel.Providers.First() with
        {
            Credentials = [new("test.key", "API key", false)],
        };
        Assert.False(viewModel.TestTranslationCommand.CanExecute(null));
    }

    private sealed class DeferredTranslationProbe : ITranslationProbe
    {
        public TaskCompletionSource<TranslationProbeResult> Completion { get; } = new();
        public ValueTask<TranslationProbeResult> TranslateAsync(TranslationProbeRequest request,
            CancellationToken cancellationToken) => new(Completion.Task);
    }

    [Fact]
    public async Task Connectivity_sample_is_declared_as_english_without_changing_the_ocr_language()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var probe = new RecordingTranslationProbe();
        var viewModel = new SetupWizardViewModel(
            new FakeCaptureProbe(),
            new FakeOcrProbe(),
            probe,
            new FakeSettingsService(),
            new FakeSecretReferenceService(),
            new FakeProfileService());
        await viewModel.InitializeAsync(ct);
        viewModel.SourceLanguage = "ja";
        viewModel.TargetLanguage = "zh-Hans";
        viewModel.SelectedProvider = viewModel.Providers.First();

        await viewModel.TestTranslationCommand.ExecuteAsync(null);

        Assert.NotNull(probe.Request);
        Assert.Equal("Hello, adventurer.", probe.Request.SourceText);
        Assert.Equal("en", probe.Request.SourceLanguage);
        Assert.Equal("zh-Hans", probe.Request.TargetLanguage);
        Assert.Equal(viewModel.SelectedProvider.Id, probe.Request.ProviderId);
        Assert.Equal("ja", viewModel.SourceLanguage);
    }

    private sealed class RecordingTranslationProbe : ITranslationProbe
    {
        public TranslationProbeRequest? Request { get; private set; }

        public ValueTask<TranslationProbeResult> TranslateAsync(
            TranslationProbeRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Request = request;
            return ValueTask.FromResult(new TranslationProbeResult(
                request.ProviderId ?? string.Empty,
                "你好，冒险者。",
                TimeSpan.FromMilliseconds(1),
                ErrorCode: null));
        }
    }
}
