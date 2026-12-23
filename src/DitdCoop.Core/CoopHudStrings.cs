using System;
using System.Collections.Generic;

namespace DitdCoop.Core;

/// <summary>HUD 语言覆盖模式：Auto 跟随游戏原生语言，其余强制指定。</summary>
public enum CoopHudLanguageMode
{
    Auto = 0,
    ZhCN = 1,
    EnUS = 2,
}

/// <summary>解析后的实际 HUD 语言。</summary>
public enum CoopHudLanguage
{
    ZhCN = 0,
    EnUS = 1,
}

/// <summary>
/// 原生 HUD 纯逻辑本地化字典（零 Unity 依赖）：统一前后排名牌、按钮、状态徽标、
/// 节点名与状态提示，供运行时 HUD 与 L1 单测共用。
/// </summary>
public static class CoopHudStrings
{
    public static CoopHudLanguageMode ParseMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return CoopHudLanguageMode.Auto;
        switch (raw!.Trim().ToLowerInvariant())
        {
            case "zh":
            case "zh-cn":
            case "zhcn":
            case "cn":
                return CoopHudLanguageMode.ZhCN;
            case "en":
            case "en-us":
            case "enus":
            case "english":
                return CoopHudLanguageMode.EnUS;
            case "auto":
            default:
                return CoopHudLanguageMode.Auto;
        }
    }

    public static string NormalizeMode(CoopHudLanguageMode mode)
    {
        return mode switch
        {
            CoopHudLanguageMode.ZhCN => "zh",
            CoopHudLanguageMode.EnUS => "en",
            _ => "auto",
        };
    }

    public static string ModePreferenceValue(CoopHudLanguageMode mode) => NormalizeMode(mode);

    public static CoopHudLanguage Resolve(CoopHudLanguageMode mode, bool gameIsChinese)
    {
        return mode switch
        {
            CoopHudLanguageMode.ZhCN => CoopHudLanguage.ZhCN,
            CoopHudLanguageMode.EnUS => CoopHudLanguage.EnUS,
            _ => gameIsChinese ? CoopHudLanguage.ZhCN : CoopHudLanguage.EnUS,
        };
    }

    public static string ResolveCode(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "zh-CN" : "en";

    public static bool IsChinese(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN;

    public static string LanguageButtonLabel(CoopHudLanguageMode mode, bool gameIsChinese)
    {
        return mode switch
        {
            CoopHudLanguageMode.ZhCN => "HUD Lang: 中文",
            CoopHudLanguageMode.EnUS => "HUD Lang: EN",
            _ => gameIsChinese ? "HUD Lang: Auto (中文)" : "HUD Lang: Auto (EN)",
        };
    }

    public static string FormatSlotLabel(int orderIndex, CoopHudLanguage language)
    {
        if (language != CoopHudLanguage.ZhCN) return CoopFormationRules.FormatSlotLabel(orderIndex);
        int n = Math.Max(0, orderIndex) + 1;
        return n == 1 ? "1前" : $"{n}后";
    }

    public static string PartyLabel(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN ? "队友" : "Party";

    public static string PartyToggleGlyph(bool expanded) => expanded ? "v" : ">";

    public static string FormatPartyCollapsed(int remotePlayerId, int remoteHp, int remoteMaxHp, CoopHudLanguage language, bool expanded = false)
    {
        string glyph = PartyToggleGlyph(expanded);
        string label = PartyLabel(language);
        if (remotePlayerId <= 0 || remoteMaxHp <= 0) return $"[{label} {glyph}]";
        return $"[{label} P{remotePlayerId}:{remoteHp}/{remoteMaxHp} {glyph}]";
    }

    public static string SwapButton(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN ? "[换]" : "[Swap]";
    public static string BoardButton(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN ? "[棋盘]" : "[Board]";
    public static string GiftHint(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN ? "[点击赠骰]" : "[Click: Gift]";
    public static string TeammateBoardTitle(int playerId, string? characterName, CoopHudLanguage language)
    {
        string who = string.IsNullOrWhiteSpace(characterName) ? "Cinder" : characterName!;
        // 选骰阶段可直接拖骰赠送到队友棋盘，标题不再标注「只读」以免误导。
        return language == CoopHudLanguage.ZhCN
            ? $"查看 P{playerId} · {who} 的棋盘"
            : $"Viewing P{playerId} · {who}'s Board";
    }
    public static string TeammateBoardBackShort(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "[返回]" : "[Back]";
    public static string TeammateBoardBack(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "[返回我的棋盘]" : "[Back to My Board]";
    public static string TeammateBoardWaiting(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "等待队友棋盘同步..." : "Waiting for teammate board sync...";
    public static string TeammateBoardHandLabel(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "手牌" : "Hand";
    public static string TeammateBoardEmptyHint(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "选择手牌后点击空位精准赠骰" : "Select a hand die, then click an empty slot to gift";
    public static string GiftToSlotToast(string diceType, int faceValue, int targetPlayerId, int x, int y, CoopHudLanguage language)
    {
        return language == CoopHudLanguage.ZhCN
            ? $"已赠 {diceType} {faceValue} -> P{targetPlayerId} ({x},{y})"
            : $"Gifted {diceType} {faceValue} -> P{targetPlayerId} ({x},{y})";
    }
    public static string DumpSnapshotButton(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "[导出日志快照]" : "[Dump Snapshot]";
    public static string DumpSnapshotToast(string path, CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? $"日志快照已导出: {path}" : $"Diagnostics snapshot saved: {path}";
    public static string TeammateBoardToggleLabel(bool open, CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN
            ? $"队友棋盘: {(open ? "开" : "关")}"
            : $"Teammate Board: {(open ? "On" : "Off")}";
    public static string EvenButton(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN ? "[均分]" : "[Even]";
    public const string Plus1Button = "[+1]";
    public const string Plus3Button = "[+3]";
    public static string DonatePrefix(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN ? "分血" : "Donate";

    public static string ReadyBadge(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN ? "准备" : "READY";
    public static string DownedBadge(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN ? "倒地" : "DOWNED";
    public static string OfflineBadge(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN ? "掉线" : "OFFLINE";
    public static string RejoinBadge(CoopHudLanguage language) => language == CoopHudLanguage.ZhCN ? "重连中" : "REJOIN";

    public static string FormatWaitBadge(string nodeType, CoopHudLanguage language)
    {
        string node = LocalizeNodeName(nodeType, language);
        return language == CoopHudLanguage.ZhCN ? $"等待:{node}" : $"WAIT:{node}";
    }

    public static string LocalizeNodeName(string? nodeType, CoopHudLanguage language)
    {
        string raw = (nodeType ?? string.Empty).Trim();
        if (raw.Length == 0) return language == CoopHudLanguage.ZhCN ? "节点" : "node";
        if (language != CoopHudLanguage.ZhCN) return raw;
        return raw switch
        {
            "Shop" => "商店",
            "Event" => "事件",
            "BattleReward" => "战后奖励",
            "Loot" => "战利品",
            "AreaFinish" => "区域切换",
            "Battle" => "战斗",
            "EliteBattle" => "精英战斗",
            "BossBattle" => "首领战斗",
            "MapBattle" => "战斗",
            "MapEliteBattle" => "精英战斗",
            "MapBossBattle" => "首领战斗",
            "Rest" => "休息",
            "node" => "节点",
            _ => raw,
        };
    }

    public static string FormatCardTitle(int playerId, string characterName, bool isLocal, CoopHudLanguage language)
    {
        string who = string.IsNullOrWhiteSpace(characterName) ? "Cinder" : characterName;
        string label = $"P{playerId} · {who}";
        if (isLocal) label += language == CoopHudLanguage.ZhCN ? " (你)" : " (You)";
        return label;
    }

    public static string FormatCardHp(int hp, int maxHp, int block, CoopHudLanguage language)
    {
        return language == CoopHudLanguage.ZhCN
            ? $"生命 {hp}/{maxHp}  护盾 {block}"
            : $"HP {hp}/{maxHp}  Blk {block}";
    }

    public static string FormatCardBattle(int energy, int hand, int board, int orderIndex, CoopHudLanguage language)
    {
        return $"E:{energy} H:{hand} B:{board} [{FormatSlotLabel(orderIndex, language)}]";
    }

    public static string FormatWorldName(string characterName, int orderIndex, CoopHudLanguage language)
    {
        string who = string.IsNullOrWhiteSpace(characterName) ? "Cinder" : characterName;
        return $"{who} [{FormatSlotLabel(orderIndex, language)}]";
    }

    public static string FormatDownedHeadLabel(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "[倒地]" : "[DOWNED]";

    public static string FormatHpHeadText(int hp, CoopHudLanguage language)
    {
        return hp.ToString();
    }

    public static string FormatHpWithMaxHeadText(int hp, int maxHp, CoopHudLanguage language)
    {
        return maxHp > 0 ? $"{hp}/{maxHp}" : hp.ToString();
    }

    public static string GiftedToast(string diceType, int faceValue, int targetPlayerId, CoopHudLanguage language)
    {
        return language == CoopHudLanguage.ZhCN
            ? $"已赠送 {diceType} {faceValue} -> P{targetPlayerId}"
            : $"Gifted {diceType} {faceValue} -> P{targetPlayerId}";
    }

    public static string GiftFailedToast(string reason, CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? $"赠骰失败: {reason}" : $"Gift failed: {reason}";

    public static string GiftedDieToast(int targetPlayerId, CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? $"已赠送骰子 -> P{targetPlayerId}" : $"Gifted die -> P{targetPlayerId}";

    public static string DonatedToast(int amount, int targetPlayerId, CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? $"已分血 +{amount} -> P{targetPlayerId}" : $"Donated +{amount} -> P{targetPlayerId}";

    public static string DonateFailedToast(string reason, CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? $"分血失败: {reason}" : $"Donate failed: {reason}";

    public static string UsedPotionToast(string title, int targetPlayerId, CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? $"已使用 {title} -> P{targetPlayerId}" : $"Used {title} -> P{targetPlayerId}";

    public static string UsedAttachedPotionToast(int potionIndex, CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? $"已使用附着药水 #{potionIndex}" : $"Used attached potion #{potionIndex}";

    public static string PotionFailedToast(string reason, CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? $"药水失败: {reason}" : $"Potion failed: {reason}";

    public static string SwapRequestedToast(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "已请求交换受击顺序" : "Requested attack order swap";

    public static string SwapUnavailableToast(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "当前无法换位" : "Swap unavailable";

    public static string TopDisconnected(string who, string characterName, CoopHudLanguage language)
    {
        string suffix = string.IsNullOrWhiteSpace(characterName) ? string.Empty : $" ({characterName})";
        return language == CoopHudLanguage.ZhCN
            ? $"{who}{suffix} 已掉线 - 等待重连..."
            : $"{who}{suffix} Disconnected - Waiting for rejoin...";
    }

    public static string TopLocalDisconnected(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "与房主断开连接 - 等待重连..." : "Disconnected from Host - Waiting for rejoin...";

    public static string TopDowned(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "你已倒地 - 正在观战队友..." : "You are DOWNED - spectating teammate...";

    public static string TopWaitingTeammateTurn(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "等待队友结束回合..." : "Waiting for teammate to finish turn...";

    public static string TopWaitingTurnResolution(CoopHudLanguage language)
        => language == CoopHudLanguage.ZhCN ? "等待回合结算..." : "Waiting for turn resolution...";

    public static string LocalizeStatusNotice(string? notice, CoopHudLanguage language)
    {
        string raw = (notice ?? string.Empty).Trim();
        if (raw.Length == 0 || language != CoopHudLanguage.ZhCN) return raw;
        switch (raw)
        {
            case "Host: pick next map tile":
                return "房主: 选择下一个地图节点";
            case "Waiting for Host to pick next map tile...":
                return "等待房主选择下一个地图节点...";
            case "Peer disconnected - barriers unlocked":
                return "队友掉线 - 屏障已解除";
            case "Waiting for Host to finish...":
                return "等待房主完成...";
            case "Waiting for teammate to finish node...":
                return "等待队友完成节点...";
            case "Waiting for teammates to finish node...":
                return "等待队友们完成节点...";
            case "Applying host map move...":
                return "正在应用房主地图移动...";
        }
        if (raw.StartsWith("Victory:", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("Defeat:", StringComparison.OrdinalIgnoreCase))
        {
            bool victory = raw.StartsWith("Victory:", StringComparison.OrdinalIgnoreCase);
            string outcomePrefix = victory ? "Victory:" : "Defeat:";
            string body = raw.Substring(outcomePrefix.Length).Trim();
            body = body.Replace("| Area ", "| 区域 ").Replace("| Battles ", "| 战斗 ");
            return $"{(victory ? "胜利" : "失败")}: {body}";
        }
        string prefix = "Waiting for ";
        if (raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            int finishIdx = raw.IndexOf(" to finish ", StringComparison.OrdinalIgnoreCase);
            if (finishIdx > prefix.Length)
            {
                string who = raw.Substring(prefix.Length, finishIdx - prefix.Length);
                string tail = raw.Substring(finishIdx + " to finish ".Length);
                string type = tail.EndsWith("...", StringComparison.Ordinal) ? tail.Substring(0, tail.Length - 3) : tail;
                string localizedType = LocalizeNodeName(type, language);
                if (who.Equals("teammate", StringComparison.OrdinalIgnoreCase))
                    return $"等待队友完成{localizedType}...";
                if (who.Equals("teammates", StringComparison.OrdinalIgnoreCase))
                    return $"等待队友们完成{localizedType}...";
                return $"等待 {who} 完成{localizedType}...";
            }
        }
        return raw;
    }

    /// <summary>返回全量中文 HUD 用字去重集合，供运行时字体自检与 L1 测试断言 missing_cjk_count == 0。</summary>
    public static HashSet<char> GetAllChineseSampleChars()
    {
        // 与 CoopHudStrings / CoopNativeHud / CoopOverlayUi 中所有中文文案保持同步；
        // 新增中文文案时需同步补充本表，运行时 NativeHud 会逐字校验字体覆盖。
        const string samples =
            "一下与个中主事交们件休位你使倒准出击分切利前动励区友受只合同后命品商回图在地均域增备失奖子" +
            "完导屏已序应店开当待志快息成我战房手护抽择换掉接文斗断无日束板查棋正步水求法满点照牌生用的" +
            "益盘盾看着移空等算精线结能节英药血观解请读败赠返连送选重量队附除障面顺领首骰关展收缩放";
        return new HashSet<char>(samples);
    }

    public static string BuildPotionEffectSummary(IEnumerable<(string Kind, int Amount, bool Full)> effects, string fallback, CoopHudLanguage language)
    {
        var parts = new List<string>();
        foreach ((string kind, int amount, bool full) in effects)
        {
            switch (kind)
            {
                case "Block": parts.Add(language == CoopHudLanguage.ZhCN ? $"+{amount} 护盾" : $"+{amount} Blk"); break;
                case "Heal": parts.Add(language == CoopHudLanguage.ZhCN ? $"+{amount} 生命" : $"+{amount} HP"); break;
                case "HealFull": parts.Add(language == CoopHudLanguage.ZhCN ? "回满生命" : "Full HP"); break;
                case "Energy": parts.Add(language == CoopHudLanguage.ZhCN ? $"+{amount} 能量" : $"+{amount} E"); break;
                case "DrawDice": parts.Add(language == CoopHudLanguage.ZhCN ? $"+{amount} 抽骰" : $"+{amount} Draw"); break;
                case "AddPlayerModifier": parts.Add(language == CoopHudLanguage.ZhCN ? $"+{amount} 增益" : $"+{amount} Buff"); break;
            }
        }
        return parts.Count > 0 ? string.Join("/", parts) : fallback;
    }
}
