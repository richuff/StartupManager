using Microsoft.Win32;
using StartupManager.Core.Models;
using StartupManager.Core.Providers;

namespace StartupManager.Tests;

public class RegistryProviderTests
{
    [Fact]
    public void Disable_and_enable_preserve_expand_string_and_unexpanded_text()
    {
        if (!CanWriteTestRoot())
            Assert.Skip("当前执行环境限制了 HKCU 写入，跳过注册表往返测试。");

        var subKey = $@"Software\StartupManagerTests\{Guid.NewGuid():N}";

        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(subKey))
            {
                key.SetValue("EnvApp", @"%TEMP%\env app.exe", RegistryValueKind.ExpandString);
            }

            var provider = new RegistryStartupProvider(
                Registry.CurrentUser, subKey, EntryLocation.CurrentUserRun, isRunOnce: false);

            var entry = Assert.Single(provider.Enumerate(), e => e.Name == "EnvApp");

            provider.SetEnabled(entry, enabled: false);

            var disabledEntry = Assert.Single(
                provider.Enumerate(), e => e.Name == "EnvApp" && !e.Enabled);

            using (var run = Registry.CurrentUser.OpenSubKey(subKey))
            {
                Assert.Null(run!.GetValue("EnvApp"));
            }

            using (var disabled = Registry.CurrentUser.OpenSubKey(subKey + @"\StartupManagerDisabled"))
            {
                Assert.NotNull(disabled);
                Assert.Equal(@"%TEMP%\env app.exe",
                    disabled!.GetValue("EnvApp", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
                Assert.Equal(RegistryValueKind.ExpandString, disabled.GetValueKind("EnvApp"));
            }

            provider.SetEnabled(disabledEntry, enabled: true);

            using (var run = Registry.CurrentUser.OpenSubKey(subKey))
            {
                Assert.Equal(@"%TEMP%\env app.exe",
                    run!.GetValue("EnvApp", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
                Assert.Equal(RegistryValueKind.ExpandString, run.GetValueKind("EnvApp"));
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Enabling_clears_startup_approved_disabled_record()
    {
        if (!CanWriteTestRoot())
            Assert.Skip("当前执行环境限制了 HKCU 写入，跳过注册表往返测试。");

        var subKey = $@"Software\StartupManagerTests\{Guid.NewGuid():N}";
        var approvedSubKey = subKey + @"\StartupApproved";

        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(subKey))
            {
                key.SetValue("ApprovedApp", @"C:\Windows\notepad.exe");
            }

            using (var approved = Registry.CurrentUser.CreateSubKey(approvedSubKey))
            {
                // 0x03 = disabled in Task Manager.
                approved.SetValue("ApprovedApp",
                    new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
                    RegistryValueKind.Binary);
            }

            using var approvedWritable = Registry.CurrentUser.OpenSubKey(approvedSubKey, writable: true);
            var provider = new RegistryStartupProvider(
                Registry.CurrentUser, subKey, EntryLocation.CurrentUserRun,
                isRunOnce: false, startupApprovedKey: approvedWritable);

            var entry = Assert.Single(provider.Enumerate(), e => e.Name == "ApprovedApp");
            Assert.False(entry.Enabled);

            provider.SetEnabled(entry, enabled: true);

            var enabled = Assert.Single(provider.Enumerate(), e => e.Name == "ApprovedApp");
            Assert.True(enabled.Enabled);

            using var check = Registry.CurrentUser.OpenSubKey(approvedSubKey);
            Assert.Null(check!.GetValue("ApprovedApp"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
        }
    }

    private static bool CanWriteTestRoot()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\StartupManagerTests");
            return key is not null;
        }
        catch
        {
            return false;
        }
    }
}