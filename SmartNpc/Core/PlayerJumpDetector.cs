namespace SmartNpc.Core;

/// <summary>四槽共享一次离地检测。只在离地上升的首帧返回速度，错过不补跳。</summary>
internal sealed class PlayerJumpDetector
{
    private uint _territory;
    private float? _lastY;
    private float _smoothVy;
    private bool _grounded;

    public void Reset()
    {
        _lastY = null;
        _smoothVy = 0;
        _grounded = false;
    }

    public float? Sample(uint territory, float y, float ground, float delta, float speed, bool mounted)
    {
        if (mounted || !float.IsFinite(y) || !float.IsFinite(ground) || !float.IsFinite(delta)
            || delta <= 0 || delta > .25f)
        {
            Reset();
            return null;
        }

        if (_territory != territory) Reset();
        _territory = territory;
        var rise = y - (_lastY ?? y);
        var vy = rise / delta;
        _lastY = y;
        _smoothVy = (_smoothVy + vy) * .5f;

        // 上楼时垂直速度也可能很大。保留原离地迟滞，不跟随下坠、疾移或传送。
        float height = y - ground;
        bool takeoff = _grounded && height > .35f && _smoothVy > 1.5f && rise is > 0 and < 1.5f && speed < 8f;
        if (height < .15f) _grounded = true;
        else if (height > .35f) _grounded = false;
        return takeoff ? vy : null;
    }
}
