using InfiniTranseon.Contracts.Translation;

namespace InfiniTranseon.Core.Translation.Local;

public sealed record LocalWorkerSandboxOptions(
    string HostExecutablePath,
    string? WorkerAssemblyPath,
    string ManagedModelDirectory,
    string SandboxScratchDirectory,
    long MaximumCommittedBytes,
    TimeSpan HandshakeTimeout,
    string AppContainerName = "InfiniTranseon.ModelWorker",
    string OcrModelDirectory = "",
    string VulkanDriver = "")
{
    /// <summary>The package directories the worker reads models from: translator, OCR, or both.</summary>
    public IEnumerable<string> ModelDirectories =>
        new[] { ManagedModelDirectory, OcrModelDirectory }.Where(path => path.Length > 0);

    /// <summary>
    /// The directory the worker actually gets: <see cref="SandboxScratchDirectory"/>'s name, which
    /// joins every package's id and version, replaced by a short hash of it in the same parent. The
    /// joined name alone ran past MAX_PATH under a slightly deep data folder, and the ACL calls the
    /// launcher makes on it accept no longer path (ERROR_INVALID_NAME), even with long paths on.
    /// </summary>
    public string ScratchDirectory
    {
        get
        {
            string requested = Path.TrimEndingDirectorySeparator(Path.GetFullPath(SandboxScratchDirectory));
            byte[] hash = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(requested)));
            return Path.Combine(
                Path.GetDirectoryName(requested) ?? requested,
                Convert.ToHexString(hash, 0, 8).ToLowerInvariant());
        }
    }

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(ManagedModelDirectory);
        ArgumentNullException.ThrowIfNull(OcrModelDirectory);
        if (!ModelDirectories.Any())
            throw new ArgumentException("A local worker needs a translation or an OCR model directory.");
        foreach (string path in ModelDirectories.Prepend(HostExecutablePath).Append(SandboxScratchDirectory))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (!Path.IsPathFullyQualified(path))
                throw new ArgumentException("Local worker paths must be absolute.");
        }
        if (WorkerAssemblyPath is not null && !Path.IsPathFullyQualified(WorkerAssemblyPath))
            throw new ArgumentException("Worker assembly path must be absolute.", nameof(WorkerAssemblyPath));
        ArgumentException.ThrowIfNullOrWhiteSpace(AppContainerName);
        if (AppContainerName.Length > 64 || AppContainerName.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-')))
            throw new ArgumentException("AppContainer name is invalid.", nameof(AppContainerName));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumCommittedBytes, 512L * 1024 * 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            MaximumCommittedBytes, LocalWorkerProtocol.DefaultMaximumCommittedBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(HandshakeTimeout, TimeSpan.FromSeconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(HandshakeTimeout, TimeSpan.FromMinutes(1));
        string scratch = ScratchDirectory;
        string scratchPrefix = scratch.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (string directory in ModelDirectories)
        {
            string modelRoot = Path.GetFullPath(directory);
            string modelPrefix = modelRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (scratch.Equals(modelRoot, StringComparison.OrdinalIgnoreCase) ||
                scratch.StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase) ||
                modelRoot.StartsWith(scratchPrefix, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Sandbox scratch and model directories must not contain each other.");
        }
    }
}
