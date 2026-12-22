using System;

namespace DitdCoop.Core;

/// <summary>
/// 手牌选中与左键按下/松手状态跟踪器（纯状态机便于离线单测）：
/// 缓存上一帧选中态，兜底原生在 MouseButtonUp(0) 同帧先行清空 SelectedDice 的时序竞态。
/// </summary>
public sealed class GiftPointerTracker
{
    public int SelectedHandIndex { get; private set; } = -1;
    public string SelectedDiceType { get; private set; } = string.Empty;
    public int SelectedFaceValue { get; private set; }
    public int PreviousSelectedHandIndex { get; private set; } = -1;
    public bool GiftHighlightActive { get; private set; }
    public bool DragActive { get; private set; }
    public bool PointerUpThisFrame { get; private set; }
    public int LastReleaseHandIndex => _releaseHandIndex;

    private bool _prevHighlightActive;
    private string _prevDiceType = string.Empty;
    private int _prevFaceValue;
    private bool _pointerWasDown;
    private int _dragHandIndex = -1;
    private string _dragDiceType = string.Empty;
    private int _dragFaceValue;
    private int _releaseHandIndex = -1;
    private string _releaseDiceType = string.Empty;
    private int _releaseFaceValue;
    private int _releaseFrame = -1;

    public void Update(
        bool selectDice,
        bool hasSelected,
        int handIndex,
        string? diceType,
        int faceValue,
        bool avatarsPresent,
        bool pointerDown,
        bool pointerHeld,
        bool pointerUp,
        int frame)
    {
        PointerUpThisFrame = pointerUp;
        PreviousSelectedHandIndex = SelectedHandIndex;
        _prevHighlightActive = GiftHighlightActive;
        _prevDiceType = SelectedDiceType;
        _prevFaceValue = SelectedFaceValue;

        if (selectDice && hasSelected && handIndex >= 0)
        {
            _dragHandIndex = handIndex;
            _dragDiceType = diceType ?? string.Empty;
            _dragFaceValue = faceValue;
            if (pointerDown || pointerHeld) _pointerWasDown = true;
            DragActive = avatarsPresent;
            _releaseHandIndex = -1;
            _releaseFrame = -1;
        }
        else if (!selectDice)
        {
            ResetDrag();
        }
        else if (!pointerHeld)
        {
            if (pointerUp && _pointerWasDown && avatarsPresent)
            {
                int releaseIndex = PreviousSelectedHandIndex >= 0 ? PreviousSelectedHandIndex : _dragHandIndex;
                if (releaseIndex >= 0)
                {
                    _releaseHandIndex = releaseIndex;
                    _releaseDiceType = _prevHighlightActive ? _prevDiceType : _dragDiceType;
                    _releaseFaceValue = _prevHighlightActive ? _prevFaceValue : _dragFaceValue;
                    _releaseFrame = frame;
                }
            }
            ResetDrag();
        }
        else
        {
            // 按住期间原生清空选中态：取消拖拽缓存，防止松手时用过期索引误赠
            ResetDrag();
        }

        GiftHighlightActive = selectDice && hasSelected && handIndex >= 0 && avatarsPresent;
        SelectedHandIndex = GiftHighlightActive ? handIndex : -1;
        SelectedDiceType = GiftHighlightActive ? (diceType ?? string.Empty) : string.Empty;
        SelectedFaceValue = GiftHighlightActive ? faceValue : 0;
    }

    private void ResetDrag()
    {
        _pointerWasDown = false;
        DragActive = false;
        _dragHandIndex = -1;
        _dragDiceType = string.Empty;
        _dragFaceValue = 0;
    }

    public bool TryGetReleaseHand(int currentFrame, out int handIndex, out string diceType, out int faceValue)
    {
        handIndex = -1;
        diceType = string.Empty;
        faceValue = 0;
        if (!PointerUpThisFrame) return false;
        if (_releaseHandIndex >= 0 && _releaseFrame >= 0 && currentFrame - _releaseFrame <= 1)
        {
            handIndex = _releaseHandIndex;
            diceType = _releaseDiceType;
            faceValue = _releaseFaceValue;
            return true;
        }
        if (GiftHighlightActive && SelectedHandIndex >= 0)
        {
            handIndex = SelectedHandIndex;
            diceType = SelectedDiceType;
            faceValue = SelectedFaceValue;
            return true;
        }
        return false;
    }

    public void Reset()
    {
        SelectedHandIndex = -1;
        SelectedDiceType = string.Empty;
        SelectedFaceValue = 0;
        PreviousSelectedHandIndex = -1;
        GiftHighlightActive = false;
        DragActive = false;
        PointerUpThisFrame = false;
        _prevHighlightActive = false;
        _prevDiceType = string.Empty;
        _prevFaceValue = 0;
        ResetDrag();
        _releaseHandIndex = -1;
        _releaseDiceType = string.Empty;
        _releaseFaceValue = 0;
        _releaseFrame = -1;
    }
}
