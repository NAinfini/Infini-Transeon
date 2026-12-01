using InfiniTranseon.App.Bridge;
using InfiniTranseon.App.Composition;
using InfiniTranseon.App.Presentation.Services;
using InfiniTranseon.Contracts.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace InfiniTranseon.App.Tests;

public sealed class BootstrapTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "it-bootstrap-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private ServiceProvider Build() => PresentationComposition.BuildReal(new AppDataOptions(_root), key => key);

    /// <summary>
    /// The production graph is all real implementations: it must validate and hand the UI bridge
    /// every service it maps onto, so a missing registration fails here instead of at startup.
    /// </summary>
    [Fact]
    public async Task Production_composition_supplies_the_bridge()
    {
        // The runtime control service is only async-disposable, as when the app shuts down.
        await using ServiceProvider provider = Build();
        Assert.NotNull(provider.GetRequiredService<AppBridgeServices>());
    }

    [Fact]
    public void Capabilities_service_exposes_protocol_ceilings()
    {
        using ServiceProvider provider = Build();
        var capabilities = provider.GetRequiredService<RuntimeCapabilitiesService>();

        Assert.Equal(RuntimeCapabilities.VersionOne.MaxTargets, capabilities.Capabilities.MaxTargets);
        Assert.Equal(
            RuntimeCapabilities.VersionOne.MaxTranslationChannelsPerRegion,
            capabilities.Capabilities.MaxTranslationChannelsPerRegion);
        Assert.Null(capabilities.LatestBudget);
        Assert.Equal(0, capabilities.ReconnectRevision);
    }

    [Fact]
    public void Capabilities_service_tracks_reconnect_revision_and_budget()
    {
        var service = new Presentation.Services.RuntimeCapabilitiesService();
        Guid epoch = Guid.NewGuid();
        var budget = new RuntimeBudgetSnapshot(
            RuntimeProtocol.CurrentVersion,
            epoch,
            [new RuntimeBudgetPool("gpu", 100, 10, 0)]);
        var reconnect = new RuntimeReconnectSnapshot(
            epoch,
            profileRevision: 1,
            policyRevision: 1,
            targets: [],
            capabilities: RuntimeCapabilities.VersionOne,
            budget: budget);

        service.ApplyReconnect(reconnect);

        Assert.Equal(1, service.ReconnectRevision);
        Assert.Same(budget, service.LatestBudget);
    }
}
