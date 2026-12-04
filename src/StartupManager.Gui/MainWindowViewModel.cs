using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using StartupManager.Core;
using StartupManager.Core.Models;
using StartupManager.Gui.Dialogs;

namespace StartupManager.Gui;

/// <summary>
/// MVVM-ish view model. We keep it dependency-free (no external MVVM package)
/// with plain INotifyPropertyChanged + ObservableCollection.
/// </summary>
public class MainWindowViewModel : INotifyPropertyChanged
{
    private readonly StartupService _service;
    private string _status = "";
    private bool _isBusy;
    private bool _delayedSelfStarterOn;
    private int _refreshVersion;

    // Source collection (unsorted / unfiltered). The grid binds to EntriesView.
    private readonly ObservableCollection<StartupEntry> _allEntries = new();
    public ICollectionView EntriesView { get; }
    public ObservableCollection<StartupEntry> DelayedEntries { get; } = new();
    public ObservableCollection<string> Locations { get; } = new();
    public ObservableCollection<string> LocationFilters { get; } = new();
    public ObservableCollection<string> EnabledFilters { get; } = new() { "全部", "已启用", "已禁用" };

    // ---- sort / filter state ----
    private string _sortColumn = "Name";
    private ListSortDirection _sortDir = ListSortDirection.Ascending;
    private string _filterText = "";
    private string _filterLocation = "全部";
    private string _filterEnabled = "全部";

    public string SortColumn
    {
        get => _sortColumn;
        set { _sortColumn = value; OnPropertyChanged(); ApplySort(); }
    }

