namespace SoundVault.App.Audio;

/// <summary>引擎某一刻的播放狀態。Epoch 於起播或跳轉時遞增，讓光標知道該直接跳到新位置。</summary>
public readonly record struct PlayheadSample(
    double PositionMs, double StartMs, double LengthMs, bool Loops, double Speed, int Epoch);

/// <summary>
/// 播放光標的平滑時鐘。
///
/// 音訊位置只在聲卡每次取資料時前進（約 10ms 一格），直接拿來畫會時快時慢；短音效一格就是十幾像素。
/// 這裡改用畫面時間推進，再緩慢校正到音訊位置：每幀步距均勻，長時間也不會偏離聲音。
/// </summary>
public sealed class PlayheadClock
{
    private const double CorrectionMs = 400;   // 校正時間常數：越大越平滑，越小越貼近音訊
    private const double SnapMs = 120;         // 差距超過這個值就直接對齊，不慢慢追

    private double _pos;
    private double _lastFrameMs;
    private int _epoch;
    private bool _running;

    public void Reset() => _running = false;

    /// <summary>以畫面時間 frameMs 推進，回傳這一幀光標該在的檔案毫秒。</summary>
    public double Advance(double frameMs, in PlayheadSample s)
    {
        double dt = frameMs - _lastFrameMs;
        _lastFrameMs = frameMs;

        if (!_running || s.Epoch != _epoch || dt < 0)
        {
            _running = true;
            _epoch = s.Epoch;
            return _pos = s.PositionMs;
        }

        bool wraps = s.Loops && s.LengthMs > 0;
        double next = _pos + dt * s.Speed;
        double err = s.PositionMs - next;
        // 循環時取最短方向的差距，否則接縫處會誤判成差了一整圈
        if (wraps) err -= s.LengthMs * Math.Round(err / s.LengthMs);

        if (Math.Abs(err) > SnapMs * Math.Max(1.0, s.Speed)) next = s.PositionMs;
        else next = Math.Max(_pos, next + err * (1 - Math.Exp(-dt / CorrectionMs)));   // 校正時也不倒退

        if (wraps)
        {
            double rel = (next - s.StartMs) % s.LengthMs;
            next = s.StartMs + (rel < 0 ? rel + s.LengthMs : rel);
        }
        else if (s.LengthMs > 0) next = Math.Min(next, s.StartMs + s.LengthMs);

        return _pos = next;
    }
}
