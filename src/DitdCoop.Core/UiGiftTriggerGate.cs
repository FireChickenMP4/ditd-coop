using System;

namespace DitdCoop.Core;

/// <summary>
/// UI 赠骰点击流/拖拽释放流共享去重门：同一手牌骰在短时间窗内只允许触发一次，
/// 避免 Unity Button.onClick 与 Input.GetMouseButtonUp 同帧重复赠骰。
/// </summary>
public sealed class UiGiftTriggerGate
{
    public const long DefaultWindowMs = 300;

    private readonly long _windowMs;
    private int _lastHandIndex = -1;
    private int _lastTargetId;
    private int _lastSlotX;
    private int _lastSlotY;
    private long _lastAcceptedMs = long.MinValue;

    public UiGiftTriggerGate(long windowMs = DefaultWindowMs)
    {
        if (windowMs < 0) throw new ArgumentOutOfRangeException(nameof(windowMs));
        _windowMs = windowMs;
    }

    public bool TryAcquire(int handIndex, long nowMs, int targetPlayerId = 0, int slotX = -1, int slotY = -1)
    {
        if (handIndex < 0) return false;
        if (_lastHandIndex == handIndex
            && _lastTargetId == targetPlayerId
            && _lastSlotX == slotX
            && _lastSlotY == slotY
            && nowMs >= _lastAcceptedMs
            && nowMs - _lastAcceptedMs < _windowMs)
            return false;
        _lastHandIndex = handIndex;
        _lastTargetId = targetPlayerId;
        _lastSlotX = slotX;
        _lastSlotY = slotY;
        _lastAcceptedMs = nowMs;
        return true;
    }

    /// <summary>赠骰失败时释放占用，允许玩家立刻重试同一颗骰子。</summary>
    public void Release(int handIndex)
    {
        if (_lastHandIndex == handIndex)
        {
            _lastHandIndex = -1;
            _lastAcceptedMs = long.MinValue;
        }
    }

    public void Reset()
    {
        _lastHandIndex = -1;
        _lastAcceptedMs = long.MinValue;
    }
}
