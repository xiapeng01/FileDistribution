namespace FileDistribution.Core.Remote;

/// <summary>自动画质策略。</summary>
public enum RdAutoQualityMode
{
    /// <summary>画质优先：始终保持全分辨率，探测到有余量就提高质量与帧率。</summary>
    QualityFirst,

    /// <summary>帧率优先：优先拉高帧率，必要时降低分辨率与压缩质量。</summary>
    FrameRateFirst
}

/// <summary>
/// 远程桌面画质控制器。
///
/// 局域网调试场景下，自动档采用渐进探测：主站每 2 秒回传一次画面通道的丢帧率与吞吐，
/// 连续无丢帧且编码耗时有余量就升一级，出现丢帧或编码超出当前档位预算就降一级。
/// 这样会自动停在机器和网络实际能承受的最高档，而不是一开始就保守降档。
///
/// 画质优先的候选全部是 Scale=1.0 的自定义档：分辨率减半是画面"发糊"的主因，
/// 因此这条策略只动 JPEG 质量和帧率，绝不降低分辨率。
/// </summary>
public sealed class RdQualityController
{
    /// <summary>每次评估所取的编码样本数。</summary>
    private const int SampleWindow = 8;

    /// <summary>超过这个丢帧率就认为网络已饱和，需要降档。</summary>
    private const double LossThreshold = 0.05;

    /// <summary>升档冷却：避免无丢帧时一帧一档地猛冲。</summary>
    private static readonly TimeSpan MinChangeInterval = TimeSpan.FromSeconds(2);

    /// <summary>主站统计超过这个时间视为过期，按无丢帧处理。</summary>
    private static readonly TimeSpan NetworkDataTtl = TimeSpan.FromSeconds(6);

    private readonly RdQualityPreset[] _candidates;
    private int _position;
    private double _sumMs;
    private int _samples;
    private double _lossRate;
    private double _throughputMbps;
    private DateTime _lastNetworkUtc = DateTime.MinValue;
    private DateTime _lastChangeUtc = DateTime.MinValue;

    public RdQualityController(int selectionIndex)
    {
        IsAuto = selectionIndex is RdQualityPreset.AutoQualityFirst or RdQualityPreset.AutoFrameRateFirst;
        Mode = selectionIndex == RdQualityPreset.AutoQualityFirst
            ? RdAutoQualityMode.QualityFirst
            : RdAutoQualityMode.FrameRateFirst;

        if (!IsAuto)
        {
            _candidates = [RdQualityPreset.ByIndex(selectionIndex)];
            _position = 0;
        }
        else if (Mode == RdAutoQualityMode.QualityFirst)
        {
            // 全分辨率下逐级提高质量与帧率；最低档仍保持 66，不会出现半分辨率的糊。
            _candidates =
            [
                RdQualityPreset.Custom(95, 1.0, 30),
                RdQualityPreset.Custom(88, 1.0, 30),
                RdQualityPreset.Custom(80, 1.0, 25),
                RdQualityPreset.Custom(72, 1.0, 20),
                RdQualityPreset.Custom(66, 1.0, 15)
            ];
            _position = 0;
        }
        else
        {
            // 帧率优先：从 60fps 起步，负载高时依次降质量、降分辨率。
            _candidates =
            [
                RdQualityPreset.Custom(92, 1.0, 60),
                RdQualityPreset.Custom(88, 1.0, 45),
                RdQualityPreset.Custom(80, 1.0, 30),
                RdQualityPreset.Custom(70, 0.75, 30),
                RdQualityPreset.Custom(60, 0.5, 25)
            ];
            _position = 0;
        }
    }

    /// <summary>是否自动档位。</summary>
    public bool IsAuto { get; }

    /// <summary>自动策略；固定档位时此值无意义。</summary>
    public RdAutoQualityMode Mode { get; }

    /// <summary>自动档位的当前目标帧间隔（毫秒）；固定档位为 0，由调用方使用预设帧率。</summary>
    public double TargetIntervalMs => !IsAuto ? 0 : 1000.0 / Math.Max(1, Current.Fps);

    /// <summary>当前实际使用的预设。</summary>
    public RdQualityPreset Current => _candidates[_position];

    /// <summary>当前候选位置，便于日志与诊断。</summary>
    public int Position => _position;

    /// <summary>最近一次主站回传的丢帧率。</summary>
    public double LossRate => _lossRate;

    /// <summary>最近一次主站回传的实测吞吐（Mbps）。</summary>
    public double ThroughputMbps => _throughputMbps;

    /// <summary>超过当前档位帧预算的九成就降档。</summary>
    private double DownshiftMs => 1000.0 / Math.Max(1, Current.Fps) * 0.9;

    /// <summary>升到更高档后，编码耗时需低于新档帧预算的六成。</summary>
    private double UpshiftMs => _position > 0
        ? 1000.0 / Math.Max(1, _candidates[_position - 1].Fps) * 0.6
        : 0;

    /// <summary>
    /// 反馈本帧采集+编码耗时。只有实际发出去的帧才计入——
    /// 脏帧跳过时没有编码成本，不应触发降档。
    /// </summary>
    public void Observe(double elapsedMs)
    {
        if (!IsAuto || elapsedMs <= 0)
        {
            return;
        }

        _sumMs += elapsedMs;
        if (++_samples < SampleWindow)
        {
            return;
        }

        Evaluate(DateTime.UtcNow);
    }

    /// <summary>
    /// 主站回传的画面通道统计。丢帧是硬指标——只要丢帧率超过阈值就立即降档，
    /// 不必等编码样本攒够。
    /// </summary>
    public void ObserveNetwork(double lossRate, double throughputMbps)
    {
        if (!IsAuto)
        {
            return;
        }

        _lossRate = Math.Clamp(lossRate, 0, 1);
        _throughputMbps = Math.Max(0, throughputMbps);
        _lastNetworkUtc = DateTime.UtcNow;

        // 丢帧是硬指标：即使还没有攒够编码样本，也立即降档。
        if (_lossRate > LossThreshold && _position < _candidates.Length - 1)
        {
            _position++;
            _lastChangeUtc = _lastNetworkUtc;
            _sumMs = 0;
            _samples = 0;
            return;
        }

        Evaluate(_lastNetworkUtc);
    }

    private void Evaluate(DateTime now)
    {
        if (_samples == 0)
        {
            return;
        }

        var average = _sumMs / _samples;
        _sumMs = 0;
        _samples = 0;

        var loss = now - _lastNetworkUtc < NetworkDataTtl ? _lossRate : 0;

        if (loss > LossThreshold || average > DownshiftMs)
        {
            if (_position < _candidates.Length - 1)
            {
                _position++;
                _lastChangeUtc = now;
            }

            return;
        }

        // 无丢帧且编码有余量：逐级升档，探测出实际能稳定承受的最高质量与帧率。
        if (_position > 0 && average < UpshiftMs && now - _lastChangeUtc >= MinChangeInterval)
        {
            _position--;
            _lastChangeUtc = now;
        }
    }
}
