using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DitdCoop.Protocol;

namespace DitdCoop.Core;

/// <summary>战斗初始化时来自本体的敌人原始数据，血量缩放由账本统一处理。</summary>
public sealed record BaseEnemyInit(int Index, string Name, int BaseMaxHp, int CurrentBlock = 0);

/// <summary>
/// Host 权威敌人账本：所有玩家的战斗效果意图都经此裁决，输出确定性快照与状态 Hash。
/// 使用列表而非固定字段以天然支持多人，不绑定双人拓扑。
/// </summary>
public sealed class EnemyLedger
{
    private readonly List<EnemyStateDto> _enemies = new();

    public int CurrentBattleId { get; private set; }
    public long Revision { get; private set; }

    /// <summary>未初始化或没有敌人时视为未击破，避免把空快照误判成胜利。</summary>
    public bool AreAllEnemiesDefeated => _enemies.Count > 0 && _enemies.All(e => e.IsDead);

    /// <summary>返回只读拷贝快照，防止调用方绕过账本直接改写内部状态。</summary>
    public IReadOnlyList<EnemyStateDto> Enemies => _enemies.ToArray();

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
            _enemies.Add(new EnemyStateDto(
                enemy.Index,
                enemy.Name,
                enemy.BaseMaxHp,
                scaledMaxHp,
                currentHp,
                Math.Max(0, enemy.CurrentBlock),
                currentHp <= 0));
        }

        CurrentBattleId = battleId;
        Revision = 1;

        EnemyStateDto[] initialEnemies = _enemies.ToArray();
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

        // 伤害/处决允许目标已死或越界时顺延，避免并发击杀把输出浪费在尸体上
        bool allowFallback = intent.EffectKind is CombatEffectKind.Damage or CombatEffectKind.ForceKill;
        int targetPos = ResolveTargetPosition(intent.EnemyIndex, allowFallback);
        if (targetPos >= 0)
        {
            EnemyStateDto target = _enemies[targetPos];
            switch (intent.EffectKind)
            {
                case CombatEffectKind.Damage:
                    _enemies[targetPos] = ApplyDamage(target, intent);
                    break;

                case CombatEffectKind.ForceKill:
                    _enemies[targetPos] = target with { CurrentHp = 0, IsDead = true };
                    break;

                case CombatEffectKind.SetBlock:
                    _enemies[targetPos] = target with { CurrentBlock = Math.Max(0, intent.Amount) };
                    break;

                case CombatEffectKind.Heal:
                    _enemies[targetPos] = ApplyHeal(target, intent.Amount);
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(intent), intent.EffectKind, "unknown combat effect kind");
            }
        }

        Revision++;
        return CreateSnapshot();
    }

    /// <summary>生成当前账本状态的完整增量快照，包含确定性状态 Hash。</summary>
    public EnemyStateDeltaMessage CreateSnapshot()
    {
        EnemyStateDto[] snapshot = _enemies.ToArray();
        return new EnemyStateDeltaMessage(
            CurrentBattleId,
            Revision,
            new List<EnemyStateDto>(snapshot),
            AreAllEnemiesDefeated,
            ComputeStateHash(snapshot));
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

    // FNV-1a 64-bit：跨进程稳定且无平台字节序依赖，输出固定 16 位小写十六进制
    private string ComputeStateHash(EnemyStateDto[] enemies)
    {
        const ulong FnvOffsetBasis = 14695981039346656037UL;
        const ulong FnvPrime = 1099511628211UL;

        ulong hash = FnvOffsetBasis;
        hash = MixInt32(hash, CurrentBattleId, FnvPrime);
        hash = MixInt32(hash, enemies.Length, FnvPrime);
        foreach (EnemyStateDto enemy in enemies)
        {
            hash = MixInt32(hash, enemy.Index, FnvPrime);
            hash = MixInt32(hash, enemy.ScaledMaxHp, FnvPrime);
            hash = MixInt32(hash, enemy.CurrentHp, FnvPrime);
            hash = MixInt32(hash, enemy.CurrentBlock, FnvPrime);
            hash = MixByte(hash, (byte)(enemy.IsDead ? 1 : 0), FnvPrime);
        }
        return hash.ToString("x16", CultureInfo.InvariantCulture);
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
