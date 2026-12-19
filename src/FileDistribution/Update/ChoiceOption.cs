namespace FileDistribution.Update;

/// <summary>下拉选项：显示文本 + 实际值（配合 ComboBox 的 SelectedValuePath 使用）</summary>
public sealed class ChoiceOption
{
    public string Text { get; init; } = "";
    public object Value { get; init; } = null!;
    public override string ToString() => Text;
}
