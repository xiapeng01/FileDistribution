using System.Windows.Media;

namespace FileDistribution.Core.Master;

/// <summary>从站阶段对应的显示文本与颜色。</summary>
public static class StageVisuals
{
    private static readonly Brush WaitingBrush = CreateBrush("#6B7280");
    private static readonly Brush TransferBrush = CreateBrush("#2563EB");
    private static readonly Brush VerifyBrush = CreateBrush("#0891B2");
    private static readonly Brush ExtractBrush = CreateBrush("#D97706");
    private static readonly Brush SuccessBrush = CreateBrush("#16A34A");
    private static readonly Brush FailBrush = CreateBrush("#DC2626");
    private static readonly Brush OfflineBrush = CreateBrush("#9CA3AF");

    public static string GetText(SlaveStage stage) => stage switch
    {
        SlaveStage.Waiting => "等待命令",
        SlaveStage.Transferring => "传输中",
        SlaveStage.Verifying => "校验中",
        SlaveStage.Extracting => "解压中",
        SlaveStage.Completed => "已完成",
        SlaveStage.Failed => "异常",
        _ => "已断开"
    };

    public static Brush GetBrush(SlaveStage stage) => stage switch
    {
        SlaveStage.Waiting => WaitingBrush,
        SlaveStage.Transferring => TransferBrush,
        SlaveStage.Verifying => VerifyBrush,
        SlaveStage.Extracting => ExtractBrush,
        SlaveStage.Completed => SuccessBrush,
        SlaveStage.Failed => FailBrush,
        _ => OfflineBrush
    };

    private static Brush CreateBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
