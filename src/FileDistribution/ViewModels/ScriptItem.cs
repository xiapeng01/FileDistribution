using FileDistribution.Common;
using FileDistribution.Core.Master;

namespace FileDistribution.ViewModels;

/// <summary>One CMD script line in the master script list.</summary>
public sealed class ScriptItem : ObservableObject
{
    private string _text = string.Empty;
    private string _intervalText = "1";
    private string _status = "\u672A\u6267\u884C";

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

    /// <summary>Records one execution result (last slave wins).</summary>
    public void SetResult(string slaveName, bool ok, string output)
    {
        var brief = output.Length > 80 ? output[..80] + "\u2026" : output;
        Status = $"{(ok ? "\u6210\u529F" : "\u5931\u8D25")} \u00B7 {slaveName} \u00B7 {brief}";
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
