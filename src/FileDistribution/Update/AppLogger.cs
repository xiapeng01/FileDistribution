using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace FileDistribution.Update;

/// <summary>日志类型</summary>
public enum UpdateLogLevel
{
    /// <summary>普通消息</summary>
    Info,
    /// <summary>提醒 / 警告</summary>
    Warning,
    /// <summary>异常 / 错误</summary>
    Error
}

/// <summary>一条自动升级日志记录</summary>
public sealed class UpdateLogEntry
{
    public DateTime Time { get; }
    public UpdateLogLevel Level { get; }
    public string Source { get; }
    public string Message { get; }
    public string LevelText => Level switch
    {
        UpdateLogLevel.Warning => "提醒",
        UpdateLogLevel.Error => "异常",
        _ => "消息"
    };

    public UpdateLogEntry(DateTime time, UpdateLogLevel level, string source, string message)
    {
        Time = time;
        Level = level;
        Source = source;
        Message = message;
    }

    public override string ToString() =>
        $"{Time:yyyy-MM-dd HH:mm:ss.fff} [{LevelText}] {Source} | {Message}";
}

/// <summary>
/// 自动升级模块的全局日志器。
///
/// 之所以不复用业务的 LogService：升级助手（--apply-update）是一个独立进程，
/// 启动时不会创建 MainViewModel / LogService，也没有窗口可显示日志。
/// 一个静态、无依赖、只写文件的日志器才能在助手进程里可靠工作，
/// 同时给界面提供可绑定的 Entries 集合。写入走后台单线程批量落盘，避免拖慢主流程。
/// </summary>
public static class AppLogger
{
    const int MaxEntries = 500;
    static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(200);
    static readonly TimeSpan DedupWindow = TimeSpan.FromSeconds(1);
    static readonly string logDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FileDistribution", "Logs");

    static readonly ConcurrentQueue<UpdateLogEntry> queue = new();
    static readonly ConcurrentDictionary<string, DateTime> lastLogged = new();
    static readonly CancellationTokenSource cts = new();
    static readonly Task writerTask;

    /// <summary>界面绑定的日志集合（最多保留最近 500 条）</summary>
    public static ObservableCollection<UpdateLogEntry> Entries { get; } = new();

    /// <summary>当前日志文件完整路径</summary>
    public static string CurrentLogFile => Path.Combine(logDir, $"update-log-{DateTime.Now:yyyyMMdd}.txt");

    static AppLogger()
    {
        writerTask = Task.Factory.StartNew(WriterLoop, cts.Token,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    public static void Info(string message, [CallerMemberName] string source = "") =>
        Write(UpdateLogLevel.Info, message, source);

    public static void Warning(string message, [CallerMemberName] string source = "") =>
        Write(UpdateLogLevel.Warning, message, source);

    public static void Error(string message, [CallerMemberName] string source = "") =>
        Write(UpdateLogLevel.Error, message, source);

    public static void Exception(string message, Exception ex, [CallerMemberName] string source = "") =>
        Write(UpdateLogLevel.Error, $"{message} | {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}", source);

    static void Write(UpdateLogLevel level, string message, string source)
    {
        if (string.IsNullOrEmpty(message)) return;

        var key = $"{(int)level}|{source}|{message}";
        var now = DateTime.Now;
        if (lastLogged.TryGetValue(key, out var last) && now - last < DedupWindow)
            return;
        lastLogged[key] = now;
        if (lastLogged.Count > 2000) lastLogged.Clear();

        queue.Enqueue(new UpdateLogEntry(now, level, source ?? "", message));
    }

    static async Task WriterLoop()
    {
        var token = cts.Token;
        var batch = new List<UpdateLogEntry>();
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(FlushInterval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            Drain(batch);
            if (batch.Count == 0) continue;
            FlushBatch(batch);
            batch.Clear();
        }

        Drain(batch);
        if (batch.Count > 0) FlushBatch(batch);
    }

    static void Drain(List<UpdateLogEntry> batch)
    {
        while (batch.Count < 1000 && queue.TryDequeue(out var entry)) batch.Add(entry);
    }

    static void FlushBatch(IReadOnlyList<UpdateLogEntry> batch)
    {
        try
        {
            Directory.CreateDirectory(logDir);
            var sb = new StringBuilder();
            foreach (var e in batch) sb.Append(e).Append(Environment.NewLine);
            var file = CurrentLogFile;
            RotateIfTooLarge(file);
            File.AppendAllText(file, sb.ToString(), Encoding.UTF8);
        }
        catch
        {
            // 日志写入失败不能影响升级流程。
        }

        var app = Application.Current;
        if (app is null) return;
        var dispatcher = app.Dispatcher;
        var snapshot = batch.ToArray();
        Action append = () => AppendBatch(snapshot);
        if (dispatcher.CheckAccess()) append();
        else dispatcher.BeginInvoke(append);
    }

    static void AppendBatch(IReadOnlyList<UpdateLogEntry> batch)
    {
        foreach (var e in batch) Entries.Add(e);
        while (Entries.Count > MaxEntries) Entries.RemoveAt(0);
    }

    const long MaxLogBytes = 5L * 1024 * 1024;

    static void RotateIfTooLarge(string file)
    {
        try
        {
            if (!File.Exists(file)) return;
            if (new FileInfo(file).Length < MaxLogBytes) return;
            var archive = file + ".1";
            try { if (File.Exists(archive)) File.Delete(archive); } catch { }
            File.Move(file, archive);
        }
        catch { }
    }

    /// <summary>退出时刷盘</summary>
    public static void Shutdown()
    {
        try { Thread.Sleep(250); } catch { }
        cts.Cancel();
        try { writerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }

    public static void Clear() => Entries.Clear();
}
