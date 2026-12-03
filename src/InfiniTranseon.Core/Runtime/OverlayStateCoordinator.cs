using InfiniTranseon.Contracts.Runtime;

namespace InfiniTranseon.Core.Runtime;

public sealed class OverlayStateCoordinator
{
    private sealed class SlotState
    {
        public required TranslationChannelId ChannelId { get; init; }
        public required Guid SlotId { get; init; }
        public required int Order { get; init; }
        public required string Label { get; init; }
        public Guid? ChannelRunId { get; set; }
        public int StageIndex { get; set; }
        public int Attempt { get; set; }
        public long StreamSequence { get; set; }
        public OverlaySlotState State { get; set; } = OverlaySlotState.Waiting;
        public string Text { get; set; } = string.Empty;
        public DateTimeOffset? LastAppliedAtUtc { get; set; }
        public IReadOnlyList<OverlayTextLine>? ResolvedLines { get; set; }
    }

    private sealed class RegionState
    {
        public required Guid RegionId { get; init; }
        public required SourceGenerationToken Source { get; init; }
        public required OverlayPixelRect Bounds { get; init; }
        public required OverlayRegionStyleSnapshot Style { get; init; }

        /// <summary>
        /// The pixels each captured line occupies, in reading order. This is what lets a translation
        /// be drawn over the words it replaces instead of at the top of the region.
        /// </summary>
        public required IReadOnlyList<OverlayPixelRect> SourceLines { get; init; }

        public required Dictionary<TranslationChannelId, SlotState> Slots { get; init; }
    }

    private readonly object _gate = new();
    private readonly Guid _runtimeEpoch;
    private readonly TargetInstanceId _target;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<Guid, RegionState> _regions = [];
    private readonly Dictionary<SourceGenerationToken, Guid> _sourceRegions = [];
    // What a region showed before a profile change, drawn until the region's new state is ready.
    private readonly Dictionary<Guid, OverlayRegionSnapshot> _held = [];
    private long _revision;
    private long _lastAcknowledgedRevision;

