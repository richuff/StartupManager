using StartupManager.Core.Models;

namespace StartupManager.Tests;

public class CommandLineTests
{
    [Fact]
    public void Quoted_executable_with_arguments()
    {
        var (exe, args) = StartupEntry.SplitCommandLine(
            "\"C:\\Program Files\\App\\app.exe\" --flag \"a b\"");

        Assert.Equal(@"C:\Program Files\App\app.exe", exe);
        Assert.Equal("--flag \"a b\"", args);
    }

    [Fact]
    public void Unquoted_existing_path_with_spaces_is_not_truncated()
    {
        var dir = TestPaths.NewDir("cmd");
        var exePath = Path.Combine(dir, "my app.exe");
        File.WriteAllText(exePath, "");

        try
        {
            var (exe, args) = StartupEntry.SplitCommandLine($"{exePath} --flag");

            Assert.Equal(exePath, exe);
            Assert.Equal("--flag", args);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Bare_command_keeps_first_token_and_args()
    {
        var (exe, args) = StartupEntry.SplitCommandLine("notepad.exe foo.txt");

        Assert.Equal("notepad.exe", exe);
        Assert.Equal("foo.txt", args);
    }

    [Fact]
    public void Environment_variables_are_expanded()
    {
        var dir = TestPaths.NewDir("env");
        var exePath = Path.Combine(dir, "app.exe");
        File.WriteAllText(exePath, "");
        Environment.SetEnvironmentVariable("SM_TEST_ROOT", dir);

        try
        {
            var (exe, args) = StartupEntry.SplitCommandLine("\"%SM_TEST_ROOT%\\app.exe\" -x");

            Assert.Equal(exePath, exe);
            Assert.Equal("-x", args);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SM_TEST_ROOT", null);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Empty_command_returns_null()
    {
        var (exe, args) = StartupEntry.SplitCommandLine("   ");

        Assert.Null(exe);
        Assert.Null(args);
    }
}