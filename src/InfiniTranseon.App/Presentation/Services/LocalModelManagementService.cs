using System.Net;
using InfiniTranseon.Contracts.Security;
using InfiniTranseon.Core.Diagnostics;
using InfiniTranseon.Core.Runtime;
using InfiniTranseon.Core.Translation.Local;
using InfiniTranseon.Core.Updates;

namespace InfiniTranseon.App.Presentation.Services;

internal sealed class LocalModelRemovalInProgressException(string message)
    : InvalidOperationException(message);

public enum LocalModelCatalogState
{
    Available,
    Missing,
    Invalid,
}

public enum LocalModelInstallState
{
    NotInstalled,
    Installed,
    RuntimeUnavailable,
    Corrupt,
    Uncatalogued,
}

public sealed record LocalModelPackageView(
    string ModelId,
    string Version,
    string DisplayName,
    string LicenseSpdx,
    string Runtime,
    IReadOnlyList<string> SourceLanguages,
    IReadOnlyList<string> TargetLanguages,
    long DownloadBytes,
    string PackageDirectory,
    LocalModelInstallState State)
{
    public string? Tier { get; init; }
    public bool PrefersGpu { get; init; }
}

public sealed record LocalModelCatalogView(
    LocalModelCatalogState State,
    string? Problem,
    IReadOnlyList<LocalModelPackageView> Packages);

public sealed record LocalModelOperationProgress(
    string ModelId,
    string Version,
    string RelativePath,
    int CompletedFiles,
    int TotalFiles,
    long BytesReceived,
    long TotalBytes);

/// <summary>
/// The subset of model management that callers other than the settings UI need. It exists so a
/// service that maintains packages on the user's behalf can be tested without a signed catalog and
/// a real download; the approval and strict-offline arguments are part of the seam precisely so
/// they cannot be quietly dropped by an implementation that wants to skip them.
/// </summary>
public interface IManagedModelGateway
{
    LocalModelCatalogView GetSnapshot();

    ValueTask<LocalModelPackageView> InstallAsync(
        string modelId,
        string version,
        bool userApproved,
        bool strictOffline,
        IProgress<LocalModelOperationProgress>? progress,
        CancellationToken cancellationToken);

    ValueTask RemoveAsync(
        string modelId,
        string version,
        bool userConfirmed,
        CancellationToken cancellationToken);
}

/// <summary>
/// Concrete application facade over the signed catalog and transactional package installer. It
/// deliberately exposes no automatic install path: the only network-capable method requires the
/// caller to pass explicit approval, and strict-offline mode is forwarded to Core before any
/// HttpClient is created.
/// </summary>
public sealed class LocalModelManagementService : IManagedModelGateway
{
    private const string CatalogFileName = "model-catalog.json";
    private readonly ModelCatalogService _catalogs;
    private readonly ModelPackageService _packages;
    private readonly string _catalogPath;
    private readonly Func<ModelCatalogEntry, bool> _isRuntimeReady;
    private readonly AppStatusLog? _statusLog;
    private readonly ModelUsageTracker? _usage;
    private readonly SemaphoreSlim _mutation = new(1, 1);
    private readonly HashSet<(string ModelId, string Version, string Problem)> _reportedCorrupt = [];