    public ListSortDirection SortDir
    {
        get => _sortDir;
        set { _sortDir = value; OnPropertyChanged(); ApplySort(); }
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            _filterText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActiveFilter));
            ApplyFilter();
        }
    }

    public string FilterLocation
    {
        get => _filterLocation;
        set
        {
            _filterLocation = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActiveFilter));
            ApplyFilter();
            EntriesVisualRefreshRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    public string FilterEnabled
    {
        get => _filterEnabled;
        set
        {
            _filterEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActiveFilter));
            ApplyFilter();
            EntriesVisualRefreshRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool HasActiveFilter =>
        !string.IsNullOrWhiteSpace(_filterText) ||
        _filterLocation != "全部" ||
        _filterEnabled != "全部";

    public void ClearFilters()
    {
        FilterText = "";
        FilterLocation = "全部";
        FilterEnabled = "全部";
    }

    public int VisibleCount => EntriesView.Cast<object>().Count();

    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set { _isBusy = value; OnPropertyChanged(); }
    }

    public bool IsAdmin => StartupService.IsAdministrator();

    public bool HasDelayedEntries => DelayedEntries.Count > 0;

    /// <summary>Raised when the entry grid finishes loading or a dropdown filter changes (for subtle container fade).</summary>
    public event EventHandler? EntriesVisualRefreshRequested;

    /// <summary>Whether the delay-launcher is injected into the current user's logon.</summary>
    public bool DelayedSelfStarterOn
    {
        get => _delayedSelfStarterOn;
        set { _delayedSelfStarterOn = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // ---- recorded MCP servers ----
    public ObservableCollection<McpServerEntry> McpServers { get; } = new();

    private McpServerEntry? _selectedMcpServer;
    public McpServerEntry? SelectedMcpServer
    {
        get => _selectedMcpServer;
        set { if (!ReferenceEquals(_selectedMcpServer, value)) { _selectedMcpServer = value; OnPropertyChanged(); } }
    }

    public void RefreshMcpServers()
    {
        _service.McpServers.Load();
        McpServers.Clear();
        foreach (var s in _service.McpServers.Servers)
            McpServers.Add(s);
        SelectedMcpServer = McpServers.FirstOrDefault();
    }

    /// <summary>Record a new MCP server. Returns an error string, or null on success.</summary>
    public string? AddMcpServer(string name, string description, string command, string configJson)
    {
        if (string.IsNullOrWhiteSpace(name)) return "名称不能为空。";
        if (McpServers.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
            return $"已存在名为 “{name}” 的记录，请换一个名称。";

        var entry = _service.McpServers.Add(name, description, command, configJson);
        McpServers.Add(entry);
        SelectedMcpServer = entry;
        Status = $"已记录 MCP 服务：{name}";
        return null;
    }

    /// <summary>Save edits to a record. Returns an error string, or null on success.</summary>
    public string? SaveMcpServer(McpServerEntry entry, string name, string description,
        string command, string configJson)
    {
        var error = _service.McpServers.Update(entry.Id, name, description, command, configJson);
        if (error is not null) return error;

        entry.Name = name;
        entry.Description = description;
        entry.Command = command;
        entry.ConfigJson = string.IsNullOrWhiteSpace(configJson)
            ? entry.BuildConfigFromCommand()
            : configJson;

        Status = $"已保存 MCP 服务：{name}";
        return null;
    }

    public void RemoveMcpServer(McpServerEntry entry)
    {
        _service.McpServers.Remove(entry.Id);
        McpServers.Remove(entry);
        if (ReferenceEquals(SelectedMcpServer, entry))
            SelectedMcpServer = McpServers.FirstOrDefault();
        Status = $"已删除 MCP 服务记录：{entry.Name}";
    }

    // ---- execution queues ----
    public ObservableCollection<StartupQueue> Queues { get; } = new();
    private StartupQueue? _selectedQueue;

    public StartupQueue? SelectedQueue
    {
        get => _selectedQueue;
        set
        {
            if (ReferenceEquals(_selectedQueue, value)) return;
            _selectedQueue = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanStartSelectedQueue));

            // Switching queues must rebuild the timeline, otherwise "执行过程" keeps
            // showing the previously selected queue's steps.
            ResetQueueRunState();
        }
    }

    public MainWindowViewModel() : this(null) { }

    /// <param name="queueStorePath">
    /// Optional queue manifest path; null uses the default %LocalAppData% store.
    /// Passing a path keeps tests and diagnostics away from the real data.
    /// </param>
    public MainWindowViewModel(string? queueStorePath)
    {
        _service = new StartupService(queueStorePath);

        EntriesView = CollectionViewSource.GetDefaultView(_allEntries);
        EntriesView.Filter = OnFilter;
        ApplySort();
        foreach (var q in _service.Queues.Queues)
            Queues.Add(q);
        SelectedQueue = Queues.FirstOrDefault();
        foreach (var s in _service.McpServers.Servers)
            McpServers.Add(s);
        SelectedMcpServer = McpServers.FirstOrDefault();
    }

    /// <summary>Reload the queue list from the service (used after loading a custom store).</summary>
    public void RefreshQueues()
    {
        Queues.Clear();
        foreach (var q in _service.Queues.Queues)
            Queues.Add(q);
        SelectedQueue = Queues.FirstOrDefault();
    }

    private void ApplySort()
    {
        using (EntriesView.DeferRefresh())
        {
            EntriesView.SortDescriptions.Clear();
            EntriesView.SortDescriptions.Add(new SortDescription(_sortColumn, _sortDir));
        }
        OnPropertyChanged(nameof(VisibleCount));
    }

    private bool OnFilter(object obj)
    {
        if (obj is not StartupEntry e) return false;

        if (_filterLocation != "全部" &&
            e.LocationText != _filterLocation)
            return false;

        if (_filterEnabled == "已启用" && !e.Enabled) return false;
        if (_filterEnabled == "已禁用" && e.Enabled) return false;

        if (!string.IsNullOrWhiteSpace(_filterText))
        {
            var q = _filterText.Trim();
            var hit = (e.Name != null && e.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                   || (e.Command != null && e.Command.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                   || (e.Manufacturer != null && e.Manufacturer.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                   || (e.Location.ToString().IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!hit) return false;
        }
        return true;
    }

    private void ApplyFilter()
    {
        EntriesView.Refresh();
        OnPropertyChanged(nameof(VisibleCount));
    }

    public void Refresh()
    {
        var version = ++_refreshVersion;
        IsBusy = true;
        Status = "正在刷新…";

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            ApplyRefresh(version, _service.GetAllEntries(), _service.IsDelayedSelfStarterInstalled());
            return;
        }

        // 服务/计划任务枚举较慢，放到后台线程，避免启动和每次切换后 UI 冻结。
        Task.Run(() =>
        {
            try
            {
                var entries = _service.GetAllEntries();
                var selfStarter = _service.IsDelayedSelfStarterInstalled();
                dispatcher.BeginInvoke(new Action(() => ApplyRefresh(version, entries, selfStarter)));
            }
            catch (Exception ex)
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (version != _refreshVersion) return;
                    IsBusy = false;
                    Status = $"刷新出错：{ex.Message}";
                }));
            }
        });
    }

    private void ApplyRefresh(int version, IReadOnlyList<StartupEntry> entries, bool selfStarter)
    {
        if (version != _refreshVersion) return;

        _allEntries.Clear();
        foreach (var e in entries)
            _allEntries.Add(e);

        Locations.Clear();
        foreach (var loc in Enum.GetNames<EntryLocation>())
            Locations.Add(loc);

        if (LocationFilters.Count == 0)
        {
            LocationFilters.Add("全部");
            foreach (var loc in Enum.GetValues<EntryLocation>())
                LocationFilters.Add(loc.Describe());
        }

        var s = BuildStats(entries);
        Status = $"共 {s.Total} 项 · 启用 {s.Enabled} · 禁用 {s.Disabled} · 延迟 {s.DelayedCount} · 系统运行 {Format(s.Uptime)}"
                 + (IsAdmin ? "" : " · 注意：非管理员，HKLM/公共文件夹不可写");

        DelayedEntries.Clear();
        foreach (var e in entries.Where(e => e.Location == EntryLocation.Delayed))
            DelayedEntries.Add(e);
        OnPropertyChanged(nameof(HasDelayedEntries));

        DelayedSelfStarterOn = selfStarter;
        IsBusy = false;
        ApplyFilter();
        EntriesVisualRefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    private static StartupStats BuildStats(IReadOnlyList<StartupEntry> entries)
    {
        var perLocation = new Dictionary<EntryLocation, LocationStat>();
        foreach (var e in entries)
        {
            if (!perLocation.TryGetValue(e.Location, out var stat))
            {
                stat = new LocationStat();
                perLocation[e.Location] = stat;
            }
            stat.Total++;
            if (e.Enabled) stat.Enabled++;
        }

        return new StartupStats
        {
            Total = entries.Count,
            Enabled = entries.Count(e => e.Enabled),
            Disabled = entries.Count(e => !e.Enabled),
            DelayedCount = entries.Count(e => e.Location == EntryLocation.Delayed),
            Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64),
            PerLocation = perLocation,
        };
    }

    /// <summary>导出当前启用状态快照（在后台线程调用）。</summary>
    public void ExportSnapshot(string path)
        => new SnapshotService(_service).Save(path);

    /// <summary>从快照恢复启用状态（在后台线程调用；内部切到 STA 以兼容启动文件夹 COM）。</summary>
    public SnapshotRestoreResult RestoreSnapshot(string path)
    {
        SnapshotRestoreResult? result = null;
        Exception? error = null;

        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var snapshots = new SnapshotService(_service);
                result = snapshots.Restore(snapshots.Load(path));
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();

        return result!;
    }

    public void Toggle(StartupEntry entry)
    {
        var target = !entry.Enabled;

        // HKLM / 公共启动文件夹需要管理员：主动弹 UAC，由管理员子进程完成这一次修改。
        if (ElevationHelper.RequiresElevation(entry.Location) && !ElevationHelper.IsElevated)
        {
            var result = ElevationHelper.SetEnabledElevated(entry, target);
            if (result.Cancelled)
            {
                Status = "已取消管理员授权，启动项未修改。";
                return;
            }

            if (!result.Success)
            {
                AppDialog.Warning("操作失败", result.Error ?? "管理员操作失败。");
                Status = result.Error ?? "操作失败";
                return;
            }

            Status = $"已{(target ? "启用" : "禁用")}：{entry.Name}（管理员权限）";
            Refresh();
            return;
        }

        try
        {
            _service.SetEnabled(entry, target);
            Status = $"已{(target ? "启用" : "禁用")}：{entry.Name}";
            Refresh();
        }
        catch (Exception ex)
        {
            AppDialog.Warning("操作失败", ex.Message);
            Status = ex.Message;
        }
    }

    public void Remove(StartupEntry entry)
    {
        try
        {
            _service.Remove(entry);
            Status = $"已删除：{entry.Name}";
            Refresh();
        }
        catch (Exception ex)
        {
            AppDialog.Warning("操作失败", ex.Message);
            Status = ex.Message;
        }
    }

    /// <summary>批量启用/禁用；需要管理员的项合并成一次 UAC。</summary>
    public void SetEnabled(IReadOnlyList<StartupEntry> entries, bool enabled)
    {
        var targets = entries
            .Where(e => !e.IsReadOnly && e.Enabled != enabled)
            .ToList();
        if (targets.Count == 0)
        {
            Status = "所选启动项已是目标状态，无需修改。";
            return;
        }

        var admin = targets.Where(e => ElevationHelper.RequiresElevation(e.Location)).ToList();
        var normal = targets.Where(e => !ElevationHelper.RequiresElevation(e.Location)).ToList();
        var errors = new List<string>();

        if (admin.Count > 0)
        {
            if (ElevationHelper.IsElevated)
            {
                foreach (var entry in admin)
                {
                    try { _service.SetEnabled(entry, enabled); }
                    catch (Exception ex) { errors.Add($"{entry.Name}：{ex.Message}"); }
                }
            }
            else
            {
                var result = ElevationHelper.SetEnabledBatchElevated(admin, enabled);
                if (result.Cancelled)
                {
                    Status = "已取消管理员授权，所选启动项未修改。";
                    return;
                }
                if (!result.Success)
                {
                    AppDialog.Warning("操作失败", result.Error ?? "管理员操作失败。");
                    Status = result.Error ?? "操作失败";
                    return;
                }
            }
        }

        foreach (var entry in normal)
        {
            try { _service.SetEnabled(entry, enabled); }
            catch (Exception ex) { errors.Add($"{entry.Name}：{ex.Message}"); }
        }

        if (errors.Count > 0)
        {
            AppDialog.Warning("部分操作失败", $"有 {errors.Count} 项未能完成操作。", detail: string.Join("\n", errors));
            Status = $"已{(enabled ? "启用" : "禁用")} {targets.Count - errors.Count} 项，失败 {errors.Count} 项";
        }
        else
        {
            Status = $"已{(enabled ? "启用" : "禁用")} {targets.Count} 项";
        }

        Refresh();
    }

    /// <summary>批量删除；需要管理员的项合并成一次 UAC。</summary>
    public void Remove(IReadOnlyList<StartupEntry> entries)
    {
        var targets = entries.Where(e => !e.IsReadOnly).ToList();
        if (targets.Count == 0)
        {
            Status = "所选启动项均为只读，无法删除。";
            return;
        }

        var admin = targets.Where(e => ElevationHelper.RequiresElevation(e.Location)).ToList();
        var normal = targets.Where(e => !ElevationHelper.RequiresElevation(e.Location)).ToList();
        var errors = new List<string>();

        if (admin.Count > 0)
        {
            if (ElevationHelper.IsElevated)
            {
                foreach (var entry in admin)
                {
                    try { _service.Remove(entry); }
                    catch (Exception ex) { errors.Add($"{entry.Name}：{ex.Message}"); }
                }
            }
            else
            {
                var result = ElevationHelper.RemoveBatchElevated(admin);
                if (result.Cancelled)
                {
                    Status = "已取消管理员授权，所选启动项未删除。";
                    return;
                }
                if (!result.Success)
                {
                    AppDialog.Warning("删除失败", result.Error ?? "管理员操作失败。");
                    Status = result.Error ?? "删除失败";
                    return;
                }
            }
        }

        foreach (var entry in normal)
        {
            try { _service.Remove(entry); }
            catch (Exception ex) { errors.Add($"{entry.Name}：{ex.Message}"); }
        }

        if (errors.Count > 0)
        {
            AppDialog.Warning("部分删除失败", $"有 {errors.Count} 项未能删除。", detail: string.Join("\n", errors));
            Status = $"已删除 {targets.Count - errors.Count} 项，失败 {errors.Count} 项";
        }
        else
        {
            Status = $"已删除 {targets.Count} 项";
        }

        Refresh();
    }

    public void Add(string name, string command, EntryLocation location, bool enabled)
    {
        try
        {
            _service.Add(location, name, command, enabled);

            // Re-read from the real store: only claim success if the entry is actually there.
            Refresh();
            var landed = _allEntries.Any(e => e.Location == location && e.Name == name);
            if (!landed)
            {
                var where = location.Describe();
                AppDialog.Warning(
                    "添加未生效",
                    $"“{name}” 未能写入 {where}。",
                    detail: "写入调用没有报错，但重新读取时该条目不存在，通常是被安全软件拦截或进程权限不足。");
                Status = $"添加未生效：{name}（{where}）";
                return;
            }

            Status = $"已添加：{name}（{location.Describe()}）";
        }
        catch (Exception ex)
        {
            AppDialog.Warning("添加失败", ex.Message);
            Status = ex.Message;
        }
    }

    public void AddDelayed(string name, string command, bool enabled, int delaySeconds)
    {
        try
        {
            _service.Add(EntryLocation.Delayed, name, command, enabled);
            // the delayed provider always stores a default delay; override it now
            var entry = _service.GetDelayedEntries().FirstOrDefault(x => x.Name == name);
            if (entry is not null)
                _service.SetDelay(entry, delaySeconds);
            Status = $"已添加延迟项：{name}（{delaySeconds}s）";
            Refresh();
        }
        catch (Exception ex)
        {
            AppDialog.Warning("添加失败", ex.Message);
            Status = ex.Message;
        }
    }

    public void SetDelay(StartupEntry entry, int delaySeconds)
    {
        try
        {
            _service.SetDelay(entry, delaySeconds);
            Status = $"已设置延迟：{entry.Name} = {delaySeconds}s";
            Refresh();
        }
        catch (Exception ex)
        {
            AppDialog.Warning("操作失败", ex.Message);
            Status = ex.Message;
        }
    }

    // ---- delayed-startup helpers ----

    /// <summary>Persist a delayed entry's enabled state + delay seconds immediately.</summary>
    public void SaveDelayed(StartupEntry entry)
    {
        try
        {
            _service.SetEnabled(entry, entry.Enabled);
            _service.SetDelay(entry, entry.DelaySeconds);
            Status = $"已保存延迟项：{entry.Name}（{entry.DelaySeconds}s · {(entry.Enabled ? "启用" : "禁用")}）";
        }
        catch (Exception ex)
        {
            AppDialog.Warning("操作失败", ex.Message);
            Status = ex.Message;
        }
    }

    public void ToggleDelayedSelfStarter()
    {
        try
        {
            if (!_service.HasDelayedEntries() && !DelayedSelfStarterOn)
            {
                AppDialog.Info("提示", "还没有任何延迟启动项，请先添加。");
                OnPropertyChanged(nameof(DelayedSelfStarterOn));
                return;
            }
            var next = !DelayedSelfStarterOn;
            _service.SetDelayedSelfStarter(next);
            DelayedSelfStarterOn = next;
            Status = next ? "已启用「随登录启动延迟器」" : "已关闭「随登录启动延迟器」";
        }
        catch (Exception ex)
        {
            AppDialog.Warning("操作失败", ex.Message);
            OnPropertyChanged(nameof(DelayedSelfStarterOn));
            Status = ex.Message;
        }
    }

    public void LaunchDelayedNow()
    {
        try
        {
            Status = "已触发延迟项启动（后台进行中）…";
            // Run off the UI thread so the long Thread.Sleep-based waits don't freeze the window.
            System.Threading.Tasks.Task.Run(() =>
            {
                try { _service.LaunchDelayedNow(); }
                catch { /* best effort */ }
            });
        }
        catch (Exception ex)
        {
            AppDialog.Warning("操作失败", ex.Message);
            Status = ex.Message;
        }
    }

    private static string Format(TimeSpan ts)
    {
        if (ts.TotalDays >= 1) return $"{ts.Days}天{ts.Hours}时{ts.Minutes}分";
        if (ts.TotalHours >= 1) return $"{ts.Hours}时{ts.Minutes}分{ts.Seconds}秒";
        return $"{ts.Minutes}分{ts.Seconds}秒";
    }

    // ---- execution queue helpers ----

    /// <summary>
    /// Reload queues from disk so changes made by another process (e.g. the MCP server)
    /// show up in the UI. Preserves the current selection by id when possible.
    /// </summary>
    public void ReloadQueues(bool silent = true)
    {
        var selectedId = SelectedQueue?.Id;

        _service.Queues.Load();

        Queues.Clear();
        foreach (var q in _service.Queues.Queues)
            Queues.Add(q);

        SelectedQueue = (selectedId is null ? null : Queues.FirstOrDefault(x => x.Id == selectedId))
                        ?? Queues.FirstOrDefault();

        OnPropertyChanged(nameof(SelectedQueue));
        if (!silent)
            Status = $"已从磁盘重新载入 {Queues.Count} 个队列";
    }

    public void AddQueue(string name)
    {
        var q = _service.Queues.AddQueue(name);
        Queues.Add(q);
        SelectedQueue = q;
        Status = $"已新建队列：{name}";
    }

    public void RemoveQueue(string id)
    {
        _service.Queues.RemoveQueue(id);
        var q = Queues.FirstOrDefault(x => x.Id == id);
        if (q is not null) Queues.Remove(q);
        if (SelectedQueue == q) SelectedQueue = Queues.FirstOrDefault();
        Status = "已删除队列";
    }

    public void RenameQueue(string id, string name)
    {
        _service.Queues.RenameQueue(id, name);
        var q = Queues.FirstOrDefault(x => x.Id == id);
        if (q is not null) { q.Name = name; OnPropertyChanged(nameof(Queues)); }
        Status = $"已重命名队列：{name}";
    }

    public void AddQueueItem(string queueId, string name, string command, bool enabled, int delaySeconds)
    {
        var q = Queues.FirstOrDefault(x => x.Id == queueId);
        if (q is null) return;

        // de-duplicate by executable path (case-insensitive) so the same .exe can't appear twice
        var newExe = NormalizeExe(command);
        if (newExe is not null && q.Items.Any(i => NormalizeExe(i.Command) == newExe))
        {
            Status = $"「{name}」已在队列中，未重复添加。";
            return;
        }

        // The service adds straight into the same ObservableCollection the grid is bound to,
        // so the row shows up immediately (and its own duplicate guard stays authoritative).
        _service.Queues.AddItem(queueId, name, command, enabled, delaySeconds);
        Status = $"已添加队列项：{name}（{delaySeconds}s）";
    }

    private static string? NormalizeExe(string command)
        => StartupEntry.SplitCommandLine(command).Exe?.Trim().Trim('"').ToLowerInvariant();

    public void RemoveQueueItem(string queueId, string itemName)
    {
        _service.Queues.RemoveItem(queueId, itemName);
        Status = "已删除队列项";
    }

    public void SaveQueueItem(QueueItem item)
    {
        if (SelectedQueue is null) return;
        _service.Queues.UpdateItem(SelectedQueue.Id, item);
        Status = $"已保存队列项：{item.Name}（{item.DelaySeconds}s · {(item.Enabled ? "启用" : "禁用")}）";
    }

    /// <summary>
    /// Apply a full edit (name / command / delay / enabled) to one queue item.
    /// Returns null on success, or a reason when the edit was rejected.
    /// </summary>
    public string? EditQueueItem(
        QueueItem item,
        string newName,
        string command,
        int delaySeconds,
        bool enabled)
    {
        if (SelectedQueue is null) return "请先选择一个队列。";

        var error = _service.Queues.EditItem(
            SelectedQueue.Id, item.Name, newName, command, delaySeconds, enabled);
        if (error is not null) return error;

        RebuildQueueSteps();
        Status = $"已修改队列项：{newName}（{delaySeconds}s · {(enabled ? "启用" : "禁用")}）";
        return null;
    }

    /// <summary>Reorder an item (drag &amp; drop). Order is renumbered and persisted.</summary>
    public void MoveQueueItem(int fromIndex, int toIndex)
    {
        if (SelectedQueue is null) return;
        if (!_service.Queues.MoveItem(SelectedQueue.Id, fromIndex, toIndex)) return;

        // Recompute the timeline so the shown execution order matches immediately.
        RebuildQueueSteps();
        Status = $"已调整执行顺序：{SelectedQueue.Name}";
    }

    // ---- queue run visualisation ----
    public ObservableCollection<QueueStepVm> QueueSteps { get; } = new();

    private bool _queueRunning;
    public bool QueueRunning
    {
        get => _queueRunning;
        private set
        {
            _queueRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanStartSelectedQueue));
        }
    }

    public bool CanStartSelectedQueue => SelectedQueue is not null && !QueueRunning;

    private string _queueRunSummary = "";
    public string QueueRunSummary
    {
        get => _queueRunSummary;
        private set { _queueRunSummary = value; OnPropertyChanged(); }
    }

    /// <summary>
    /// Accumulated, human-readable failure reasons from the current run. Shown in a
    /// red banner under the timeline so every error stays visible after the queue ends.
    /// </summary>
    private string _queueErrorSummary = "";
    public string QueueErrorSummary
    {
        get => _queueErrorSummary;
        private set { _queueErrorSummary = value; OnPropertyChanged(); }
    }

    /// <summary>Rebuild the timeline from the queue's current enabled order.</summary>
    /// <summary>
    /// Clear per-run state and rebuild the timeline for the currently selected queue.
    /// Called whenever the selection changes so "执行过程" always describes the queue
    /// the user is looking at.
    /// </summary>
    private void ResetQueueRunState()
    {
        QueueSteps.Clear();
        QueueRunSummary = SelectedQueue is null
            ? ""
            : $"待执行，共 {SelectedQueue.Items.Count(i => i.Enabled)} 项 · 「{SelectedQueue.Name}」";
        QueueErrorSummary = "";
        QueueRunning = false;
        RebuildQueueSteps();
    }

    private void RebuildQueueSteps(List<QueueItem>? enabled = null)
    {
        if (SelectedQueue is null) return;

        enabled ??= SelectedQueue.Items
            .Where(i => i.Enabled)
            .OrderBy(i => i.Order)
            .ToList();

        QueueSteps.Clear();
        for (var i = 0; i < enabled.Count; i++)
            QueueSteps.Add(new QueueStepVm
            {
                Index = i,
                Name = enabled[i].Name,
                DelaySeconds = enabled[i].DelaySeconds,
                Total = enabled.Count,
            });
    }

    /// <summary>Launch the selected queue in the background (does not freeze the UI).</summary>
    public void StartSelectedQueue()
    {
        if (SelectedQueue is null) return;
        if (QueueRunning)
        {
            Status = "已有队列正在执行，请等待完成。";
            return;
        }
        var q = SelectedQueue;
        var enabled = q.Items.Where(i => i.Enabled).OrderBy(i => i.Order).ToList();
        if (enabled.Count == 0)
        {
            AppDialog.Info("提示", "该队列没有启用的应用。");
            return;
        }

        // Build the timeline up-front so the user can see every step before it runs.
        RebuildQueueSteps(enabled);

        QueueRunning = true;
        QueueRunSummary = $"准备执行，共 {enabled.Count} 项 · 「{q.Name}」";
        QueueErrorSummary = ""; // clear errors from any previous run
        Status = $"已触发队列「{q.Name}」启动（后台进行中）…";

        // IProgress marshals each report back onto the UI thread automatically.
        var progress = new Progress<QueueManager.QueueRunProgress>(p => OnQueueProgress(p, q));
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                QueueManager.StartQueue(q, progress);
            }
            catch (Exception ex)
            {
                // A failure outside a single step (queue-level crash). Surface the real
                // exception rather than a generic message, and let the UI prompt about it.
                ((IProgress<QueueManager.QueueRunProgress>)progress).Report(new QueueManager.QueueRunProgress
                {
                    State = QueueManager.QueueRunState.Failed,
                    Error = ex,
                    ErrorDetail = QueueManager.DescribeLaunchError(ex),
                    Message = "队列执行出错：" + QueueManager.DescribeLaunchError(ex),
                });
            }
        });
    }

    private void OnQueueProgress(QueueManager.QueueRunProgress p, StartupQueue queue)
    {
        if (p.Message is not null)
        {
            QueueRunSummary = p.Message;
            Status = p.Message;
        }

        if (p.Step is { } step && step.Index >= 0 && step.Index < QueueSteps.Count)
        {
            var vm = QueueSteps[step.Index];
            vm.State = p.State switch
            {
                QueueManager.QueueRunState.Waiting => QueueStepState.Waiting,
                QueueManager.QueueRunState.Launching => QueueStepState.Launching,
                QueueManager.QueueRunState.Launched => QueueStepState.Launched,
                QueueManager.QueueRunState.Failed => QueueStepState.Failed,
                _ => vm.State,
            };

            // Persist the real reason on the step so the timeline can show it (tooltip +
            // inline error text) instead of just a red "失败" badge.
            if (p.State == QueueManager.QueueRunState.Failed && p.ErrorDetail is not null)
            {
                vm.ErrorDetail = p.ErrorDetail;
                QueueErrorSummary = string.IsNullOrEmpty(QueueErrorSummary)
                    ? $"「{vm.Name}」：{p.ErrorDetail}"
                    : $"{QueueErrorSummary}\n「{vm.Name}」：{p.ErrorDetail}";
            }
        }
        else if (p.State == QueueManager.QueueRunState.Failed && p.ErrorDetail is not null)
        {
            // Queue-level failure (no step index).
            QueueErrorSummary = string.IsNullOrEmpty(QueueErrorSummary)
                ? p.ErrorDetail
                : $"{QueueErrorSummary}\n{p.ErrorDetail}";
        }

        // "最好把报错结果提示出来": actively tell the user a step failed, with the
        // concrete reason, instead of relying on them to notice a red dot.
        if (p.State == QueueManager.QueueRunState.Failed && p.Step is not null)
        {
            var name = p.Step.Name;
            var cmd = queue.Items.FirstOrDefault(i => i.Name == name)?.Command ?? "";
            AppDialog.Error(
                "队列启动失败",
                $"队列「{queue.Name}」中的第 {p.Step.Index + 1}/{p.Step.Total} 项（{name}）启动失败。",
                detail: $"命令：{cmd}\n原因：{p.ErrorDetail ?? "未知错误"}\n\n详细报错也会显示在下方「执行过程」的错误栏中。");
        }

        if (p.State == QueueManager.QueueRunState.Finished ||
            (p.State == QueueManager.QueueRunState.Failed && p.Step is null))
        {
            QueueRunning = false;
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Per-step state shown in the queue timeline.</summary>
public enum QueueStepState { Pending, Waiting, Launching, Launched, Failed }

/// <summary>One row of the queue execution timeline (bindable).</summary>
public class QueueStepVm : INotifyPropertyChanged
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public int DelaySeconds { get; init; }
    public int Total { get; init; }

    private QueueStepState _state = QueueStepState.Pending;
    public QueueStepState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StateText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StateBrush)));
        }
    }

    public string StepNo => $"{Index + 1}/{Total}";

    /// <summary>The real reason this step failed (null/empty until a failure occurs).</summary>
    private string? _errorDetail;
    public string? ErrorDetail
    {
        get => _errorDetail;
        set
        {
            if (_errorDetail == value) return;
            _errorDetail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ErrorDetail)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasError)));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorDetail);

    public string StateText => State switch
    {
        QueueStepState.Waiting => "等待中",
        QueueStepState.Launching => "启动中",
        QueueStepState.Launched => "已启动",
        QueueStepState.Failed => "失败",
        _ => "待执行",
    };

    public string StateBrush => State switch
    {
        QueueStepState.Waiting => "#9D5D00",
        QueueStepState.Launching => "#0067C0",
        QueueStepState.Launched => "#0F7B0F",
        QueueStepState.Failed => "#C42B1C",
        _ => "#767676",
    };

    public string DelayText => DelaySeconds <= 0 ? "立即" : $"+{DelaySeconds}s";

    public event PropertyChangedEventHandler? PropertyChanged;
}
