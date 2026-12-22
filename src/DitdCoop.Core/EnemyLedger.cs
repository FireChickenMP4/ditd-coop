using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DitdCoop.Protocol;

namespace DitdCoop.Core;

/// <summary>战斗初始化时来自本体的敌人原始数据，血量缩放由账本统一处理。</summary>
public sealed record BaseEnemyInit(
    int Index,
    string Name,
    int BaseMaxHp,
    int CurrentBlock = 0,
    IReadOnlyList<ModifierStateDto>? Modifiers = null);

/// <summary>
/// Host 权威敌人账本：所有玩家的战斗效果意图都经此裁决，输出确定性快照与状态 Hash。
/// 使用列表而非固定字段以天然支持多人，不绑定双人拓扑。
/// </summary>
public sealed class EnemyLedger
{
    private readonly List<EnemyStateDto> _enemies = new();

    public int CurrentBattleId { get; private set; }
    public long Revision { get; private set; }

    /// <summary>清理上一场战斗的敌人与版本，供多战循环切回 InRun 后零污染开启下一战。</summary>
    public void Reset()
    {
        _enemies.Clear();
        CurrentBattleId = 0;
        Revision = 0;
    }

    /// <summary>未初始化或没有敌人时视为未击破，避免把空快照误判成胜利。</summary>
    public bool AreAllEnemiesDefeated => _enemies.Count > 0 && _enemies.All(e => e.IsDead);

    /// <summary>返回只读拷贝快照，防止调用方绕过账本直接改写内部状态。</summary>
    public IReadOnlyList<EnemyStateDto> Enemies => _enemies.Select(CloneEnemy).ToArray();

    /// <summary>
    /// 按当前玩家人数缩放所有敌人血量并建立初始快照；turnNumber 可选，默认首回合。
    /// </summary>
    public (BattleInitMessage BattleInit, EnemyStateDeltaMessage InitialDelta) InitializeBattle(
        int battleId,
        IReadOnlyList<BaseEnemyInit> baseEnemies,
        int playerCount,
        int turnNumber = 1)
    {
        ArgumentNullException.ThrowIfNull(baseEnemies);

        _enemies.Clear();
        foreach (BaseEnemyInit enemy in baseEnemies)
        {
            int scaledMaxHp = CoopHealthRules.ScaleEnemyMaxHp(enemy.BaseMaxHp, playerCount);
            int currentHp = Math.Max(0, scaledMaxHp);
            List<ModifierStateDto> modifiers = enemy.Modifiers != null
                ? new List<ModifierStateDto>(enemy.Modifiers)
                : new List<ModifierStateDto>();
            _enemies.Add(new EnemyStateDto(
                enemy.Index,
                enemy.Name,
                enemy.BaseMaxHp,
                scaledMaxHp,
                currentHp,
                Math.Max(0, enemy.CurrentBlock),
                currentHp <= 0,
                modifiers,
                false));
        }

        CurrentBattleId = battleId;
        Revision = 1;

        EnemyStateDto[] initialEnemies = _enemies.Select(CloneEnemy).ToArray();
        var battleInit = new BattleInitMessage(battleId, turnNumber, new List<EnemyStateDto>(initialEnemies));
        EnemyStateDeltaMessage initialDelta = CreateSnapshot();
        return (battleInit, initialDelta);
    }

