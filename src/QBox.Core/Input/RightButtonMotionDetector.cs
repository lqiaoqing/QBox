namespace QBox.Core.Input;

public enum RightMotionDecision
{
    KeepCandidate,
    DragIntent,
    Exceeded
}

/// <summary>
/// 右键长按候选的移动意图检测：使用固定容量环形轨迹缓冲，不在高频移动回调中分配集合。
/// 以按下原点计算直线距离；超过基础抖动保护后，按最近观察窗口的速度、方向一致性和有效采样点
/// 判定是否提前交还拖动；超过最大移动容差时直接交还。
/// </summary>
public sealed class RightButtonMotionDetector
{
    public const int DefaultMaxTolerancePx = 24;
    public const int DefaultBaseJitterPx = 8;
    public const int DefaultObservationMs = 100;
    public const double DefaultFastSpeedPxPerSecond = 350;
    public const double DefaultDirectionConsistency = 0.85;
    public const int DefaultMinSamples = 3;
    private const int Capacity = 256;

    private readonly struct Sample
    {
        public Sample(int x, int y, long timeMs)
        {
            X = x;
            Y = y;
            TimeMs = timeMs;
        }

        public int X { get; }
        public int Y { get; }
        public long TimeMs { get; }
    }

    private readonly Sample[] _samples = new Sample[Capacity];
    private int _start;
    private int _count;
    private int _originX, _originY;
    private int _lastX, _lastY;
    private int _maxTolerancePx = DefaultMaxTolerancePx;
    private int _baseJitterPx = DefaultBaseJitterPx;
    private int _observationMs = DefaultObservationMs;
    private double _fastSpeed = DefaultFastSpeedPxPerSecond;
    private double _directionConsistency = DefaultDirectionConsistency;
    private int _minSamples = DefaultMinSamples;
    private double _maxDistance;

    /// <summary>从按下原点计算的最大直线距离（像素），用于调试追踪，不记录绝对坐标。</summary>
    public double MaxDistance => _maxDistance;
    public RightMotionDecision LastDecision { get; private set; } = RightMotionDecision.KeepCandidate;

    public void Configure(int maxTolerancePx = DefaultMaxTolerancePx, int baseJitterPx = DefaultBaseJitterPx,
        int observationMs = DefaultObservationMs, double fastSpeed = DefaultFastSpeedPxPerSecond,
        double directionConsistency = DefaultDirectionConsistency, int minSamples = DefaultMinSamples)
    {
        _maxTolerancePx = Math.Max(1, maxTolerancePx);
        _baseJitterPx = Math.Clamp(baseJitterPx, 0, _maxTolerancePx);
        _observationMs = Math.Max(1, observationMs);
        _fastSpeed = Math.Max(1, fastSpeed);
        _directionConsistency = Math.Clamp(directionConsistency, 0, 1);
        _minSamples = Math.Max(2, minSamples);
    }

    /// <summary>开始新一轮右键候选：记录按下原点并清空轨迹。</summary>
    public void Reset(int originX, int originY, long timeMs)
    {
        _start = 0;
        _count = 0;
        _originX = originX;
        _originY = originY;
        _lastX = originX;
        _lastY = originY;
        _maxDistance = 0;
        LastDecision = RightMotionDecision.KeepCandidate;
        AddSample(originX, originY, timeMs);
    }

    /// <summary>处理一次鼠标移动事件并返回本轮移动意图判定。</summary>
    public RightMotionDecision Evaluate(int x, int y, long timeMs)
    {
        if (x != _lastX || y != _lastY)
        {
            AddSample(x, y, timeMs);
            _lastX = x;
            _lastY = y;
        }

        var dx = x - _originX;
        var dy = y - _originY;
        var distance = Math.Sqrt((double)dx * dx + (double)dy * dy);
        if (distance > _maxDistance) _maxDistance = distance;

        if (distance > _maxTolerancePx)
        {
            LastDecision = RightMotionDecision.Exceeded;
            return LastDecision;
        }
        if (distance <= _baseJitterPx)
        {
            LastDecision = RightMotionDecision.KeepCandidate;
            return LastDecision;
        }

        // 最近观察窗口内的首尾距离除以累计移动距离作为方向一致性，累计路径长度除以时间跨度作为速度。
        var cutoff = timeMs - _observationMs;
        var newest = _count - 1;
        var oldest = newest;
        while (oldest > 0 && _samples[LogicalIndex(oldest - 1)].TimeMs >= cutoff) oldest--;
        var sampleCount = newest - oldest + 1;
        if (sampleCount < _minSamples)
        {
            LastDecision = RightMotionDecision.KeepCandidate;
            return LastDecision;
        }

        var first = _samples[LogicalIndex(oldest)];
        var previousX = first.X;
        var previousY = first.Y;
        double path = 0;
        for (var i = oldest + 1; i <= newest; i++)
        {
            var sample = _samples[LogicalIndex(i)];
            var stepX = sample.X - previousX;
            var stepY = sample.Y - previousY;
            path += Math.Sqrt((double)stepX * stepX + (double)stepY * stepY);
            previousX = sample.X;
            previousY = sample.Y;
        }
        var last = _samples[LogicalIndex(newest)];
        var spanX = last.X - first.X;
        var spanY = last.Y - first.Y;
        var displacement = Math.Sqrt((double)spanX * spanX + (double)spanY * spanY);
        var spanMs = last.TimeMs - first.TimeMs;
        var speed = spanMs > 0
            ? path * 1000.0 / spanMs
            : path > 0 ? double.PositiveInfinity : 0;
        var consistency = path > 0 ? displacement / path : 0;

        LastDecision = speed >= _fastSpeed && consistency >= _directionConsistency
            ? RightMotionDecision.DragIntent
            : RightMotionDecision.KeepCandidate;
        return LastDecision;
    }

    private void AddSample(int x, int y, long timeMs)
    {
        if (_count < Capacity)
        {
            _samples[(_start + _count) % Capacity] = new Sample(x, y, timeMs);
            _count++;
            return;
        }
        _samples[_start] = new Sample(x, y, timeMs);
        _start = (_start + 1) % Capacity;
    }

    private int LogicalIndex(int index) => (_start + index) % Capacity;
}
