using System.Collections.Generic;
using DitdCoop.Protocol;

namespace DitdCoop.Core;

public enum GiftDiceStatus
{
    Pending,
    Placed,
    Rejected,
}

public sealed record GiftDiceRecord(
    string GiftId,
    int BattleId,
    int TurnNumber,
    int FromPlayerId,
    int ToPlayerId,
    string DiceType,
    int FaceValue,
    int EnergyCost,
    int SlotX,
    int SlotY,
    GiftDiceStatus Status,
    IReadOnlyList<string>? Properties = null);

/// <summary>
/// 跨玩家赠骰与药水支援的纯规则管理器：
/// 用 GiftId/SupportId 幂等去重，并保证同一赠骰最多被拒绝一次，
/// 避免重复 Reject 触发多次手牌与能量退还。
/// </summary>
public sealed class CoopSupportManager
{
    private readonly Dictionary<string, GiftDiceRecord> _gifts = new();
    private readonly HashSet<string> _processedSupportPotionIds = new();

    /// <summary>登记一次赠骰请求；同一 GiftId 只接受首次登记。</summary>
    public bool TryRegisterGiftPlace(GiftDicePlaceMessage msg, out GiftDiceRecord? record)
    {
        record = null;
        if (msg == null) return false;
        if (string.IsNullOrWhiteSpace(msg.GiftId)) return false;
        if (msg.FromPlayerId <= 0 || msg.ToPlayerId <= 0) return false;
        if (msg.FromPlayerId == msg.ToPlayerId) return false;
        if (string.IsNullOrWhiteSpace(msg.CompressedDice)) return false;
        if (msg.EnergyCost < 0) return false;
        if (_gifts.ContainsKey(msg.GiftId)) return false;

        record = new GiftDiceRecord(
            msg.GiftId,
            msg.BattleId,
            msg.TurnNumber,
            msg.FromPlayerId,
            msg.ToPlayerId,
            msg.DiceType ?? string.Empty,
            msg.FaceValue,
            msg.EnergyCost,
            msg.PreferredSlotX,
            msg.PreferredSlotY,
            GiftDiceStatus.Pending,
            msg.Properties == null ? null : new List<string>(msg.Properties));
        _gifts[msg.GiftId] = record;
        return true;
    }

    /// <summary>仅允许 Pending 赠骰转为 Placed，并记录实际落点。</summary>
    public bool TryMarkGiftPlaced(GiftDiceAckMessage ack, out GiftDiceRecord? updated)
    {
        updated = null;
        if (ack == null) return false;
        if (string.IsNullOrWhiteSpace(ack.GiftId)) return false;
        if (!_gifts.TryGetValue(ack.GiftId, out GiftDiceRecord? existing)) return false;
        if (existing.Status != GiftDiceStatus.Pending) return false;

        updated = existing with
        {
            SlotX = ack.ActualSlotX,
            SlotY = ack.ActualSlotY,
            Status = GiftDiceStatus.Placed,
        };
        _gifts[ack.GiftId] = updated;
        return true;
    }

    /// <summary>
    /// Pending/Placed 赠骰最多被拒绝一次；重复 Reject 返回 false，防止二次退还。
    /// </summary>
    public bool TryRejectGift(GiftDiceRejectMessage reject, out GiftDiceRecord? updated)
    {
        updated = null;
        if (reject == null) return false;
        if (string.IsNullOrWhiteSpace(reject.GiftId)) return false;
        if (!_gifts.TryGetValue(reject.GiftId, out GiftDiceRecord? existing)) return false;
        if (existing.Status == GiftDiceStatus.Rejected) return false;

        updated = existing with { Status = GiftDiceStatus.Rejected };
        _gifts[reject.GiftId] = updated;
        return true;
    }

    public bool TryGetGift(string giftId, out GiftDiceRecord? record)
    {
        record = null;
        if (string.IsNullOrWhiteSpace(giftId)) return false;
        if (!_gifts.TryGetValue(giftId, out GiftDiceRecord? existing)) return false;
        record = existing;
        return true;
    }

    /// <summary>返回指定战斗与回合仍有效的赠骰只读快照。</summary>
    public IReadOnlyList<GiftDiceRecord> GetActiveGifts(int battleId, int turnNumber)
    {
        var active = new List<GiftDiceRecord>();
        foreach (GiftDiceRecord gift in _gifts.Values)
        {
            if (gift.BattleId != battleId || gift.TurnNumber != turnNumber) continue;
            if (gift.Status == GiftDiceStatus.Rejected) continue;
            active.Add(gift);
        }
        return active.ToArray();
    }

    /// <summary>登记一次药水支援；空编号或重复编号均视为无效。</summary>
    public bool TryRecordSupportPotion(string supportId)
    {
        if (string.IsNullOrWhiteSpace(supportId)) return false;
        return _processedSupportPotionIds.Add(supportId.Trim());
    }

    public void ClearBattleState()
    {
        _gifts.Clear();
        _processedSupportPotionIds.Clear();
    }

    /// <summary>清理已结束回合及更早回合的赠骰记录，避免旧回合记录长期占用内存。</summary>
    public void ClearTurnGifts(int battleId, int completedTurnNumber)
    {
        var expired = new List<string>();
        foreach (KeyValuePair<string, GiftDiceRecord> pair in _gifts)
        {
            if (pair.Value.BattleId == battleId && pair.Value.TurnNumber <= completedTurnNumber)
                expired.Add(pair.Key);
        }
        foreach (string key in expired)
            _gifts.Remove(key);
    }
}
