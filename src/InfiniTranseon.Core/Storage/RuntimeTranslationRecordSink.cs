using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Runtime;

namespace InfiniTranseon.Core.Storage;

public sealed class RuntimeTranslationRecordSink : IRuntimeTranslationRecordSink
{
    private readonly HistoryRepository _history;

    public RuntimeTranslationRecordSink(HistoryRepository history)
    {
        ArgumentNullException.ThrowIfNull(history);
        _history = history;
    }

    public async ValueTask SaveAsync(
        Guid profileId,
        TextGeneration source,
        string regionName,
        IReadOnlyList<TranslationOutput> outputs,
        CancellationToken cancellationToken)
    {
        if (profileId == Guid.Empty)
            throw new ArgumentException("Profile ID cannot be empty.", nameof(profileId));
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(regionName);
        ArgumentNullException.ThrowIfNull(outputs);
        TranslationOutput[] terminal = outputs
            .Where(output => output.StreamCompleted || output.TerminalErrorCode is not null)
            .ToArray();
        var history = new HistoryRecord(
            profileId,
            source.SourceEventId.Value,
            source.CapturedAtUtc,
            source.SourceText,
            terminal.Select(output => new HistoryTranslationResult(
                output.ChannelId.Value,
                output.ProviderId,
                output.Text,
                output.Stage.ToString(),
                output.Latency.TotalMilliseconds,
                output.EstimatedCost,
                output.CostCurrency,
                output.CacheHit,
                output.TerminalErrorCode)).ToArray(),
            regionName);
        await _history.SaveAsync(history, cancellationToken).ConfigureAwait(false);
    }
}
