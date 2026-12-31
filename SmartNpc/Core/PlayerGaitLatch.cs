using System.Numerics;

namespace SmartNpc.Core;

/// <summary>每帧采样玩家水平速度，供主 NPC 和副 NPC 管理器各自使用。</summary>
internal sealed class PlayerGaitLatch
{
    private Vector2? _lastPosition;
    private uint _territory;
    private const float StopDelay = .038f;
    private const float MaxSampleInterval = .1f;
    private float _stopAfter = StopDelay;
    private float _quiet;
    private Vector3 _velocity;
    // 连续零位移后立即撤销随动速度。步态仍单独平滑，避免单个缺帧切换走跑。
    public Vector3 Velocity => _velocity;
    public float Speed { get; private set; }
    public float RawSpeed { get; private set; }
    public bool IsRunning { get; private set; }

    public void Reset()
    {
        _lastPosition = null;
        _velocity = default;
        _quiet = 0;
        _stopAfter = StopDelay;
        Speed = RawSpeed = 0;
        IsRunning = false;
    }

    public void Sample(Vector3 position, float delta, uint territory)
    {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Z) || !float.IsFinite(delta) || delta <= 0)
        {
            Reset();
            return;
        }

        // 地图之间的坐标差、首次召唤前的位移都不是奔跑速度。
        if (_territory != territory) Reset();
        _territory = territory;
        var here = new Vector2(position.X, position.Z);
        if (_lastPosition is { } previous)
        {
            // 渲染帧率可能远高于坐标刷新率。等一个实测采样周期再判停，
            // 保留实际间隔用于下一次测速，长时间静止则从新的一帧重新算起。
            var sampleTime = delta;
            if (here == previous)
            {
                _quiet = MathF.Min(MaxSampleInterval, _quiet + delta);
                if (_quiet < _stopAfter) return;
            }
            else
            {
                if (_quiet < MaxSampleInterval) sampleTime += _quiet;
                else
                {
                    // 久站后的首个坐标可能已经合并了多帧位移。只对半米内且
                    // 超出单帧跑速的样本按最长采样周期保守估速，避免误判成传送。
                    // 大幅跳变仍由下方速度保护和足迹中断逻辑处理。
                    float distance = Vector2.Distance(previous, here);
                    if (distance <= .5f && distance > 9f * delta)
                        sampleTime = MaxSampleInterval;
                }
                _stopAfter = Math.Clamp(sampleTime, StopDelay, MaxSampleInterval);
                _quiet = 0;
            }
            var step = (here - previous) / MathF.Max(sampleTime, 0.001f);
            RawSpeed = step.Length();
            if (delta > .25f || !float.IsFinite(RawSpeed) || RawSpeed > 30f)
            {
                Reset();
                _lastPosition = here;
                return;
            }
            var blend = 1 - MathF.Exp(-sampleTime / .09f);
            var measured = new Vector3(step.X, 0, step.Y);
            // 急折返时旧速度仍会指向玩家身后约 60 毫秒，使迎面让行判断反向。
            // 只去掉逆着当前位移的分量。保留横向平滑和独立的步态迟滞。
            var projection = Vector3.Dot(_velocity, measured);
            if (RawSpeed >= .35f && projection < 0)
                _velocity -= measured * (projection / measured.LengthSquared());
            _velocity = _quiet > 0 ? default : Vector3.Lerp(_velocity, measured, blend);
            Speed = float.Lerp(Speed, RawSpeed, blend);
            IsRunning = IsRunning
                ? Speed >= MotionTuning.RunGaitThreshold - 0.35f
                : Speed >= MotionTuning.RunGaitThreshold + 0.35f;
        }
        _lastPosition = here;
    }
}
