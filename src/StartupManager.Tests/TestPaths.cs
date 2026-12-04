namespace StartupManager.Tests;

internal static class TestPaths
{
    /// <summary>
    /// Test data lives under the build output directory: some CI/agent sandboxes
    /// allow writes there but deny %TEMP%, and bin/ is already ignored by git.
    /// </summary>
    public static string NewDir(string prefix)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "sm-test-data");
        Directory.CreateDirectory(root);
        var dir = Path.Combine(root, $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }
}