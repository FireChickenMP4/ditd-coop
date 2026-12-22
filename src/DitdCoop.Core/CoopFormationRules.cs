using System;
using System.Collections.Generic;

namespace DitdCoop.Core;

/// <summary>
/// 前后排站位与层级纯逻辑规则：0 号为前排（靠近敌人），后续索引沿同一水平线向左排列，
/// 后排 sortingOrder 每级降低 2，供视觉替身与 L1 边界测试共用。
/// </summary>
public static class CoopFormationRules
{
    public const float DefaultSlotOffsetX = -1.55f;
    public const float DefaultSlotOffsetY = 0.0f;
    public const int SortingOrderStep = 2;

    public static (float X, float Y) ComputeSlotOffset(int orderIndex, float offsetX = DefaultSlotOffsetX, float offsetY = DefaultSlotOffsetY)
    {
        int idx = Math.Max(0, orderIndex);
        return (offsetX * idx, offsetY * idx);
    }

    public static int ResolveOrderIndex(IReadOnlyList<int> attackOrder, int playerId, int fallbackIndex = 0)
    {
        if (attackOrder == null) return Math.Max(0, fallbackIndex);
        for (int i = 0; i < attackOrder.Count; i++)
        {
            if (attackOrder[i] == playerId) return i;
        }
        return Math.Max(0, fallbackIndex);
    }

    public static int SortingOrderForSlot(int baseSortingOrder, int orderIndex)
    {
        return baseSortingOrder - SortingOrderStep * Math.Max(0, orderIndex);
    }

    public static string FormatSlotLabel(int orderIndex)
    {
        int n = Math.Max(0, orderIndex) + 1;
        return n == 1 ? "1st" : n == 2 ? "2nd" : n == 3 ? "3rd" : $"{n}th";
    }
}
