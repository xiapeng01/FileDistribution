using System.Collections.ObjectModel;
using System.Windows;
using FileDistribution.Common;

namespace FileDistribution.Services;

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error
}

public sealed class LogEntry
{
    public LogEntry(LogLevel level, string message)
    {
        Time = DateTime.Now;
        Level = level;
        Message = message;
    }

    public DateTime Time { get; }

    public LogLevel Level { get; }

    public string Message { get; }

    public string TimeText => Time.ToString("HH:mm:ss");

    public string LevelText => Level switch
    {
        LogLevel.Success => "成功",
        LogLevel.Warning => "警告",
        LogLevel.Error => "错误",
        _ => "信息"
    };
}

/// <summary>线程安全的界面日志收集器。</summary>
public sealed class LogService
{
    private const int MaxEntries = 400;
    private readonly object _gate = new();

    /// <summary>每写入一条日志触发一次（调用方线程上执行），供无 UI 场景（控制台）打印使用。</summary>
    public event Action<LogEntry>? EntryAdded;

    public ObservableCollection<LogEntry> Entries { get; } = new();

    public void Info(string message) => Write(LogLevel.Info, message);

    public void Success(string message) => Write(LogLevel.Success, message);

    public void Warn(string message) => Write(LogLevel.Warning, message);

    public void Error(string message) => Write(LogLevel.Error, message);

    public void Write(LogLevel level, string message)
    {
        if (Application.Current is { } app && !app.Dispatcher.CheckAccess())
        {
            try
            {
                app.Dispatcher.BeginInvoke(() => Write(level, message));
            }
            catch
            {
                // 应用正在退出时忽略。
            }

            return;
        }

        lock (_gate)
        {
            var entry = new LogEntry(level, message);
            Entries.Add(entry);
            while (Entries.Count > MaxEntries)
            {
                Entries.RemoveAt(0);
            }

            EntryAdded?.Invoke(entry);
        }
    }
}
