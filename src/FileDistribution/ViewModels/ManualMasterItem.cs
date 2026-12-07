using FileDistribution.Common;

namespace FileDistribution.ViewModels;

/// <summary>从站手动添加的主站地址，扫描到主站响应后标记为"已发现"。</summary>
public sealed class ManualMasterItem : ObservableObject
{
    private bool _isOnline;

    public ManualMasterItem(string address) => Address = address;

    /// <summary>形如 192.168.1.10:5177 或 master.local:5177（连接端口）。</summary>
    public string Address { get; }

    public string Host => Address[..Address.LastIndexOf(':')];

    public int Port => int.TryParse(Address[(Address.LastIndexOf(':') + 1)..], out var port) ? port : 0;

    public bool IsOnline
    {
        get => _isOnline;
        set
        {
            if (SetProperty(ref _isOnline, value))
            {
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public string StatusText => IsOnline ? "已发现" : "未发现";
}
