namespace InfiniTranseon.Core.Runtime;

/// <summary>
/// The folder that holds the application executable. A single-file release extracts its bundled
/// content to a temporary folder, which <see cref="AppContext.BaseDirectory"/> then names; the
/// engine, model worker, native runtime and signed model catalog are shipped beside the executable
/// instead, so they are looked up here.
/// </summary>
public static class InstallDirectory
{
    public static string Path { get; } =
        System.IO.Path.GetDirectoryName(Environment.ProcessPath) is { Length: > 0 } directory
            ? directory
            : AppContext.BaseDirectory;
}
