using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using StartupManager.Gui.Helpers;

namespace StartupManager.Gui;

/// <summary>
/// 上传进度窗口：展示 <see cref="UploadTracker"/> 里的上传记录（文件与剪贴板文本），
/// 包含每个任务的实时字节进度、状态与开始时间。
/// </summary>
internal partial class UploadProgressWindow : Window
{
    private readonly UploadTracker _tracker;

    public UploadProgressWindow(UploadTracker tracker)
    {
        _tracker = tracker;
        InitializeComponent();

        WindowBackdropHelper.Attach(this, useMica: false);
        TaskList.ItemsSource = tracker.Tasks;
        tracker.Tasks.CollectionChanged += OnTasksChanged;
        UpdateSummary();

        Loaded += (_, _) => FluentMotionHelper.AnimateDialogEntrance(DialogRoot);
        Closed += (_, _) => tracker.Tasks.CollectionChanged -= OnTasksChanged;
    }

    private void OnTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
            foreach (UploadTask task in e.NewItems) task.PropertyChanged += OnTaskChanged;
        if (e.OldItems is not null)
            foreach (UploadTask task in e.OldItems) task.PropertyChanged -= OnTaskChanged;
        UpdateSummary();
    }

    private void OnTaskChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 任务结束时汇总里的「进行中 / 已完成」需要同步刷新。
        if (e.PropertyName is nameof(UploadTask.IsFinished) or nameof(UploadTask.IsFailed))
            UpdateSummary();
    }

    /// <summary>汇总信息与空列表提示。</summary>
    private void UpdateSummary()
    {
        var all = _tracker.Tasks;
        var active = all.Count(t => !t.IsFinished);
        var failed = all.Count(t => t.IsFailed);
        var done = all.Count(t => t.IsFinished) - failed;

        EmptyHint.Visibility = all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = all.Any(t => t.IsFinished);

        SummaryText.Text = all.Count == 0
            ? ""
            : failed > 0
                ? $"共 {all.Count} 条记录 · 进行中 {active} · 已完成 {done} · 失败 {failed}"
                : $"共 {all.Count} 条记录 · 进行中 {active} · 已完成 {done}";
    }

    private void OnClearFinished(object sender, RoutedEventArgs e)
    {
        _tracker.ClearFinished();
        UpdateSummary();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