    public LocalModelManagementService(
        ModelCatalogService catalogs,
        ModelPackageService packages,
        string catalogPath,
        Func<ModelCatalogEntry, bool> isRuntimeReady,
        AppStatusLog? statusLog = null,
        ModelUsageTracker? usage = null)
    {
        ArgumentNullException.ThrowIfNull(catalogs);
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogPath);
        ArgumentNullException.ThrowIfNull(isRuntimeReady);
        _catalogs = catalogs;
        _packages = packages;
        _catalogPath = Path.GetFullPath(catalogPath);
        _isRuntimeReady = isRuntimeReady;
        _statusLog = statusLog;
        _usage = usage;
    }

    public static LocalModelManagementService CreateProduction(
        AppDataOptions options,
        AppStatusLog? statusLog = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var catalogs = new ModelCatalogService(
            new SignatureVerifier(ProductionReleaseTrustRoot.Create()),
            new FileSignedSequenceState(
                options.ModelCatalogSequencePath,
                "github:NAinfini/Infini-Transeon:models:win-x64"));
        var usage = new ModelUsageTracker();
        var packages = new ModelPackageService(
            CreateHttpClient,
            options.ModelDirectory,
            beginModelRemoval: usage.BeginRemoval);
        return new LocalModelManagementService(
            catalogs,
            packages,
            Path.Combine(InstallDirectory.Path, CatalogFileName),
            model => LocalModelRuntimeAvailability.IsReady(
                model,
                InstallDirectory.Path),
            statusLog,
            usage);
    }

    /// <summary>
    /// <see cref="GetSnapshot"/> on the thread pool. The first snapshot after a model file changed
    /// reads that file in full to check its SHA-256 (gigabytes for a vision model), so callers on
    /// the UI thread use this one.
    /// </summary>
    public Task<LocalModelCatalogView> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.Run(GetSnapshot, cancellationToken);

    public LocalModelCatalogView GetSnapshot()
    {
        if (!File.Exists(_catalogPath))
        {
            IReadOnlyList<LocalModelPackageView> installed =
                DiscoverUncataloguedPackages(out string? inventoryProblem);
            return new LocalModelCatalogView(
                inventoryProblem is null
                    ? LocalModelCatalogState.Missing
                    : LocalModelCatalogState.Invalid,
                inventoryProblem is null
                    ? "The signed model catalog is not included in this release."
                    : "The signed model catalog is not included in this release. " +
                        inventoryProblem,
                installed);
        }

        try
        {
            VerifiedModelCatalog catalog = LoadCatalog();
            LocalModelPackageView[] catalogPackages = catalog.Models
                .Select(model => ToView(
                    model,
                    ReportCorrupt(_packages.Inspect(
                        catalog,
                        model.ModelId,
                        model.Version,
                        _isRuntimeReady(model)))))
                .ToArray();
            var known = catalogPackages
                .Select(model => (model.ModelId, model.Version))
                .ToHashSet();
            LocalModelPackageView[] packages =
            [
                .. catalogPackages,
                .. _packages.ListManagedPackages()
                    .Where(package => !known.Contains((package.ModelId, package.Version)))
                    .Select(ToUncataloguedView),
            ];
            return new LocalModelCatalogView(
                LocalModelCatalogState.Available,
                catalogPackages.Length == 0
                    ? "The signed model catalog contains no published packages."
                    : null,
                packages);
        }
        catch (Exception exception) when (IsCatalogFailure(exception))
        {
            Record(
                "model.catalog.invalid",
                StatusEventSeverity.Error);
            IReadOnlyList<LocalModelPackageView> installed =
                DiscoverUncataloguedPackages(out string? inventoryProblem);
            return new LocalModelCatalogView(
                LocalModelCatalogState.Invalid,
                $"The signed model catalog could not be verified: {exception.Message}" +
                    (inventoryProblem is null ? string.Empty : $" {inventoryProblem}"),
                installed);
        }
    }

    public IDisposable AcquireUsage(string modelId, string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        return (_usage ?? throw new InvalidOperationException(
            "Local model usage tracking is unavailable in this composition."))
            .Acquire(modelId, version);
    }

    public async ValueTask<LocalModelPackageView> InstallAsync(
        string modelId,
        string version,
        bool userApproved,
        bool strictOffline,
        IProgress<LocalModelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!userApproved)
            throw new InvalidOperationException(
                "Model installation requires explicit user approval.");
        if (strictOffline)
            throw new InvalidOperationException(
                "Model installation is disabled while strict-offline mode is active.");
        await _mutation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            VerifiedModelCatalog catalog = LoadCatalog();
            ModelCatalogEntry model = ResolveModel(catalog, modelId, version);
            Uri origin = model.DownloadOrigins[0];
            Record(
                "model.install.started",
                StatusEventSeverity.Information,
                model);
            var adapter = progress is null
                ? null
                : new DirectProgress<ModelPackageInstallProgress>(value => progress.Report(
                    new LocalModelOperationProgress(
                        value.ModelId,
                        value.Version,
                        value.RelativePath,
                        value.CompletedFiles,
                        value.TotalFiles,
                        value.BytesReceived,
                        value.TotalBytes)));
            ModelPackageSnapshot installed;
            try
            {
                installed = await _packages.InstallAsync(
                    new ModelPackageInstallRequest(
                        catalog,
                        model.ModelId,
                        model.Version,
                        origin,
                        userApproved,
                        strictOffline),
                    _isRuntimeReady(model),
                    adapter,
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Record(
                    "model.install.failed",
                    StatusEventSeverity.Error,
                    model);
                throw;
            }
            Record(
                "model.install.completed",
                StatusEventSeverity.Information,
                model);
            return ToView(model, installed);
        }
        finally
        {
            _mutation.Release();
        }
    }

    public async ValueTask RemoveAsync(
        string modelId,
        string version,
        bool userConfirmed,
        CancellationToken cancellationToken)
    {
        if (!userConfirmed)
            throw new InvalidOperationException(
                "Model removal requires explicit user confirmation.");
        await _mutation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await _packages.RemoveAsync(
                    modelId,
                    version,
                    userConfirmed,
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Record(
                    "model.remove.failed",
                    StatusEventSeverity.Error,
                    modelId,
                    version);
                throw;
            }
            Record(
                "model.remove.completed",
                StatusEventSeverity.Information,
                modelId,
                version);
        }
        finally
        {
            _mutation.Release();
        }
    }

    /// <summary>
    /// Why the installed package <paramref name="modelId"/> <paramref name="version"/> must not be
    /// loaded, or null when its marker and files match its entry in the signed catalog
    /// (<see cref="ModelPackageService.Inspect"/>). <c>catalog</c>: the signed catalog could not be
    /// read or verified; <c>uncatalogued</c>: it has no entry for this package; otherwise the
    /// <see cref="ModelPackageSnapshot.Problem"/> code. A refused package is recorded once.
    /// </summary>
    public string? SignedPackageProblem(string modelId, string version)
    {
        string? problem;
        try
        {
            VerifiedModelCatalog catalog = LoadCatalog();
            problem = catalog.Models.Any(model =>
                    string.Equals(model.ModelId, modelId, StringComparison.Ordinal) &&
                    string.Equals(model.Version, version, StringComparison.Ordinal))
                ? _packages.Inspect(catalog, modelId, version, runtimeReady: true) switch
                {
                    { State: ModelPackageState.Installed } => null,
                    { Problem: { } corrupt } => corrupt,
                    _ => "missing",
                }
                : "uncatalogued";
        }
        catch (Exception exception) when (IsCatalogFailure(exception))
        {
            problem = "catalog";
        }
        if (problem is not null)
            ReportCorrupt(modelId, version, problem);
        return problem;
    }

    /// <summary>Records a damaged package once per package and reason, so the activity feed says why.</summary>
    private ModelPackageSnapshot ReportCorrupt(ModelPackageSnapshot package)
    {
        if (package.Problem is { } problem)
            ReportCorrupt(package.ModelId, package.Version, problem);
        return package;
    }

    private void ReportCorrupt(string modelId, string version, string problem)
    {
        bool first;
        lock (_reportedCorrupt)
            first = _reportedCorrupt.Add((modelId, version, problem));
        if (first)
            Record("model.package.corrupt", StatusEventSeverity.Warning, modelId, version, problem);
    }

    private VerifiedModelCatalog LoadCatalog() =>
        _catalogs.LoadVerified(File.ReadAllBytes(_catalogPath));

    private static ModelCatalogEntry ResolveModel(
        VerifiedModelCatalog catalog,
        string modelId,
        string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        return catalog.Models.SingleOrDefault(model =>
                string.Equals(model.ModelId, modelId, StringComparison.Ordinal) &&
                string.Equals(model.Version, version, StringComparison.Ordinal)) ??
            throw new InvalidDataException("The requested model is absent from the verified catalog.");
    }

    private static LocalModelPackageView ToView(
        ModelCatalogEntry model,
        ModelPackageSnapshot package) =>
        new(
            model.ModelId,
            model.Version,
            string.IsNullOrWhiteSpace(model.DisplayName) ? model.ModelId : model.DisplayName,
            model.LicenseSpdx,
            model.Runtime,
            model.SourceLanguages,
            model.TargetLanguages,
            package.DownloadBytes,
            package.PackageDirectory,
            package.State switch
            {
                ModelPackageState.Installed => LocalModelInstallState.Installed,
                ModelPackageState.RuntimeUnavailable => LocalModelInstallState.RuntimeUnavailable,
                ModelPackageState.Corrupt => LocalModelInstallState.Corrupt,
                _ => LocalModelInstallState.NotInstalled,
            })
        {
            Tier = model.Tier,
            PrefersGpu = model.PrefersGpu,
        };

    private static LocalModelPackageView ToUncataloguedView(ManagedModelPackage package) =>
        new(
            package.ModelId,
            package.Version,
            package.ModelId,
            "Unknown",
            "Unknown",
            [],
            [],
            0,
            package.PackageDirectory,
            LocalModelInstallState.Uncatalogued);

    private IReadOnlyList<LocalModelPackageView> DiscoverUncataloguedPackages(
        out string? problem)
    {
        try
        {
            problem = null;
            return _packages.ListManagedPackages()
                .Select(ToUncataloguedView)
                .ToArray();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Record(
                "model.inventory.invalid",
                StatusEventSeverity.Error);
            problem = $"Installed model inventory could not be inspected: {exception.Message}";
            return [];
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression =
                DecompressionMethods.Brotli |
                DecompressionMethods.Deflate |
                DecompressionMethods.GZip,
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
    }

    private static bool IsCatalogFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException or
            SignatureVerificationException or ArgumentException or OverflowException;

    private void Record(
        string behaviorCode,
        StatusEventSeverity severity,
        ModelCatalogEntry? model = null) =>
        Record(behaviorCode, severity, model?.ModelId, model?.Version);

    private void Record(
        string behaviorCode,
        StatusEventSeverity severity,
        string? modelId,
        string? version,
        string? reason = null)
    {
        var arguments = new Dictionary<string, StatusArgument>();
        if (modelId is not null && version is not null)
        {
            arguments["modelId"] = StatusArgument.Id(modelId);
            arguments["version"] = StatusArgument.Id(version);
        }
        if (reason is not null)
            arguments["reason"] = StatusArgument.Id(reason);
        _statusLog?.Record(new StatusEvent(
            DateTimeOffset.UtcNow,
            "app.model",
            behaviorCode,
            "status.app.model",
            severity,
            arguments));
    }

    private sealed class DirectProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    public sealed class ModelUsageTracker
    {
        private readonly object _sync = new();
        private readonly Dictionary<(string ModelId, string Version), int> _leases = [];
        private readonly HashSet<(string ModelId, string Version)> _removals = [];

        public IDisposable Acquire(string modelId, string version)
        {
            lock (_sync)
            {
                var key = (modelId, version);
                if (_removals.Contains(key))
                    throw new LocalModelRemovalInProgressException(
                        "The model is being removed.");
                _leases[key] = _leases.GetValueOrDefault(key) + 1;
                return new UsageLease(this, key);
            }
        }

        public IDisposable BeginRemoval(string modelId, string version)
        {
            lock (_sync)
            {
                var key = (modelId, version);
                if (_leases.ContainsKey(key))
                    throw new InvalidOperationException("The active model cannot be removed.");
                if (!_removals.Add(key))
                    throw new InvalidOperationException("The model is already being removed.");
                return new RemovalReservation(this, key);
            }
        }

        private void Release((string ModelId, string Version) key)
        {
            lock (_sync)
            {
                if (!_leases.TryGetValue(key, out int count))
                    return;
                if (count == 1)
                    _leases.Remove(key);
                else
                    _leases[key] = count - 1;
            }
        }

        private void EndRemoval((string ModelId, string Version) key)
        {
            lock (_sync)
            {
                _removals.Remove(key);
            }
        }

        private sealed class UsageLease(
            ModelUsageTracker owner,
            (string ModelId, string Version) key) : IDisposable
        {
            private ModelUsageTracker? _owner = owner;

            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(key);
        }

        private sealed class RemovalReservation(
            ModelUsageTracker owner,
            (string ModelId, string Version) key) : IDisposable
        {
            private ModelUsageTracker? _owner = owner;

            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndRemoval(key);
        }
    }
}
