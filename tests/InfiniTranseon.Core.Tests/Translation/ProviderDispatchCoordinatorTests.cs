using System.Diagnostics;
using InfiniTranseon.Contracts.Translation;
using InfiniTranseon.Core.Translation;

namespace InfiniTranseon.Core.Tests.Translation;

public sealed class ProviderDispatchCoordinatorTests
{
    [Fact]
    public async Task WaitingRequestsAcquireSeparateTokensAndCancellationDoesNotLeakConcurrency()
    {
        using var dispatch = new ProviderDispatchCoordinator(new ProviderDispatchLimits(
            GlobalConcurrency: 3, PerProfileConcurrency: 3, PerProviderConcurrency: 3, RequestsPerMinute: 600));
        var profile = Guid.NewGuid();
        var cost = new ProviderCostReservation("characters", 1, null, null);
        var watch = Stopwatch.StartNew();
        async Task<double> Acquire(CancellationToken token)
        {
            await using var lease = await dispatch.AcquireAsync(profile, "provider", cost, token);
            return watch.Elapsed.TotalMilliseconds;
        }
        await Acquire(TestContext.Current.CancellationToken);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var abandoned = Acquire(cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        double[] times = await Task.WhenAll(Acquire(TestContext.Current.CancellationToken), Acquire(TestContext.Current.CancellationToken));
        Array.Sort(times);
        Assert.True(times[0] >= 95, $"First paced request arrived at {times[0]} ms");
        Assert.True(times[1] - times[0] >= 95, $"Waiting requests shared a token: {times[1] - times[0]} ms apart");
    }
}
