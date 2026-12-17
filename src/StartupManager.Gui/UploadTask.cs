using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace StartupManager.Gui;

/// <summary>上传进度窗口里的一行记录（单个文件或一段剪贴板文本）。</summary>
internal sealed class UploadTask : INotifyPropertyChanged
{
    private double _percent;
    private string _detail;
    private string _status = "等待上传";
    private bool _isFinished;
    private bool _isFailed;

    public UploadTask(string name, long totalBytes)
    {
        Name = name;
        TotalBytes = totalBytes;
        _detail = $"{FormatSize(totalBytes)}";
    }

    public string Name { get; }

    public long TotalBytes { get; }

    /// <summary>开始上传的时间，用于在列表右侧显示。</summary>
    public string StartedAt { get; } = DateTime.Now.ToString("HH:mm:ss");

    public double Percent
    {
        get => _percent;
        private set => Set(ref _percent, value);
    }

    public string Detail
    {
        get => _detail;
        private set => Set(ref _detail, value);
    }

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    /// <summary>已结束（成功或失败）。</summary>
    public bool IsFinished
    {
        get => _isFinished;
        private set => Set(ref _isFinished, value);
    }

    public bool IsFailed
    {
        get => _isFailed;
        private set => Set(ref _isFailed, value);
    }

    public void Report(long bytesSent, long totalBytes)
    {
        var total = totalBytes > 0 ? totalBytes : TotalBytes;
        Percent = total > 0 ? Math.Clamp(bytesSent * 100d / total, 0, 100) : 0;
        Detail = $"{FormatSize(bytesSent)} / {FormatSize(total)}";
        Status = "上传中";
    }

    /// <summary>完成；<paramref name="note"/> 用于替代默认的“已完成”文案。</summary>
    public void Complete(string? note = null)
    {
        Percent = 100;
        Detail = note ?? FormatSize(TotalBytes);
        Status = "已完成";
        IsFinished = true;
    }

    public void Fail(string message)
    {
        Status = "失败";
        Detail = message;
        IsFailed = true;
        IsFinished = true;
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        <= 0 => "0 B",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024d:0.0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024d / 1024:0.0} MB",
        _ => $"{bytes / 1024d / 1024 / 1024:0.00} GB",
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>上传记录集合，由主窗口持有、进度窗口展示。</summary>
internal sealed class UploadTracker
{
    private const int MaxItems = 50;

    public ObservableCollection<UploadTask> Tasks { get; } = new();

    /// <summary>新增一条上传记录（最新的排在最前面）。</summary>
    public UploadTask Begin(string name, long totalBytes)
    {
        var task = new UploadTask(name, totalBytes);
        Tasks.Insert(0, task);
        while (Tasks.Count > MaxItems) Tasks.RemoveAt(Tasks.Count - 1);
        return task;
    }

    public void ClearFinished()
    {
        for (var i = Tasks.Count - 1; i >= 0; i--)
            if (Tasks[i].IsFinished) Tasks.RemoveAt(i);
    }
}
