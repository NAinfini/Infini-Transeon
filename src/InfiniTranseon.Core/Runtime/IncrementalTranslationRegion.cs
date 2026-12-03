using InfiniTranseon.Contracts.Runtime;
using InfiniTranseon.Core.Profiles;
using System.Text.RegularExpressions;

namespace InfiniTranseon.Core.Runtime;

/// <summary>Session-scoped exact label cache and recovery state. Profile replacement discards
/// this scope; geometry and dialogue history never form part of a menu label's cache key.</summary>
internal sealed class IncrementalTranslationRegion(TextGeneration latest, bool retainCache)
{
    internal const int CacheCapacity = 2048;
    private sealed record Entry(string Text, int StageIndex, Guid StageId, long Access);
    private sealed record Failure(string Code, DateTimeOffset? RetryAt, int Count);
    private readonly Dictionary<(TranslationChannelId Channel, string Source), Entry> _lines = [];
    private readonly Dictionary<(TranslationChannelId Channel, string Source), Failure> _failures = [];
    private long _access;
    private RuntimeTranslationProgress? _published;
    private DateTimeOffset _providerRetryAt;
    public TextGeneration Latest { get; private set; } = latest;

    public void Update(TextGeneration latest, bool refresh)
    {
        Latest = latest;
        HashSet<string> visible = latest.Lines.Select(line => line.Text).ToHashSet(StringComparer.Ordinal);
        if (!retainCache)
            foreach (var key in _lines.Keys.Where(key => !visible.Contains(key.Source)).ToArray())
                _lines.Remove(key);
        foreach (var key in _lines.Keys.Where(key => visible.Contains(key.Source)).ToArray())
            _lines[key] = _lines[key] with { Access = ++_access };
        foreach (var key in _failures.Keys.Where(key => refresh || !visible.Contains(key.Source)).ToArray())
            _failures.Remove(key);
    }

    public void ClearVisible() => Update(Latest with { SourceText = string.Empty, Lines = [] }, false);

    public bool SharesSceneWith(TextGeneration previous)
    {
        // Counters may update while the menu stays put. A single common Back/Quit label
        // must not keep a largely obsolete page's request ahead of the new page.
        static HashSet<string> Labels(TextGeneration value) => value.Lines.Select(line =>
            Regex.Replace(line.Text, @"\p{N}+", "#")).ToHashSet(StringComparer.Ordinal);
        var before = Labels(previous);
        var after = Labels(Latest);
        return before.Intersect(after).Count() * 2 > Math.Max(before.Count, after.Count);
    }

    public DateTimeOffset? NextWorkAt(IReadOnlyList<TranslationChannelDefinition> channels, DateTimeOffset now)
    {
        DateTimeOffset? next = null;
        foreach (var line in Latest.Lines)
        foreach (var channel in channels)
        {
            var key = (channel.Id, line.Text);
            if (_lines.ContainsKey(key)) continue;
            if (!_failures.TryGetValue(key, out var failure)) return _providerRetryAt > now ? _providerRetryAt : now;
            if (failure.RetryAt is { } retry && (next is null || retry < next)) next = retry;
        }
        return next is { } due && due < _providerRetryAt ? _providerRetryAt : next;
    }

    public TextGeneration? CreateRequest(TextGeneration source, IReadOnlyList<TranslationChannelDefinition> channels, DateTimeOffset now)
    {
        if (now < _providerRetryAt) return null;
        TextLine[] missing = source.Lines
            .Where(line => channels.Any(channel => !_lines.ContainsKey((channel.Id, line.Text)) &&
                (!_failures.TryGetValue((channel.Id, line.Text), out var failure) || failure.RetryAt <= now)))
            .DistinctBy(line => line.Text, StringComparer.Ordinal).Take(32).ToArray();
        if (missing.Length == 0) return null;
        double left = missing.Min(line => line.Bounds.X), top = missing.Min(line => line.Bounds.Y);
        double right = missing.Max(line => line.Bounds.X + line.Bounds.Width);
        double bottom = missing.Max(line => line.Bounds.Y + line.Bounds.Height);
        return source with
        {
            Lines = missing,
            SourceText = string.Join('\n', missing.Select(line => line.Text)),
            SourceBounds = new NormalizedRect(left, top, right - left, bottom - top),
            TranslateLinesIndependently = true,
        };
    }

    public bool Accept(TextGeneration request, TranslationOutput output)
    {
        if (output.SourceLines is { } identified)
        {
            HashSet<string> current = Latest.Lines.Select(line => line.Text).ToHashSet(StringComparer.Ordinal);
            HashSet<int> accepted = identified.Select(line => line.SourceIndex).ToHashSet();
            for (int index = 0; index < request.Lines.Count; index++)
            {
                var key = (output.ChannelId, request.Lines[index].Text);
                if (!accepted.Contains(index) && _lines.TryGetValue(key, out Entry? entry) && entry.StageId == output.StageId)
                    _lines.Remove(key);
            }
            foreach (TranslatedSourceLine line in identified)
            {
                if (line.SourceIndex < 0 || line.SourceIndex >= request.Lines.Count) continue;
                string source = request.Lines[line.SourceIndex].Text;
                if (current.Contains(source))
                    Store(output, source, line.Text);
            }
            return true;
        }
        if (!output.StreamCompleted || output.TerminalErrorCode is not null) return true;
        string[] translated = output.Text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Trim('\r', '\n').Split('\n');
        // A malformed batch cannot safely be paired with the screen's lines.
        if (translated.Length != request.Lines.Count || translated.Any(string.IsNullOrWhiteSpace))
            return false;
        HashSet<string> visible = Latest.Lines.Select(line => line.Text).ToHashSet(StringComparer.Ordinal);
        for (int index = 0; index < translated.Length; index++)
        {
            string source = request.Lines[index].Text;
            if (visible.Contains(source))
                Store(output, source, translated[index]);
        }
        return true;
    }

