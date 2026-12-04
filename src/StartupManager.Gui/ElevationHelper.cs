using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using StartupManager.Core;
using StartupManager.Core.Models;

namespace StartupManager.Gui;

/// <summary>
/// 按需提权：当启动项位于 HKLM / 公共启动文件夹时，用 runas 拉起自身进程，
/// 只执行一次启用/禁用或一批批量操作，避免让整个 GUI 长期以管理员身份运行。
/// </summary>
internal static class ElevationHelper
{
    public const string ApplyToggleArg = "--apply-toggle";
    public const string ApplyBatchArg = "--apply-batch";

    public static bool IsElevated => StartupService.IsAdministrator();

    public static bool IsApplyCommand(string arg) =>
        arg.Equals(ApplyToggleArg, StringComparison.OrdinalIgnoreCase) ||
        arg.Equals(ApplyBatchArg, StringComparison.OrdinalIgnoreCase);

    public static bool RequiresElevation(EntryLocation location) => location is
        EntryLocation.LocalMachineRun or
        EntryLocation.LocalMachineRun32 or
        EntryLocation.LocalMachineRunOnce or
        EntryLocation.LocalMachineRunOnce32 or
        EntryLocation.CommonStartupFolder;

    /// <summary>拉起管理员进程执行一次启用/禁用，并等待结果。</summary>
    public static ElevationResult SetEnabledElevated(StartupEntry entry, bool enabled)
    {
        var resultFile = NewTempFile("toggle");
        var nameBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(entry.Name));
        var arguments =
            $"{ApplyToggleArg} --location {entry.Location} --name {nameBase64} " +
            $"--enabled {(enabled ? "true" : "false")} --result \"{resultFile}\"";
        return RunElevated(arguments, resultFile);
    }

    /// <summary>批量启用/禁用：只弹一次 UAC。</summary>
    public static ElevationResult SetEnabledBatchElevated(
        IReadOnlyList<StartupEntry> entries, bool enabled)
        => RunBatch(entries.Select(e => new BatchOperation
        {
            Name = e.Name,
            Location = e.Location,
            Enabled = enabled,
            Remove = false,
        }).ToList());

    /// <summary>批量删除：只弹一次 UAC。</summary>
    public static ElevationResult RemoveBatchElevated(IReadOnlyList<StartupEntry> entries)
        => RunBatch(entries.Select(e => new BatchOperation
        {
            Name = e.Name,
            Location = e.Location,
            Enabled = false,
            Remove = true,
        }).ToList());

    /// <summary>管理员子进程入口。</summary>
    public static int Apply(string[] args)
    {
        return args[0].Equals(ApplyBatchArg, StringComparison.OrdinalIgnoreCase)
            ? ApplyBatch(args)
            : ApplyToggle(args);
    }

    private static ElevationResult RunBatch(IReadOnlyList<BatchOperation> operations)
    {
        if (operations.Count == 0) return new ElevationResult(true, false, null);

        var requestFile = NewTempFile("batch");
        var resultFile = NewTempFile("batch-result");
        try
        {
            File.WriteAllText(requestFile, JsonSerializer.Serialize(operations));
        }
        catch (Exception ex)
        {
            return new ElevationResult(false, false, $"无法写入批量请求：{ex.Message}");
        }

        try
        {
            var arguments =
                $"{ApplyBatchArg} --request \"{requestFile}\" --result \"{resultFile}\"";
            return RunElevated(arguments, resultFile);
        }
        finally
        {
            try { File.Delete(requestFile); } catch { }
        }
    }

    private static ElevationResult RunElevated(string arguments, string resultFile)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            return new ElevationResult(false, false, "无法定位当前程序路径。");

        var psi = new ProcessStartInfo
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        // 开发环境由 dotnet.exe 宿主拉起时，需要把应用程序集作为第一个参数。
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var dll = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(dll))
                return new ElevationResult(false, false, "无法定位应用程序集。");
            psi.FileName = exe;
            psi.Arguments = $"\"{dll}\" {arguments}";
        }
        else
        {
            psi.FileName = exe;
            psi.Arguments = arguments;
        }

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
                return new ElevationResult(false, false, "无法启动管理员进程。");

            process.WaitForExit();

            var error = ReadAndDelete(resultFile);
            if (process.ExitCode == 0)
                return new ElevationResult(true, false, null);
            if (process.ExitCode == 1223)
                return new ElevationResult(false, true, "已取消管理员授权。");

            return new ElevationResult(false, false,
                string.IsNullOrWhiteSpace(error)
                    ? $"管理员操作失败（退出码 {process.ExitCode}）。"
                    : error);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED：用户点了“否”。
            return new ElevationResult(false, true, "已取消管理员授权。");
        }
        catch (Exception ex)
        {
            return new ElevationResult(false, false, $"无法请求管理员权限：{ex.Message}");
        }
    }

    private static int ApplyToggle(string[] args)
    {
        var resultPath = GetArg(args, "--result");
        try
        {
            var locationText = GetArg(args, "--location");
            var nameBase64 = GetArg(args, "--name");
            var enabledText = GetArg(args, "--enabled");

            if (!Enum.TryParse<EntryLocation>(locationText, out var location))
            {
                WriteResult(resultPath, "无效的启动位置。");
                return 2;
            }

            if (string.IsNullOrEmpty(nameBase64))
            {
                WriteResult(resultPath, "缺少启动项名称。");
                return 3;
            }

            var name = Encoding.UTF8.GetString(Convert.FromBase64String(nameBase64));
            var enabled = string.Equals(enabledText, "true", StringComparison.OrdinalIgnoreCase);

            var service = new StartupService();
            var entry = FindEntry(service, location, name);
            if (entry is null)
            {
                WriteResult(resultPath, $"找不到启动项：{name}");
                return 4;
            }

            service.SetEnabled(entry, enabled);
            return 0;
        }
        catch (Exception ex)
        {
            WriteResult(resultPath, ex.Message);
            return 5;
        }
    }

    private static int ApplyBatch(string[] args)
    {
        var resultPath = GetArg(args, "--result");
        var requestPath = GetArg(args, "--request");
        try
        {
            if (string.IsNullOrEmpty(requestPath) || !File.Exists(requestPath))
            {
                WriteResult(resultPath, "缺少批量请求文件。");
                return 2;
            }

            var operations = JsonSerializer.Deserialize<List<BatchOperation>>(
                File.ReadAllText(requestPath)) ?? new();
            var service = new StartupService();
            var errors = new List<string>();
            var done = 0;

            foreach (var op in operations)
            {
                try
                {
                    var entry = FindEntry(service, op.Location, op.Name);
                    if (entry is null)
                    {
                        errors.Add($"找不到启动项：{op.Name}");
                        continue;
                    }

                    if (op.Remove)
                        service.Remove(entry);
                    else
                        service.SetEnabled(entry, op.Enabled);

                    done++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{op.Name}：{ex.Message}");
                }
            }

            if (errors.Count == 0) return 0;

            WriteResult(resultPath,
                $"成功 {done} 项，失败 {errors.Count} 项：\n" + string.Join("\n", errors));
            return 6;
        }
        catch (Exception ex)
        {
            WriteResult(resultPath, ex.Message);
            return 5;
        }
    }

    private static StartupEntry? FindEntry(
        StartupService service, EntryLocation location, string name)
    {
        var provider = service.Providers.FirstOrDefault(p => p.Location == location);
        return provider?.Enumerate().FirstOrDefault(e =>
            string.Equals(e.Name, name, StringComparison.Ordinal));
    }

    private static string NewTempFile(string kind) =>
        Path.Combine(Path.GetTempPath(), $"startupmanager-{kind}-{Guid.NewGuid():N}.tmp");

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static string? ReadAndDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            File.Delete(path);
            return text;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteResult(string? path, string text)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { File.WriteAllText(path, text); } catch { /* 子进程即将退出，无法再补救 */ }
    }

    public sealed class BatchOperation
    {
        public string Name { get; set; } = "";
        public EntryLocation Location { get; set; }
        public bool Enabled { get; set; }
        public bool Remove { get; set; }
    }
}

internal readonly record struct ElevationResult(bool Success, bool Cancelled, string? Error);