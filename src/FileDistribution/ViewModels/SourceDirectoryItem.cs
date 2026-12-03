using FileDistribution.Common;

namespace FileDistribution.ViewModels;

/// <summary>分发目录列表中的一项：名称可直接编辑，路径由「修改」按钮更换。</summary>
public sealed class SourceDirectoryItem : ObservableObject
{
    private string _name = string.Empty;
    private string _path = string.Empty;

    /// <summary>名称或路径变化后触发，用于写回配置。</summary>
    public Action? Changed { get; set; }

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value ?? string.Empty))
            {
                Changed?.Invoke();
            }
        }
    }

    public string Path
    {
        get => _path;
        set
        {
            if (SetProperty(ref _path, value ?? string.Empty))
            {
                Changed?.Invoke();
            }
        }
    }
}