    public OverlayStateCoordinator(
        Guid runtimeEpoch,
        TargetInstanceId target,
        TimeProvider? timeProvider = null)
    {
        if (runtimeEpoch == Guid.Empty) throw new ArgumentException("Runtime epoch cannot be empty.", nameof(runtimeEpoch));
        ArgumentNullException.ThrowIfNull(target);
        if (target.Value == Guid.Empty) throw new ArgumentException("Target identity cannot be empty.", nameof(target));
        _runtimeEpoch = runtimeEpoch;
        _target = target;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public long LastAcknowledgedRevision
    {
        get { lock (_gate) return _lastAcknowledgedRevision; }
    }

    public OverlayDesiredState BeginRegion(
        Guid regionId,
        SourceGenerationToken source,
        OverlayPixelRect bounds,
        OverlayRegionStyleSnapshot style,
        IReadOnlyList<OverlayPixelRect> sourceLines,
        IReadOnlyList<TranslationChannelDefinition> channels)
    {
        if (regionId == Guid.Empty) throw new ArgumentException("Region identity cannot be empty.", nameof(regionId));
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(bounds);
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(sourceLines);
        ArgumentNullException.ThrowIfNull(channels);
        if (sourceLines.Any(line => line is null))
            throw new ArgumentException("Captured line bounds cannot be null.", nameof(sourceLines));
        if (source.RuntimeEpoch != _runtimeEpoch || source.TargetInstanceId != _target)
            throw new ArgumentException("Source generation belongs to a different runtime target.", nameof(source));
        if (source.Area.Kind == CaptureAreaKind.UserRegion && source.Area.UserRegionId?.Value != regionId)
            throw new ArgumentException("Source generation belongs to a different profile region.", nameof(source));
        if (channels.Count is < 1 or > 4 ||
            channels.Select(item => item.Id).Distinct().Count() != channels.Count ||
            channels.Select(item => item.DisplaySlot.SlotId).Distinct().Count() != channels.Count ||
            channels.Select(item => item.DisplaySlot.Order).Distinct().Count() != channels.Count)
            throw new ArgumentException("Overlay channels must have unique channel, slot and order identities.", nameof(channels));

        var slots = channels.ToDictionary(
            item => item.Id,
            item => new SlotState
            {
                ChannelId = item.Id,
                SlotId = item.DisplaySlot.SlotId,
                Order = item.DisplaySlot.Order,
                Label = item.DisplaySlot.Label,
            });
        lock (_gate)
        {
            if (_regions.Remove(regionId, out RegionState? previous))
                _sourceRegions.Remove(previous.Source);
            var region = new RegionState
            {
                RegionId = regionId,
                Source = source,
                Bounds = bounds,
                Style = style,
                SourceLines = sourceLines is OverlayPixelRect[] array
                    ? Array.AsReadOnly(array)
                    : Array.AsReadOnly(sourceLines.ToArray()),
                Slots = slots,
            };
            _regions.Add(regionId, region);
            _sourceRegions.Add(source, regionId);
            AdvanceRevision();
            return SnapshotUnsafe();
        }
    }

    public bool RemoveRegion(Guid regionId, out OverlayDesiredState? state)
    {
        lock (_gate)
        {
            bool held = _held.Remove(regionId);
            if (!_regions.Remove(regionId, out RegionState? removed) && !held)
            {
                state = null;
                return false;
            }
            if (removed is not null) _sourceRegions.Remove(removed.Source);
            AdvanceRevision();
            state = SnapshotUnsafe();
            return true;
        }
    }

    internal OverlayDesiredState PresentRegion(Guid regionId, SourceGenerationToken source,
        OverlayPixelRect bounds, OverlayRegionStyleSnapshot style,
        IReadOnlyList<TranslationChannelDefinition> channels, IReadOnlyList<OverlaySlotSnapshot> slots)
    {
        lock (_gate)
        {
            BeginRegion(regionId, source, bounds, style, [], channels);
            foreach (OverlaySlotSnapshot snapshot in slots)
            {
                SlotState slot = _regions[regionId].Slots.Values.Single(slot => slot.SlotId == snapshot.SlotId);
                slot.ResolvedLines = snapshot.Lines;
                slot.State = snapshot.State;
                slot.StageIndex = snapshot.StageIndex;
            }
            return SnapshotUnsafe();
        }
    }

    /// <summary>
    /// Starts a new profile revision without blanking the screen: each region <paramref name="keep"/>
    /// accepts goes on showing what it shows now until its state under the new revision is ready;
    /// the others are removed. A state is returned only when a region was removed.
    /// </summary>
    public bool Hold(Func<Guid, bool> keep, out OverlayDesiredState? state)
    {
        ArgumentNullException.ThrowIfNull(keep);
        lock (_gate)
        {
            Dictionary<Guid, OverlayRegionSnapshot> shown = SnapshotUnsafe().Regions
                .ToDictionary(region => region.RegionId);
            _regions.Clear();
            _sourceRegions.Clear();
            _held.Clear();
            foreach ((Guid regionId, OverlayRegionSnapshot region) in shown)
                if (keep(regionId)) _held.Add(regionId, region);
            if (_held.Count == shown.Count)
            {
                state = null;
                return false;
            }
            AdvanceRevision();
            state = SnapshotUnsafe();
            return true;
        }
    }

    public bool TryApply(TranslationOutput output, out OverlayDesiredState? state)
    {
        ArgumentNullException.ThrowIfNull(output);
        lock (_gate)
        {
            SourceGenerationToken source = output.ExecutionToken.Channel.Source;
            if (!_sourceRegions.TryGetValue(source, out Guid regionId) ||
                !_regions.TryGetValue(regionId, out RegionState? region) ||
                region.Source != source ||
                !region.Slots.TryGetValue(output.ChannelId, out SlotState? slot) ||
                slot.SlotId != output.ImmutableSlotId ||
                output.ExecutionToken.Channel.ImmutableSlotId != slot.SlotId ||
                output.ExecutionToken.Channel.ChannelId != slot.ChannelId)
            {
                state = null;
                return false;
            }

            Guid channelRunId = output.ExecutionToken.Channel.ChannelRunId;
            if (slot.ChannelRunId is Guid currentRun && currentRun != channelRunId)
            {
                state = null;
                return false;
            }
            if (slot.ChannelRunId is null) slot.ChannelRunId = channelRunId;
            int ordering = Compare(output, slot);
            if (ordering <= 0)
            {
                state = null;
                return false;
            }
            slot.StageIndex = output.StageIndex;
            slot.Attempt = output.Attempt;
            slot.StreamSequence = output.ExecutionToken.StreamSequence;
            if (!string.IsNullOrEmpty(output.Text) || output.TerminalErrorCode is null)
                slot.Text = output.Text;
            slot.State = ResolveState(output);
            slot.LastAppliedAtUtc = _timeProvider.GetUtcNow();
            AdvanceRevision();
            state = SnapshotUnsafe();
            return true;
        }
    }

    public TimeSpan GetRefinementDelay(TranslationOutput output, TimeSpan minimumDwell)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (minimumDwell < TimeSpan.Zero || minimumDwell > TimeSpan.FromSeconds(3))
            throw new ArgumentOutOfRangeException(nameof(minimumDwell));
        if (minimumDwell == TimeSpan.Zero || output.Stage != TranslationStage.Refinement)
            return TimeSpan.Zero;
        lock (_gate)
        {
            SourceGenerationToken source = output.ExecutionToken.Channel.Source;
            if (!_sourceRegions.TryGetValue(source, out Guid regionId) ||
                !_regions.TryGetValue(regionId, out RegionState? region) ||
                region.Source != source ||
                !region.Slots.TryGetValue(output.ChannelId, out SlotState? slot) ||
                slot.SlotId != output.ImmutableSlotId ||
                output.ExecutionToken.Channel.ImmutableSlotId != slot.SlotId ||
                output.ExecutionToken.Channel.ChannelId != slot.ChannelId ||
                slot.ChannelRunId != output.ExecutionToken.Channel.ChannelRunId ||
                output.StageIndex <= slot.StageIndex ||
                slot.LastAppliedAtUtc is not DateTimeOffset presentedAt)
                return TimeSpan.Zero;
            TimeSpan elapsed = _timeProvider.GetUtcNow() - presentedAt;
            return elapsed >= minimumDwell ? TimeSpan.Zero : minimumDwell - elapsed;
        }
    }