    /// <summary>
    /// 裁决一次战斗效果意图并返回最新快照；战斗编号不匹配或无存活敌人时忽略。
    /// </summary>
    public EnemyStateDeltaMessage ApplyIntent(CombatEffectIntentMessage intent)
    {
        ArgumentNullException.ThrowIfNull(intent);

        if (intent.BattleId != CurrentBattleId || _enemies.Count == 0 || !_enemies.Any(e => !e.IsDead))
            return CreateSnapshot();

        // 只有 Damage 允许目标已死或越界时顺延；ForceKill 必须按精确索引命中，
        // 否则重复上报处决会误杀下一个存活敌人。
        bool allowFallback = intent.EffectKind == CombatEffectKind.Damage;
        int targetPos = ResolveTargetPosition(intent.EnemyIndex, allowFallback);
        if (targetPos < 0) return CreateSnapshot();

        EnemyStateDto target = _enemies[targetPos];
        EnemyStateDto updated;
        switch (intent.EffectKind)
        {
            case CombatEffectKind.Damage:
                updated = ApplyDamage(target, intent);
                break;

            case CombatEffectKind.ForceKill:
                updated = target with { CurrentHp = 0, IsDead = true };
                break;

            case CombatEffectKind.SetBlock:
                updated = target with { CurrentBlock = Math.Max(0, intent.Amount) };
                break;

            case CombatEffectKind.BlockDelta:
                updated = target with { CurrentBlock = ClampBlockDelta(target.CurrentBlock, intent.Amount) };
                break;

            case CombatEffectKind.Heal:
                updated = ApplyHeal(target, intent.Amount);
                break;

            case CombatEffectKind.AddModifier:
                updated = ApplyAddModifier(target, intent);
                break;

            case CombatEffectKind.RemoveModifier:
                updated = ApplyRemoveModifier(target, intent);
                break;

            case CombatEffectKind.SetModifier:
                updated = ApplySetModifier(target, intent);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(intent), intent.EffectKind, "unknown combat effect kind");
        }

        // Damage 与 AddModifier 保持既有行为；其余幂等意图无实际变化时不写回、不递增 Revision，
        // 避免重复删除或同值覆盖造成多余广播与 revision 抖动。
        bool trackNoOp = intent.EffectKind != CombatEffectKind.Damage
            && intent.EffectKind != CombatEffectKind.AddModifier;
        if (trackNoOp && EnemyStatesEqual(target, updated))
            return CreateSnapshot();

