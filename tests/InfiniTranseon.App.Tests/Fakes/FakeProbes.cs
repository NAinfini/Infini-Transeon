using InfiniTranseon.Contracts.Probes;
using InfiniTranseon.Contracts.Runtime;

namespace InfiniTranseon.App.Presentation.Fakes;

// Deterministic capture-probe double for App tests; production composition registers only the
// real probe.

public sealed class FakeCaptureProbe : ICaptureProbe
{
    private static readonly IReadOnlyList<CaptureProbeTarget> Targets =
    [
        new(new CaptureTargetId(Guid.Parse("11111111-1111-1111-1111-111111111111")),
            "ELDEN RING™", "Window", 3840, 2160, 144, Capturable: true, ErrorCode: null),
        new(new CaptureTargetId(Guid.Parse("22222222-2222-2222-2222-222222222222")),
            "P5R.exe", "Window", 2560, 1440, 96, Capturable: true, ErrorCode: null),
        new(new CaptureTargetId(Guid.Parse("33333333-3333-3333-3333-333333333333")),
            "Display 2", "Display", 1920, 1080, 96, Capturable: true, ErrorCode: null),
    ];

    public ValueTask<CaptureProbeResult> ProbeAsync(
        CaptureProbeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<CaptureProbeTarget> matches = string.IsNullOrWhiteSpace(request.NameFilter)
            ? Targets
            : Targets.Where(target => target.DisplayName.Contains(
                request.NameFilter, StringComparison.OrdinalIgnoreCase)).ToArray();
        return ValueTask.FromResult(new CaptureProbeResult(matches));
    }
}