    public bool TryAcknowledge(RuntimeOverlayAcknowledgement acknowledgement)
    {
        ArgumentNullException.ThrowIfNull(acknowledgement);
        lock (_gate)
        {
            if (acknowledgement.TargetInstanceId != _target ||
                acknowledgement.OverlayRevision <= _lastAcknowledgedRevision ||
                acknowledgement.OverlayRevision > _revision)
                return false;
            _lastAcknowledgedRevision = acknowledgement.OverlayRevision;
            return true;
        }
    }

    public OverlayDesiredState Snapshot()
    {
        lock (_gate) return SnapshotUnsafe();
    }

    /// <summary>The current desired state, or null before the first one was produced.</summary>
    public OverlayDesiredState? SnapshotOrNull()
    {
        lock (_gate) return _revision == 0 ? null : SnapshotUnsafe();
    }

    private void AdvanceRevision() => _revision = checked(_revision + 1);

    private OverlayDesiredState SnapshotUnsafe()
    {
        // A held region gives way once its new state has something other than waiting slots.
        foreach (RegionState region in _regions.Values)
            if (region.Slots.Values.All(slot => slot.State != OverlaySlotState.Waiting))
                _held.Remove(region.RegionId);
        return new(
            _runtimeEpoch,
            _target,
            _revision,
            _regions.Values
                .Where(region => !_held.ContainsKey(region.RegionId))
                .Select(region => new OverlayRegionSnapshot(
                    region.RegionId,
                    region.Bounds,
                    region.Style,
                    SnapshotSlots(region)))
                .Concat(_held.Values)
                .OrderBy(item => item.RegionId)
                .ToArray());
    }

    /// <summary>
    /// Places a slot's translation on the pixels it replaces. A region carrying a single channel
    /// whose translation kept the captured line count has a line-for-line correspondence, so each
    /// translated line is drawn over the line it came from and the screen's layout survives the
    /// translation. Anything else — two channels competing for the same words, or a translation that
    /// merged or split lines — has no such correspondence, and the slot falls back to the horizontal
    /// band it owns inside the region.
    /// </summary>
    private static OverlaySlotSnapshot[] SnapshotSlots(RegionState region)
    {
        SlotState[] ordered = [.. region.Slots.Values.OrderBy(slot => slot.Order)];
        bool lineForLine = ordered.Length == 1 &&
            region.SourceLines.Count is > 0 and
                <= RuntimeOverlayDesiredStatePayloadCodec.MaxLinesPerSlot;
        var snapshots = new OverlaySlotSnapshot[ordered.Length];
        for (int index = 0; index < ordered.Length; index++)
        {
            SlotState slot = ordered[index];
            string[] texts = slot.Text.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Trim('\r', '\n').Split('\n');
            OverlayTextLine[] lines = slot.ResolvedLines is not null
                ? slot.ResolvedLines.ToArray()
                : lineForLine && slot.Text.Length != 0 &&
                    texts.Length == region.SourceLines.Count
                ? [.. texts.Select((text, line) => new OverlayTextLine(text, region.SourceLines[line]))]
                : [new OverlayTextLine(
                    string.Join('\n', texts),
                    Band(region.Bounds, index, ordered.Length),
                    Math.Max(1, region.SourceLines.Count))];
            snapshots[index] = new OverlaySlotSnapshot(
                slot.SlotId, slot.Order, slot.State, lines, slot.Label)
            {
                StageIndex = slot.StageIndex,
            };
        }
        return snapshots;
    }

    private static OverlayPixelRect Band(OverlayPixelRect bounds, int index, int count)
    {
        int top = bounds.Y + (int)((long)bounds.Height * index / count);
        int bottom = bounds.Y + (int)((long)bounds.Height * (index + 1) / count);
        return new OverlayPixelRect(bounds.X, top, bounds.Width, bottom - top);
    }

    private static int Compare(TranslationOutput output, SlotState slot)
    {
        int value = output.StageIndex.CompareTo(slot.StageIndex);
        if (value != 0) return value;
        value = output.Attempt.CompareTo(slot.Attempt);
        if (value != 0) return value;
        return output.ExecutionToken.StreamSequence.CompareTo(slot.StreamSequence);
    }

    private static OverlaySlotState ResolveState(TranslationOutput output)
    {
        if (output.TerminalErrorCode is not null)
        {
            if (output.SupersededReason == "cancelled") return OverlaySlotState.Cancelled;
            if (output.TerminalErrorCode.Contains("timeout", StringComparison.OrdinalIgnoreCase))
                return OverlaySlotState.Timeout;
            return OverlaySlotState.Failure;
        }
        if (!output.StreamCompleted) return OverlaySlotState.Streaming;
        return output.Stage == TranslationStage.Fallback || output.FallbackFromProviderId is not null
            ? OverlaySlotState.Fallback
            : OverlaySlotState.Success;
    }
}