        _enemies[targetPos] = updated;
        Revision++;
        return CreateSnapshot();
    }

    /// <summary>
    /// 召唤一个随玩家人数缩放的新敌人，单调分配 LogicalIndex 并追加到账本末尾。
    /// </summary>
    public (EnemyStateDto Summoned, EnemyStateDeltaMessage Delta) SummonEnemy(
        int battleId,
        string name,
        int baseMaxHp,
        int currentBlock,
        int playerCount)
    {
        if (battleId != CurrentBattleId)
            throw new InvalidOperationException($"battleId {battleId} does not match current battle {CurrentBattleId}");
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("enemy name is required", nameof(name));

        int nextIndex = _enemies.Count == 0 ? 0 : _enemies.Max(e => e.Index) + 1;
        int scaledMaxHp = CoopHealthRules.ScaleEnemyMaxHp(baseMaxHp, playerCount);
        int currentHp = Math.Max(0, scaledMaxHp);
        var summoned = new EnemyStateDto(
            nextIndex,
            name,
            baseMaxHp,
            scaledMaxHp,
            currentHp,
            Math.Max(0, currentBlock),
            currentHp <= 0,
            new List<ModifierStateDto>(),
            true);

        _enemies.Add(summoned);
        Revision++;
        return (summoned, CreateSnapshot());
    }

    /// <summary>生成当前账本状态的完整增量快照，包含确定性状态 Hash。</summary>
    public EnemyStateDeltaMessage CreateSnapshot()
    {
        EnemyStateDto[] snapshot = _enemies.Select(CloneEnemy).ToArray();
        return new EnemyStateDeltaMessage(
            CurrentBattleId,
            Revision,
            new List<EnemyStateDto>(snapshot),
            AreAllEnemiesDefeated,
            ComputeCanonicalStateHash(CurrentBattleId, snapshot));
    }

    private static EnemyStateDto CloneEnemy(EnemyStateDto enemy)
    {
        return enemy with
        {
            Modifiers = enemy.Modifiers != null
                ? new List<ModifierStateDto>(enemy.Modifiers)
                : null,
        };
    }

    private static bool EnemyStatesEqual(EnemyStateDto left, EnemyStateDto right)
    {
        if (left.Index != right.Index
            || left.Name != right.Name
            || left.BaseMaxHp != right.BaseMaxHp
            || left.ScaledMaxHp != right.ScaledMaxHp
            || left.CurrentHp != right.CurrentHp
            || left.CurrentBlock != right.CurrentBlock
            || left.IsDead != right.IsDead
            || left.IsSummon != right.IsSummon)
            return false;

        List<ModifierStateDto> leftMods = left.Modifiers ?? new List<ModifierStateDto>();
        List<ModifierStateDto> rightMods = right.Modifiers ?? new List<ModifierStateDto>();
        if (leftMods.Count != rightMods.Count) return false;
        for (int i = 0; i < leftMods.Count; i++)
        {
            if (leftMods[i] != rightMods[i]) return false;
        }
        return true;
    }

    /// <summary>
    /// 账本与适配层共用的规范状态 Hash：敌人按 LogicalIndex、Modifier 按类型排序，
    /// 忽略非正层数，保证不同插入顺序得到完全一致的 16 位十六进制 FNV-1a 64-bit 结果。
    /// </summary>
    public static string ComputeCanonicalStateHash(int battleId, IReadOnlyList<EnemyStateDto> enemies)
    {
        ArgumentNullException.ThrowIfNull(enemies);

        const ulong FnvOffsetBasis = 14695981039346656037UL;
        const ulong FnvPrime = 1099511628211UL;

        ulong hash = FnvOffsetBasis;
        hash = MixInt32(hash, battleId, FnvPrime);
        hash = MixInt32(hash, enemies.Count, FnvPrime);
        foreach (EnemyStateDto enemy in enemies.OrderBy(e => e.Index))
        {
            hash = MixInt32(hash, enemy.Index, FnvPrime);
            hash = MixInt32(hash, enemy.ScaledMaxHp, FnvPrime);
            hash = MixInt32(hash, enemy.CurrentHp, FnvPrime);
            hash = MixInt32(hash, enemy.CurrentBlock, FnvPrime);
            hash = MixByte(hash, (byte)(enemy.IsDead ? 1 : 0), FnvPrime);

            ModifierStateDto[] modifiers = (enemy.Modifiers ?? new List<ModifierStateDto>())
                .Where(m => m.Value > 0)
                .OrderBy(m => m.ModifierType)
                .ThenBy(m => m.Value)
                .ThenBy(m => m.TurnsLeft)
                .ToArray();
            hash = MixInt32(hash, modifiers.Length, FnvPrime);
            foreach (ModifierStateDto modifier in modifiers)
            {
                hash = MixInt32(hash, modifier.ModifierType, FnvPrime);
                hash = MixInt32(hash, modifier.Value, FnvPrime);
                hash = MixInt32(hash, modifier.TurnsLeft, FnvPrime);
            }
        }
        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    private static EnemyStateDto ApplyDamage(EnemyStateDto target, CombatEffectIntentMessage intent)
    {
        int remaining = Math.Max(0, intent.Amount);
        int block = target.CurrentBlock;

        if (!intent.IgnoreBlock)
        {
            int absorbed = Math.Min(block, remaining);
            block -= absorbed;
            remaining -= absorbed;
        }

        int newHp = Math.Max(0, target.CurrentHp - remaining);
        bool dead = newHp <= 0 || intent.ForceKill;
        return target with
        {
            CurrentBlock = Math.Max(0, block),
            CurrentHp = dead ? 0 : newHp,
            IsDead = target.IsDead || dead,
        };
    }

    private static EnemyStateDto ApplyHeal(EnemyStateDto target, int amount)
    {
        // 已死亡目标不参与治疗，避免意外复活
        if (target.IsDead) return target;

        int heal = Math.Max(0, amount);
        long healed = Math.Min(target.ScaledMaxHp, (long)Math.Max(0, target.CurrentHp) + heal);
        return target with { CurrentHp = (int)Math.Max(0, healed) };
    }

    private static int ClampBlockDelta(int currentBlock, int delta)
    {
        long next = (long)Math.Max(0, currentBlock) + delta;
        if (next <= 0) return 0;
        return next > int.MaxValue ? int.MaxValue : (int)next;
    }

    private static EnemyStateDto ApplyAddModifier(EnemyStateDto target, CombatEffectIntentMessage intent)
    {
        List<ModifierStateDto> modifiers = target.Modifiers != null
            ? new List<ModifierStateDto>(target.Modifiers)
            : new List<ModifierStateDto>();
        int turns = Math.Max(0, intent.ModifierTurns);
        int index = modifiers.FindIndex(m => m.ModifierType == intent.ModifierType);
        if (index >= 0)
        {
            long stacked = (long)modifiers[index].Value + intent.Amount;
            if (stacked <= 0)
            {
                modifiers.RemoveAt(index);
            }
            else
            {
                int value = stacked > int.MaxValue ? int.MaxValue : (int)stacked;
                int maxTurns = Math.Max(modifiers[index].TurnsLeft, turns);
                modifiers[index] = new ModifierStateDto(intent.ModifierType, value, maxTurns);
            }
        }
        else if (intent.Amount > 0)
        {
            modifiers.Add(new ModifierStateDto(intent.ModifierType, intent.Amount, turns));
        }

        return target with { Modifiers = modifiers };
    }

    private static EnemyStateDto ApplySetModifier(EnemyStateDto target, CombatEffectIntentMessage intent)
    {
        List<ModifierStateDto> modifiers = target.Modifiers != null
            ? new List<ModifierStateDto>(target.Modifiers)
            : new List<ModifierStateDto>();
        int index = modifiers.FindIndex(m => m.ModifierType == intent.ModifierType);
        if (intent.Amount <= 0)
        {
            if (index < 0) return target;
            modifiers.RemoveAt(index);
            return target with { Modifiers = modifiers };
        }

        int turns = Math.Max(0, intent.ModifierTurns);
        if (index >= 0)
        {
            int maxTurns = Math.Max(modifiers[index].TurnsLeft, turns);
            modifiers[index] = new ModifierStateDto(intent.ModifierType, intent.Amount, maxTurns);
        }
        else
        {
            modifiers.Add(new ModifierStateDto(intent.ModifierType, intent.Amount, turns));
        }

        return target with { Modifiers = modifiers };
    }

    private static EnemyStateDto ApplyRemoveModifier(EnemyStateDto target, CombatEffectIntentMessage intent)
    {
        if (target.Modifiers == null || target.Modifiers.Count == 0) return target;

        List<ModifierStateDto> modifiers = new(target.Modifiers);
        int index = modifiers.FindIndex(m => m.ModifierType == intent.ModifierType);
        if (index < 0) return target;

        if (intent.Amount <= 0)
        {
            modifiers.RemoveAt(index);
        }
        else
        {
            long remaining = (long)modifiers[index].Value - intent.Amount;
            if (remaining <= 0)
                modifiers.RemoveAt(index);
            else
                modifiers[index] = modifiers[index] with { Value = (int)remaining };
        }

        return target with { Modifiers = modifiers };
    }

    private int ResolveTargetPosition(int enemyIndex, bool allowFallback)
    {
        // 意图中的 EnemyIndex 对应 DTO 的 Index 字段，而非数组下标，避免召唤物或非连续编号错位
        for (int i = 0; i < _enemies.Count; i++)
        {
            if (_enemies[i].Index == enemyIndex && !_enemies[i].IsDead)
                return i;
        }

        if (!allowFallback) return -1;

        for (int i = 0; i < _enemies.Count; i++)
        {
            if (!_enemies[i].IsDead) return i;
        }
        return -1;
    }

    private static ulong MixInt32(ulong hash, int value, ulong prime)
    {
        uint bits = unchecked((uint)value);
        for (int i = 0; i < 4; i++)
            hash = MixByte(hash, (byte)(bits >> (i * 8)), prime);
        return hash;
    }

    private static ulong MixByte(ulong hash, byte value, ulong prime)
    {
        hash ^= value;
        hash *= prime;
        return hash;
    }
}
