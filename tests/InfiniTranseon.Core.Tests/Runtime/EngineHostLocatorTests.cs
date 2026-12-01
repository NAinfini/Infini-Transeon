using InfiniTranseon.Core.Runtime;

namespace InfiniTranseon.Core.Tests.Runtime;

public sealed class EngineHostLocatorTests
{
    private const string Base = @"C:\app";
    private static DateTime NoTimestamps(string path) => DateTime.MinValue;

    [Fact]
    public void PrefersExecutableAlongsideEntryAssembly()
    {
        string alongside = Path.Combine(Base, EngineHostLocator.ExecutableFileName);
        EngineHostLocateResult result = EngineHostLocator.Locate(
            Base, environmentOverride: @"C:\override", fileExists: path =>
                string.Equals(path, alongside, StringComparison.OrdinalIgnoreCase), NoTimestamps);

        Assert.True(result.Found);
        Assert.Equal(alongside, result.ExecutablePath);
        Assert.Equal(alongside, Assert.Single(result.SearchedPaths));
    }

    [Fact]
    public void FallsBackToEnvironmentOverrideDirectory()
    {
        string overrideDirectory = @"C:\custom\engine";
        string overrideExecutable = Path.Combine(
            overrideDirectory, EngineHostLocator.ExecutableFileName);
        EngineHostLocateResult result = EngineHostLocator.Locate(
            Base, overrideDirectory, path =>
                string.Equals(path, overrideExecutable, StringComparison.OrdinalIgnoreCase), NoTimestamps);

        Assert.True(result.Found);
        Assert.Equal(overrideExecutable, result.ExecutablePath);
    }

    [Fact]
    public void AcceptsEnvironmentOverridePointingAtExecutableFile()
    {
        string overrideExecutable = @"C:\custom\host.exe";
        EngineHostLocateResult result = EngineHostLocator.Locate(
            Base, overrideExecutable, path =>
                string.Equals(path, overrideExecutable, StringComparison.OrdinalIgnoreCase), NoTimestamps);

        Assert.True(result.Found);
        Assert.Equal(overrideExecutable, result.ExecutablePath);
    }

    [Fact]
    public void DeveloperBuildTreeUsesTheMostRecentlyWrittenConfiguration()
    {
        string presets = Path.Combine(Base, "CMakePresets.json");
        string Build(string configuration) => Path.Combine(
            Base, "artifacts", "cmake", "windows-x64",
            "src", "InfiniTranseon.EngineHost", configuration, EngineHostLocator.ExecutableFileName);
        // A months-old Debug build is probed first but must not shadow the fresh Release build.
        var written = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
        {
            [Build("Debug")] = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            [Build("Release")] = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        EngineHostLocateResult result = EngineHostLocator.Locate(
            Base,
            environmentOverride: null,
            fileExists: path => written.ContainsKey(path) ||
                string.Equals(path, presets, StringComparison.OrdinalIgnoreCase),
            lastWriteTimeUtc: path => written[path]);

        Assert.Equal(Build("Release"), result.ExecutablePath);
        Assert.Equal("repository:windows-x64/Release", result.Origin);
    }

    [Fact]
    public void ReportsEverySearchedPathWhenNothingIsFound()
    {
        EngineHostLocateResult result = EngineHostLocator.Locate(
            Base, @"C:\override", _ => false, NoTimestamps);

        Assert.False(result.Found);
        Assert.Null(result.ExecutablePath);
        Assert.Contains(
            Path.Combine(Base, EngineHostLocator.ExecutableFileName),
            result.SearchedPaths);
        Assert.Contains(
            Path.Combine(@"C:\override", EngineHostLocator.ExecutableFileName),
            result.SearchedPaths);
    }

    [Fact]
    public void NotFoundExceptionCarriesSearchedPaths()
    {
        string[] searched = [@"C:\a", @"C:\b"];
        var exception = new EngineHostNotFoundException(searched);

        Assert.Equal(searched, exception.SearchedPaths);
        Assert.Equal("engine.runtime.executableNotFound", exception.LocalizationKey);
    }
}
