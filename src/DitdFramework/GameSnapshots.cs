using System.Collections.Generic;

namespace DitdFramework;

/// <summary>
/// 棋盘格位通用快照（框架层数据模型，与联机协议解耦，供第三方 Mod 只读访问棋盘状态）。
/// </summary>
public sealed record BoardSlotSnapshot(
    int X,
    int Y,
    bool Active,
    bool Locked,
    bool Occupied,
    string CompressedDice = "",
    string DiceType = "",
    int FaceIndex = 0,
    int FaceValue = 0,
    int EffectiveValue = 0,
    List<string>? Properties = null,
    int FromPlayerId = 0,
    float VisualX = 0f,
    float VisualY = 0f,
    bool HasVisualPos = false,
    float VisualWidth = 0f,
    float VisualHeight = 0f);

/// <summary>
/// 手牌骰子通用快照（框架层数据模型，与联机协议解耦）。
/// </summary>
public sealed record HandDiceSnapshot(
    int HandIndex,
    string CompressedDice,
    string DiceType,
    int FaceIndex,
    int FaceValue,
    int EnergyCost,
    List<string>? Properties = null);
