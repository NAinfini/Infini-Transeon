namespace InfiniTranseon.App.Presentation.Services;

/// <summary>
/// The player-facing half of the startup update prompt, implemented by the UI bridge. Download
/// progress reaches the page through the update service's own snapshot changes.
/// </summary>
public interface IStartupUpdateDialog
{
    /// <summary>Asks whether to update now. True means "Update now".</summary>
    Task<bool> AskAsync(AppUpdateSnapshot update);
}

public enum StartupUpdateOutcome
{
    /// <summary>No newer version (or the check failed; the update service has already logged it).</summary>
    NotOffered,
    /// <summary>The player chose "Not now"; nothing more happens this session.</summary>
    Declined,
    /// <summary>The installer was downloaded and verified and can be launched.</summary>
    ReadyToInstall,
    /// <summary>The approved download or its verification failed.</summary>
    DownloadFailed,
}

public sealed record StartupUpdateResult(
    StartupUpdateOutcome Outcome,
    AppUpdateSnapshot Snapshot);

/// <summary>
/// Startup update decision: check once; when a newer version exists, ask the player; download only
/// after an explicit yes, through the update service's verified path (manifest signature, size and
/// SHA-256 are checked there, not here). UI-free so the decision is testable without a window.
/// </summary>
public sealed class StartupUpdatePrompt(IAppUpdateService updates)
{
    private readonly IAppUpdateService _updates =
        updates ?? throw new ArgumentNullException(nameof(updates));

    public async Task<StartupUpdateResult> RunAsync(
        IStartupUpdateDialog dialog,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        // The service records a failed check in the status log itself, once; a failure leaves the
        // snapshot in Failed and the player is not interrupted.
        await _updates.CheckAsync(
            explicitUserAction: false,
            mainUiVisible: true,
            cancellationToken).ConfigureAwait(true);
        AppUpdateSnapshot available = _updates.Snapshot;
        if (available.Status != AppUpdateStatus.Available ||
            string.IsNullOrWhiteSpace(available.AvailableVersion))
        {
            return new StartupUpdateResult(StartupUpdateOutcome.NotOffered, available);
        }

        if (!await dialog.AskAsync(available).ConfigureAwait(true))
        {
            return new StartupUpdateResult(StartupUpdateOutcome.Declined, available);
        }

        await _updates.DownloadInstallerAsync(userApproved: true, cancellationToken)
            .ConfigureAwait(true);
        AppUpdateSnapshot downloaded = _updates.Snapshot;
        return new StartupUpdateResult(
            downloaded.Status == AppUpdateStatus.ReadyToInstall &&
            !string.IsNullOrWhiteSpace(downloaded.InstallerPath)
                ? StartupUpdateOutcome.ReadyToInstall
                : StartupUpdateOutcome.DownloadFailed,
            downloaded);
    }
}
