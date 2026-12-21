using System;

namespace DitdCoop.Core;

/// <summary>合作模式生命与匀血规则，纯函数便于脱离游戏单元测试。</summary>
public static class CoopHealthRules
{
    // 复活后保留 1 HP，避免复活即倒地的循环
    public const int FreeReviveHp = 1;

    /// <summary>敌人血量随人数线性放大：单人保持原版，双人 2n+1、三人 3n+1，结果钳制在 int 上限内。</summary>
    public static int ScaleEnemyMaxHp(int baseHp, int playerCount)
    {
        if (baseHp <= 0 || playerCount <= 1) return baseHp;
        long scaled = (long)baseHp * playerCount + 1;
        return checked((int)Math.Min(int.MaxValue, scaled));
    }

    /// <summary>
    /// 计算自愿匀血实际转移量：1:1 无损，捐赠方至少保留 1 HP，且不超过受赠方剩余血量缺口。
    /// </summary>
    public static int ComputeVoluntaryDonation(int donorCurrentHp, int recipientCurrentHp, int recipientMaxHp, int requestedAmount)
    {
        if (donorCurrentHp <= 1 || recipientMaxHp <= 0 || requestedAmount <= 0) return 0;
        // 先钳制到非负，避免负血量或极端数值造成缺口溢出
        int clampedRecipientHp = Math.Max(0, recipientCurrentHp);
        int recipientGap = Math.Max(0, recipientMaxHp - clampedRecipientHp);
        if (recipientGap <= 0) return 0;

        int donorSurplus = donorCurrentHp - 1;
        return Math.Min(Math.Min(requestedAmount, donorSurplus), recipientGap);
    }

    /// <summary>
    /// 战斗结束后的生命修正：死亡玩家免费复活到 1 HP（受上限约束），存活玩家原样保留不扣血。
    /// </summary>
    public static int ComputePostBattleReviveHp(int currentHp, int maxHp)
    {
        if (maxHp <= 0) return 0;
        if (currentHp <= 0) return Math.Min(FreeReviveHp, maxHp);
        return currentHp;
    }
}
