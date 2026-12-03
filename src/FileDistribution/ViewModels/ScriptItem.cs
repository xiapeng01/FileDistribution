using FileDistribution.Common;
using FileDistribution.Core.Master;

namespace FileDistribution.ViewModels;

/// <summary>One CMD script line in the master script list.</summary>
public sealed class ScriptItem : ObservableObject
{
    private string _text = string.Empty;
    private string _intervalText = "1";
    private string _status = "未执行";
    private string _output = string.Empty;

    public ScriptItem()
    {
    }

    public ScriptItem(string text)
    {
        _text = text;
    }

    /// <summary>One line of CMD script.</summary>
    public string Text
    {
        get => _text;
        set => SetProperty(ref _text, value);
    }

    /// <summary>Interval in seconds to wait AFTER this item finishes, before the next one runs.</summary>
    public string IntervalText
    {
        get => _intervalText;
        set => SetProperty(ref _intervalText, value);
    }

    /// <summary>Parses the interval; returns false when it is not a non-negative integer.</summary>
    public bool TryGetIntervalSeconds(out int seconds)
        => int.TryParse(IntervalText, out seconds) && seconds >= 0;

    /// <summary>Display of the latest execution result.</summary>
    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    /// <summary>Full output of the latest execution (shown in the result panel / tooltips).</summary>
    public string Output
    {
        get => _output;
        private set => SetProperty(ref _output, value);
    }

    /// <summary>Records one execution result (last slave wins).</summary>
    public void SetResult(string slaveName, bool ok, string output)
    {
        Output = output;
        var brief = Summarize(output);
        Status = $"{(ok ? "成功" : "失败")} · {slaveName} · {brief}";
    }

    /// <summary>Takes the first meaningful line of the output as a one-line summary.</summary>
    private static string Summarize(string output)
    {
        var line = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0 && !l.StartsWith('[')) ?? string.Empty;

        if (line.Length == 0)
        {
            line = output.Trim();
        }

        return line.Length > 80 ? line[..80] + "…" : line;
    }
}

/// <summary>Script dispatch target: all connected slaves or one specific slave.</summary>
public sealed class ScriptTargetOption
{
    public ScriptTargetOption(string display, SlaveConnection? slave)
    {
        Display = display;
        Slave = slave;
    }

    public string Display { get; }

    public SlaveConnection? Slave { get; }

    public override string ToString() => Display;
}

/// <summary>一次快速脚本执行的结果（每个从站一条）。</summary>
public sealed class QuickScriptResult
{
    public QuickScriptResult(string slaveName, bool success, string output, TimeSpan elapsed)
    {
        SlaveName = slaveName;
        Success = success;
        Output = output;
        Elapsed = elapsed;
    }

    /// <summary>执行结果的从站名。</summary>
    public string SlaveName { get; }

    /// <summary>脚本是否执行成功（退出码为 0 且未超时）。</summary>
    public bool Success { get; }

    /// <summary>从站回传的完整输出（含执行身份、标准输出、错误输出与退出码）。</summary>
    public string Output { get; }

    /// <summary>本次执行耗时。</summary>
    public TimeSpan Elapsed { get; }

    /// <summary>成功/失败文字。</summary>
    public string ResultText => Success ? "成功" : "失败";

    /// <summary>耗时文字。</summary>
    public string ElapsedText => Elapsed.TotalSeconds < 1
        ? $"{Elapsed.TotalMilliseconds:0} 毫秒"
        : $"{Elapsed.TotalSeconds:0.0} 秒";
}