    private void Store(TranslationOutput output, string source, string text)
    {
        var key = (output.ChannelId, source);
        _lines[key] = new Entry(text, output.StageIndex, output.StageId, ++_access);
        _failures.Remove(key);
        if (_lines.Count > CacheCapacity)
            _lines.Remove(_lines.MinBy(item => item.Value.Access).Key);
    }

    public void Complete(TextGeneration request, IReadOnlyList<TranslationChannelDefinition> channels,
        IReadOnlyList<TranslationOutput> outputs, DateTimeOffset now)
    {
        foreach (var channel in channels)
        {
            var terminal = outputs.LastOrDefault(output => output.ChannelId == channel.Id);
            if (terminal?.RetryAtUtc is { } until && until > _providerRetryAt) _providerRetryAt = until;
            foreach (var line in request.Lines)
            {
                var key = (channel.Id, line.Text);
                if (_lines.ContainsKey(key) || !Latest.Lines.Any(item => item.Text == line.Text)) continue;
                string code = terminal?.TerminalErrorCode ?? "pipeline.translation.lineCountMismatch";
                int count = _failures.GetValueOrDefault(key)?.Count + 1 ?? 1;
                DateTimeOffset? retry = terminal?.RetryAtUtc;
                bool transient = code is "provider.network" or "provider.deadline" or "provider.idleTimeout"
                    or "provider.streamingDisconnect" or "provider.http5xx";
                if (retry is null && transient && count <= 2) retry = now.AddSeconds(count * 3);
                _failures[key] = new Failure(code, retry, count);
            }
        }
    }

    public RuntimeTranslationProgress? Progress(Guid regionId, bool processing, DateTimeOffset now,
        IReadOnlyList<TranslationChannelDefinition> channels)
    {
        int total = Latest.Lines.Count * channels.Count;
        int translated = Latest.Lines.Sum(line => channels.Count(channel => _lines.ContainsKey((channel.Id, line.Text))));
        var next = NextWorkAt(channels, now);
        var phase = total == 0 ? TranslationFlowPhase.Scanning : translated == total ? TranslationFlowPhase.Ready
            : next > now ? TranslationFlowPhase.CoolingDown : processing ? TranslationFlowPhase.Translating
            : next is not null ? TranslationFlowPhase.Queued : TranslationFlowPhase.Failed;
        var progress = new RuntimeTranslationProgress(Latest.SourceToken.RuntimeEpoch, Latest.SourceToken.TargetInstanceId, regionId,
            phase, translated, total, phase == TranslationFlowPhase.CoolingDown ? next : null);
        if (progress == _published) return null;
        return _published = progress;
    }

    public OverlayDesiredState Present(OverlayStateCoordinator coordinator, Guid regionId,
        RuntimeTranslationTarget target, Profiles.ProfileRegion region,
        IReadOnlyList<TranslationChannelDefinition> channels)
    {
        var (bounds, style) = ProfileOverlaySnapshotFactory.Create(region,
            target.TargetPixelWidth, target.TargetPixelHeight, Latest.SourceBounds, target.ReducedMotion);
        var slots = channels.Select(channel =>
        {
            var lines = new List<OverlayTextLine>();
            int stage = 0;
            foreach (TextLine line in Latest.Lines)
            {
                if (!_lines.TryGetValue((channel.Id, line.Text), out Entry? entry)) continue;
                OverlayPixelRect pixels = ProfileOverlaySnapshotFactory.ToPixels(
                    line.Bounds, target.TargetPixelWidth, target.TargetPixelHeight);
                // The translation of a joined paragraph, or of vertical text, is wrapped as a block
                // over the area it replaces. Vertical text is laid out horizontally over its columns
                // (drawn as one line it shrank to the narrow width of the column box): the box counts
                // as about as many lines as it is tall in widths.
                lines.Add(new OverlayTextLine(entry.Text, pixels, line.IsVertical
                    ? Math.Max(2, (int)Math.Round((double)pixels.Height / Math.Max(1, pixels.Width)))
                    : line.LineCount));
                stage = Math.Max(stage, entry.StageIndex);
            }
            return new OverlaySlotSnapshot(channel.DisplaySlot.SlotId, channel.DisplaySlot.Order,
                lines.Count == Latest.Lines.Count ? OverlaySlotState.Success :
                    Latest.Lines.Any(line => _failures.TryGetValue((channel.Id, line.Text), out var failure) &&
                        failure.RetryAt is null) ? OverlaySlotState.Failure : OverlaySlotState.Waiting,
                lines, channel.DisplaySlot.Label) { StageIndex = stage };
        }).ToArray();
        return coordinator.PresentRegion(regionId, Latest.SourceToken, bounds, style, channels, slots);
    }
}
