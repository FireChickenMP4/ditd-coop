# Die in the Dungeon Mod 引擎与双人联机：技术方案与工程量评估（定稿 v1.1）

> **文档状态**：架构与玩法设计定稿（基于游戏公开程序集与 Steamworks.NET 实测签名及玩法讨论整理）  
> **目标游戏版本**：Windows x64 IL2CPP `120.0f2`（UI 显示 `5.2.0 (120.0f2)`），MelonLoader `v0.7.4`，.NET `6.0.36`  
> **开源协议**：MIT License（仓库根目录 `LICENSE`，非官方开源社区项目）

---

## 1. 执行摘要与核心结论

### 1.1 已拍板的核心架构与玩法方向

1. **采用“双端原生棋盘 + Host 权威共享战局（Split-Board / Shared-Encounter Co-op）”**：
   - 源码核实游戏底层深度绑定单玩家模型（`BattleInfo` 仅持单个 `Player`、`DiceManager` 为全局单例、4 种角色各有独立棋盘子类与数百个 UI 监听器），因此明确否决单进程内强塞双棋盘；
   - 每位玩家运行 **100% 原生单人棋盘、手牌、能量、圣物、药水与角色机制**（支持任意不同角色混搭），联机层负责同步共享战局与协作交互；
   - **多人前瞻数据结构**：协议与核心层天然使用 `PlayerId` + `List<PlayerSlot>`（不硬编码 P1/P2），首版 `MaxPlayers = 2`（敌人血量 `N * n + 1`，双人即 `2n+1`），后续可低成本扩展至 3~4 人。
2. **三大合作玩法支柱**：
   - **全员受击 + 可调受击顺序（+ 可插拔怪物目标 AI 扩展点）**：配合 `2n+1` 血量，敌人默认攻击所有存活玩家，并按玩家可自由调整的受击顺序（如 `[P1 -> P2]`）依次结算，使前排反伤/触发效果能实时救后排；架构层抽离 `IEnemyTargetPolicy`，为后续“怪物 AI 动态选目标 + 意图更新博弈”预留清晰接口；
   - **双亡才失败 + 战后白送 1 HP 复活 + 1:1 无损自愿匀血**：战斗中一人倒地进入观战态，全员倒地才 `GameOver`；战后所有倒地者免费获得 **1 HP 复活（绝不扣存活者血量）**，随后存活方可在战后界面自愿按 1:1 无损比例匀血给队友（强制自身保留至少 1 HP）；
   - **玩家间互塞骰子 + 药水互相作用**：复用原版 `PlaceDiceContext.System` 与 `DestroyDiceFromBoard` 原生能力，支持在 `SelectDice` 阶段把己方骰子塞到队友棋盘空槽（不扣队友能量、完整触发队友棋盘连锁、回合末销毁不污染队友卡组），且**接收方拥有最高优先级**，可随时剔除或用己方骰子顶掉（立即退还发送方手牌与能量）；药水支援复用同一套 `CoopSupportAction` 通道。
3. **Mod 引擎理念（开放 + 轻量）**：
   - 单个轻量 `DitdFramework.dll` 底座，开放绝大多数 Mod 所需的生命周期事件、安全 Patch 托管、实体/棋盘/数据查询 API、存档隔离与 `Unlockables.ForceMode` 解锁托管，不做重型外部 AssetBundle 资产打包器。
4. **合规与防版权风险**：
   - 仓库采用 **MIT License** + 显式非官方非商业免责声明；严格 Clean-Room（零游戏二进制、零资产、零反编译源码入仓）；联机态自动隔离存档并**拦截成就与 Steam 排行榜上报**，避免污染原版存档及官方榜单。

---

## 2. 源码级架构实证与关键约束

以下结论均核验自 `.local/game/MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll` 与 `Il2Cppcom.rlabrecque.steamworks.net.dll`：

### 2.1 单人耦合与原生可复用入口

| 子系统 | 源码实证 | 架构利用方式 |
|---|---|---|
| `BattleInfo` & `DiceManager` | `BattleInfo` 仅含单个 `Player`；`DiceManager : Singleton<DiceManager>` 全局唯一 | 保留原生单端棋盘与卡组，绝不在单进程复制双套 `DiceManager` |
| `BattleBoard` 放骰与删骰 | `PlaceDiceOnSlot(..., PlaceDiceContext.System, ...)` 支持非本端手牌落盘；`DestroyDiceFromBoard` / `DestroyDiceOnBoard` 可直接销毁棋盘骰子而不入弃牌堆 | **天然支撑玩家间互塞骰子**：零消耗接收方能量、100% 触发原生棋盘连锁、被踢或回合末直接销毁不污染接收方卡组 |
| `Enemy` & `ActiveEntity` | `Enemy` 有 **42 个子类**；`FinalMaxHealth()` 为虚方法；血量/格挡底层存储于 `Entity.activeEntity` (`ActiveEntity`) | 在 `BattleInfo.SpawnEnemy` / `SpawnSummonEnemy` 出口统一操作 `ActiveEntity` 设血量 `N*n+1`，穿透全部 42 个子类与召唤物 |
| `BattleSystem` 状态机 | 含 `PerformFlashDice`、`UseRunestones`、`EnemyPhaseBeforePlayer`、`ExecuteDice`、`EnemyPhaseAfterPlayer` 等 24 个 `TurnState`，执行流大量使用 MEC `IEnumerator<float>` 协程 | 瞬发骰子/符石/药水在放置阶段即可伤敌，因此对敌效果走实时 Delta 同步；协程 Patch 须做安全包装 |
| `SeedSystem` | `First_Seed_Value = 999`（全新存档首局固定种子）；`ForceSeed(ref int)` 可覆写 | Host 生成非 999 真随机 `sessionSeed`，通过 `InitSeed`/`StartRun` Postfix 强锁定，保证全员初始随机源一致 |
| `Unlockables` & `SaveDataManager` | `Unlockables.ForceMode` 内置 `DebugForceMode`；`SaveDataManager` 暴露 `GetSaveFileName(int)` / `GetSavePath(int)` | 首次进入联机只读继承原版存档 + 独立 `SaveData_COOP_slot{n}.bytes` 存档隔离；默认关闭 ForceAllUnlocked 消除 Debug 水印，F9 可选开启 |
| `Steamworks.NET` & 排行榜 | `Il2Cppcom.rlabrecque.steamworks.net.dll` 未被剥离（保留 `SteamMatchmaking`、`SteamNetworkingMessages`、`SteamNetworkingSockets`、`SteamFriends`）；游戏含 `SteamLeaderboard` / `SteamStats` / `AchievementTracker` | Phase 4 直接复用原生 Steam P2P + Lobby；联机成就默认拦截且 F9 可选，排行榜/统计始终强制拦截 |

---

## 3. 多人合作玩法规格定稿（Gameplay Spec）

### 3.1 战斗核心规则

| 维度 | 定稿规格（首版 `MaxPlayers = 2`，数据模型支持 `N` 人） |
|---|---|
| **角色与棋盘** | 各自独立选角（支持任意角色混搭），各自操作原版棋盘、手牌、能量、圣物与药水 |
| **敌人血量缩放** | 所有参战敌人（含精英、Boss、中途召唤物）最大血量与初始血量按 **`MaxHP = N * n + 1`** 缩放（`N` 为房间人数，双人即 `2n+1`）；护盾生成量首版维持 `1x` |
| **回合流与双屏障** | 1. `SelectDice` 阶段并行摆骰，期间 Flash 骰子/符石/药水对敌效果及玩家间互塞骰子**实时同步**；<br>2. 点击结束回合进入 **Ready Barrier**（可随时取消 Ready）；<br>3. 全员 Ready 后放行进入结算阶段；<br>4. 在 `EndTurn -> StartTurn` 之间触发 **Turn-End Barrier**，由 Host 广播权威快照强对齐后同步进入下一回合 |
| **敌人状态裁决** | **Host 权威敌人账本（Enemy Ledger）**：所有玩家（含 Host 本人环回）对敌人的伤害、格挡变更、Modifier 施加统一转成 `CombatEffectIntent` 发往 Host；Host 扣血/处理溢出目标顺延/裁决唯一死亡事件 -> 广播 `EnemyStateDelta` 刷新全员画面 |
| **敌人受击与顺序** | **全员受击 + 可调受击顺序**：<br>- 所有存活玩家都会承受敌人攻击；<br>- 玩家可在大厅或 `SelectDice` 阶段调整受击顺序队列（如 `[P1 -> P2]`），在 `EnemyPhaseBeforePlayer` / `EnemyPhaseAfterPlayer` 按序逐一放行结算；<br>- 前排受击时若反伤（Thorns）击杀敌人或触发状态变更，立即同步给 Host 与后排，已死敌人后排自动跳过；<br>- 架构预留 **`IEnemyTargetPolicy`** 接口，后续可扩展“动态怪物 AI 选目标 + 意图实时刷新”博弈模式 |
| **倒地、复活与匀血** | - 战斗中任意玩家 HP 归 0 -> 拦截 `EnterLoseBattle`，进入 `Downed` 态（跳过摆骰自动 Ready，不触发失败）；**仅全员倒地才 `GameOver`**；<br>- 战斗胜利后，所有倒地者**白送 1 HP 免费复活（绝不扣存活者血量）**；<br>- 战后奖励/离场界面提供可选 **1:1 无损匀血操作条**（如 `[-1] [-5] [均分]`），仅允许存活方自愿匀血且强制保留自身至少 1 HP；不操作则直接按 1 HP 复活继续 |

### 3.2 特色合作交互（Phase 2.5/3 已落地，协议 0.3.0）

| 机制 | 规则与实现设计 |
|---|---|
| **玩家间互塞骰子** | 1. **发送**：`SelectDice` 阶段，玩家选中手牌骰子并选择“支援队友”（选定目标队友及目标空槽或自动空槽）；消耗发送方对应能量，该骰子本回合在发送方侧标记为已送出锁定态；<br>2. **接收**：接收方棋盘对应空槽通过 `PlaceDiceContext.System` 生成该骰子镜像（带青色/金色边框与 `[队友支援]` 标识），**不扣接收方能量**；<br>3. **接收方最高优先级**：接收方随时可右键/点击剔除该支援骰子，或直接将自己的骰子放到同一槽位将其顶掉 -> 接收方立即调用 `DestroyDiceFromBoard` 销毁 -> 网络发送 `GiftDiceReject` -> **发送方自动退回手牌并返还能量**（若发送方已 Ready 则自动解除 Ready 并高亮提示）；<br>4. **结算与清理**：留到结算的支援骰子 100% 参与接收方原版棋盘联动（Boost/Mirror/Heal/Block/Attack），回合结束后在接收方直接销毁，绝不进入接收方弃牌堆/卡组 |
| **对队友使用药水** | 复用 `CoopSupportAction` 通道（阶段限制：赠骰与跨玩家药水仅在 `SelectDice` 且 `SelectReady` 屏障释放前可用）：<br>- 对敌药水（伤害/Debuff）自动走 `CombatEffectIntent` 共享敌人账本；<br>- 对己方药水（治疗/格挡/回能/抽牌/增益 Buff）在药水栏提供“对队友使用”切换键，消费发送方药水后由目标端执行对应效果并反馈视觉提示 |

### 3.3 地图、非战斗节点与解锁隔离

- **地图选路**：同 `sessionSeed` 生成一致地图；Host 领队点击选路，广播 `MapMove(coord)` 驱动全员同步移动；
- **非战斗节点（Reward / Shop / Event / Loot / Upgrade / Rest）**：各自独立操作自己的卡组、金币与奖励，离开节点时进入 **Node-Exit Barrier**，全员完成后一起返回地图；
- **解锁与存档**：联机态自动切换至 `SaveData_COOP_slot{n}.bytes`，首次只读继承原版存档；默认保持 `Unlockables.ForceMode = Default` 避免左上角 Debug 水印（F9 可手动开启调试全解锁）；成就默认拦截并可在 F9 手动允许，`SteamLeaderboard` / `SteamStats` 始终强制拦截。

---

## 4. 系统架构与模块边界设计

### 4.1 仓库与六层程序集架构

当前仓库以单仓 Monorepo 呈现，`DitdMods.sln` 管理完整联机工程，`DitdFramework.sln` 仅包含可独立复用的 `DitdFramework.csproj`；`DitdFramework` 零反向依赖 `DitdCoop.*`，并随 Release 提供独立纯引擎包 `ditd-framework-v0.2.0.zip`。

```mermaid
flowchart TB
    subgraph PureNet["纯 .NET 6 层（零 Unity / IL2CPP 依赖，毫秒级 dotnet test）"]
        Proto["DitdCoop.Protocol<br/>消息 DTO / JSON 帧编解码 / 版本校验 / Seq-Ack"]
        Core["DitdCoop.Core<br/>CoopSession 状态机 / EnemyLedger / IEnemyTargetPolicy<br/>SupportDiceManager / ReviveDonate / 状态 Hash / ITransport"]
        Lan["DitdCoop.Transport.Lan<br/>TCP 异步收发 / 4B 长度帧定界 / 心跳 / 自动重连"]
    end

    subgraph GameLayer["Unity IL2CPP + MelonLoader 运行时层"]
        FW["DitdFramework（开放且轻量单 DLL 底座）<br/>SafePatchRegistry / GameEventHub / SafeApi<br/>Profile&Unlock&AntiCheatGuard / DevBridge"]
        Steam["DitdCoop.Transport.Steam (Phase 4)<br/>SteamMatchmaking + SteamNetworkingMessages"]
        Adapter["DitdCoop.GameAdapter<br/>Harmony Hook / HostAuthorityAdapter / ClientViewAdapter<br/>受击顺序门控 / 互塞骰子适配 / 联机 HUD"]
    end

    Game[("Die in the Dungeon<br/>Assembly-CSharp + Steamworks.NET")]

    Core --> Proto
    Lan --> Proto
    Lan --> Core
    Steam --> Proto
    Steam --> Core
    Adapter --> FW
    Adapter --> Core
    Adapter --> Lan
    Adapter -. Phase 4 .-> Steam
    FW --> Game
    Adapter --> Game
    Steam --> Game
    %% 依赖铁律：FW 绝不依赖 DitdCoop.*；Protocol/Core 零 Unity/IL2CPP/MelonLoader/Steamworks 引用
```

### 4.2 核心工程不变量（硬边界）

1. **单向依赖**：`Protocol` 与 `Core` 严禁引用任何 Unity/IL2CPP/MelonLoader/Harmony 程序集；
2. **Host 玩家零特权路径**：Listen-Server 模式下 Host 本地玩家通过环回入口与远端玩家走同一套 `SubmitIntent()` 逻辑，避免主机/客机行为分叉；
3. **防重入作用域（`SyncGuard`）**：远端快照或支持动作写回游戏对象时必须包裹在 `using (SyncGuard.ApplyingRemote())` 内，所有 Harmony 出口检测到该标志立即跳过上报，杜绝死循环；
4. **纯主线程驱动**：网络线程只向 `ConcurrentQueue<NetEnvelope>` 入队，统一在 `OnUpdate()` 主线程消费；
5. **可插拔怪物目标策略接口**：
   ```csharp
   public interface IEnemyTargetPolicy
   {
       // 根据当前敌人状态、回合与玩家顺序队列，产出本回合敌人攻击计划与目标列表
       EnemyAttackPlan BuildTurnPlan(BattleSnapshot snapshot, IReadOnlyList<PlayerId> attackOrder);
   }
   ```
   - V1 默认实现：`AllPlayersOrderedPolicy`（全员按 `attackOrder` 顺序依次承受攻击）；
   - 后续扩展：`DynamicAiTargetPolicy`（结合敌人行为/仇恨/血量动态选目标，并实时更新意图提示与玩家博弈）。

### 4.3 协议消息总表（`DitdCoop.Protocol`，当前协议版本 `0.4.0`）

帧格式：`[4-byte BigEndian Length][UTF-8 JSON Envelope]`，含 `msgType`, `seq`, `ack`, `senderId`, `timestampMs`, `payload`。

| 类别 | 消息类型 | 方向 | 核心字段 |
|---|---|---|---|
| 握手与保活 | `Hello` / `HelloAck` / `Ping` / `Pong` | C<->H | `protocolVersion`, `gameVersion`, `frameworkVersion`, `coopVersion`, `playerName`, `assignedPlayerId`, `rejectReason` |
| 大厅与设置 | `LobbyState` / `LobbyUpdate` / `AttackOrderSwapRequest` | C<->H | `players[]`（id/name/character/skin/ready）、`difficulty`、`attackOrder[]`、`targetPolicyId`、`maxPlayers`；`LobbyUpdate` 支持 `name` / `characterName`（白名单 Cinder/Lisver/Nera/Mango）/ `ready` / `difficulty`（仅 Host 生效） |
| 旅途与地图 | `RunStart` / `MapMove` / `NodeBarrier` / `NodeBarrierRelease` / `AreaTransition` | H<->C | `sessionSeed`、`moveSeq`、`areaIndex`、`targetCoord(x,y)`、`tileType`、`nodeSeq`、`nodeType`、`ready`、`released`、`fromAreaIndex`、`toAreaIndex`、`areaTitle` |
| 整局结算 | `RunFinished` | H->C | `victory`、`reason`、`areaIndex`、`battlesWon`；Host 广播后状态切回 `Lobby` 并生成 `LastRunSummary` 供 HUD 展示 |
| 战斗同步 | `BattleInit` / `CombatEffectIntent` / `EnemyStateDelta` | H<->C | `battleId`, `enemies[](idx, name, maxHp, hp, block, modifiers, alive)`, `effectKind`, `amount`, `ignoreBlock`, `revision` |
| 回合与顺序 | `TurnBarrier` / `AttackOrderUpdate` / `EnemyPhaseTurnGrant` | H<->C | `turn`, `phase(Ready/EndTurn)`, `attackOrder[]`, `activeDefenderId`, `stateHash`, `release` |
| 合作支援 | `GiftDicePlace` / `GiftDiceAck` / `GiftDiceReject` / `SupportPotionUse` / `SupportPotionAck` / `SupportPotionReject` | C<->H<->C | `giftId`/`supportId`, `battleId`, `turnNumber`, `fromPlayerId`, `toPlayerId`, `compressedDice`, `faceIndex`, `diceType`, `faceValue`, `energyCost`, `properties[]`, `preferredSlot(x,y)`, `actualSlot(x,y)`, `rejectReason`, `potionTitle`, `effects[](kind, amount, modifierType)`；仅 `SelectDice`（`SelectReady` 屏障未释放）阶段有效 |
| 复活与匀血 | `PlayerDowned` / `PostBattleRevive` / `DonateHealthIntent` | C<->H | `playerId`, `revivedPlayers[]`（免费 1 HP）, `fromPlayerId`, `toPlayerId`, `amount`（校验发送方剩余 >= 1） |
| 镜像与纠偏 | `TeammateStatus` / `ResyncRequest` / `ResyncSnapshot` | C<->H | 队友 HP/MaxHP/Block/Energy/手牌数/棋盘简况/Ready/Downed；失步或重连全量快照 |
| 断线重连（Phase 4） | `RejoinRequest` / `RunRejoinSnapshot` / `RejoinComplete`（握手 `Hello`/`HelloAck` 扩展 `IsRejoin`/`SessionToken`/`RejoinToken`/`RequestedPlayerId` 字段） | C<->H | 局内重连槽位复用、隔离存档种子与地图/Run 进度、`BattleRejoinSnapshot`（敌人 HP/格挡/Modifier/死亡态、倒地/Ready、受击顺序、活跃赠骰、重连玩家最后 HP/MaxHP/Block）、对齐结果回执 |

---

## 5. 关键 Harmony Hook 清单与 IL2CPP 避坑指南

### 5.1 核心 Hook 清单（45 个挂载点）

| 模块 | 目标类与方法 | Hook 类型 | 用途 | 风险 |
|---|---|---|---|---|
| **存档与防污染** | `SaveDataManager.GetSaveFileName(int)` / `GetSavePath(int)` / `get_SavePath` / `get_GetSavedDataFilePath` | Postfix | 联机模式重定向至 `SaveData_COOP_slot{n}.bytes`，活动槽位首次只读继承原版存档 | 低 |
| **成就与榜单合规** | `AchievementTracker.AddCompleteTitle`、`LeaderBoardData.UploadUserLeaderboardData` / `IntSteamStat.TrySetStatValue` | Prefix | 联机成就默认拦截（F9 可选允许），Steam 排行榜与统计始终强制拦截（合规红线） | 低 |
| **解锁与存档继承** | `Unlockables.ForceMode`（静态属性读写）+ 存档路径 Postfix | 运行时切换 | 默认保持 `Default` 消除 Debug 水印；隔离档缺失时只读拷贝原版存档 | 低 |
| **开局与种子** | `GameManager.StartRun`、`SeedSystem.InitSeed` / `StartRun` | Prefix/Postfix | 注入统一随机 `sessionSeed`，跳过联机教程 | 低（PoC 已验） |
| **地图与节点** | `Map.ClickOnMapTile` / `Map.LandOnTile` / `Map.FinishTileAction` / `Map.FinishArea`、`BattleSystem.EndRewardSelection`、`GameManager.FinishShop/FinishEvent/FinishLoot`、`GameManager.OnEnterRunMap/OnEnterMapAreaFinish/OnEnterGameWin/OnEnterGameOver` | Prefix/Postfix | Host 领队选路、节点离场屏障、区域切换与通关/团灭结算广播（Phase 3 新增 12 个挂载点，总计 45 个） | 中 |
| **敌人 `N*n+1` 缩放** | `BattleInfo.SpawnEnemy` / `SpawnSummonEnemy` | Postfix | 统一改写 `enemy.activeEntity` 的 `MaxHealth` / `CurrentHealth` 并 `ForceHealthRefresh()` | 中 |
| **对敌伤害与状态** | `Enemy._Damage(Hit, ...)`、`Entity.ChangeBlockValue`、`Entity.AddModifier` / `RemoveModifier`、`Enemy.Death` | Prefix/Postfix | 非 `ApplyingRemote` 时捕获对敌效果发往 Host；防客户端误触发本地终结/死亡连锁 | **高（协程）** |
| **回合与受击顺序** | `FinishTurnUI.OnClickFinishTurnButton`、`BattleSystem.ChangeState(TurnState)` | Prefix | 拦截 `SelectDice` Ready 屏障、`EnemyPhase*` 顺序放行、`EndTurn -> StartTurn` 强对齐屏障 | **高** |
| **敌人意图与 AI 扩展** | `Enemy.ConsolidateTurnActions` / `ChangeChosenTurnActions` | Postfix | 同步敌人意图；为后续 `IEnemyTargetPolicy` 动态 AI 更新意图留钩子 | 中 |
| **互塞骰子与顶掉** | `BoardSlot.OnPointerClick`、`BattleBoard.SelectDiceFromBoard(GameObjectDice, BoardSlot, bool)`、`BoardSlot.CanPlaceDice`、`BattleBoard.PlaceDiceOnBoard(BoardSlot, GameObjectDice, Entity, PlaceDiceContext)` | Prefix/Postfix | 接收方点击/选中或盖放己方骰子时销毁支援骰子并发送 `GiftDiceReject`，接收方最高优先级允许覆盖赠骰槽位；回合末清理支援骰子 | 中 |
| **倒地与复活** | `BattleSystem.EnterLoseBattle` / `Player.Death` | Prefix | 联机单人倒地拦截为 `Downed` 态，全员倒地才放行失败 | 中 |
| **原生药水快捷支援（Phase 4）** | `VisualRunestone.OnPointerClickHoverAction` | Prefix | `SelectDice` 阶段 Shift+点击可支援药水时拦截自用并转发队友支援 | 低 |

### 5.2 IL2CPP + Harmony 五大避坑法则

1. **协程方法（`IEnumerator<float>`）绝不返回 `null`**：Prefix 跳过协程时必须返回合法空 IL2CPP 协程或改写输入参数（如 `Hit` 数值），避免 MEC 调度器空引用崩溃；Phase 1 第一时间针对 `Enemy._Damage` 写双开实机验证；
2. **禁止直接读取 `ref` 返回属性**：如 PoC 踩坑的 `BattleSystem.CurrentTurnCount`，统一走 `DitdFramework` 封装的安全字段读取器；
3. **42 个敌人子类统一挂生成出口**：严禁依赖 patch 虚方法 `FinalMaxHealth()` 覆盖所有子类；
4. **防非活动窗口动画慢导致失步**：默认启用 `Application.runInBackground = true`、`vSyncCount = 0`、`targetFrameRate = 60`，并用双屏障确保时序无关动画帧率；
5. **非幂等死亡效果去重**：`Resilient` / `Vendetta` / `Tasty` 等死亡联动由 Host 算净结果并同步最终状态，避免双端重复触发。

---

## 6. Mod 引擎（`DitdFramework` v0.2.0）开放边界与轻量设计

坚持“**开放游戏 Mod 所需绝大部分接口 + 保持单 DLL 轻量 + 零反向依赖 DitdCoop**”三大理念：

### 6.1 开放给生态/其他 Mod 的核心接口

1. **`SafePatchRegistry`（安全 Patch 托管）**：统一封装 Harmony 注册、成功/失败计数与失败列表，配合 `GameVersionGuard` 做版本自检；
2. **`GameEventHub`（事件总线）**：32 个强类型事件覆盖 `RunStarted` / `BattleStateChanging` / `BattleStateChanged` / `EnemiesSpawned` / `EnemySpawned` / `EnemyDamaging` / `EnemyDying` / `FinishTurnClicking` / `EnemyBlockChanged` / `EnemyModifierAdded` / `EnemyModifierRemoved` / `PlayerDeathCompleting` / `PlayerDamaging` / `BattleLoseEntering` / `BoardSlotClicking` / `BoardDiceSelecting` / `BoardSlotCanPlaceChecking` / `BoardDicePlacing` / `MapTileClicking` / `MapTileClicked` / `MapTileLanded` / `MapAreaFinishing` / `BattleRewardFinishing` / `ShopFinishing` / `EventFinishing` / `LootFinishing` / `TileActionFinishing` / `GameStateEntered` / `PotionClicking` / `BoardDiceReturningToHand` / `ActiveDiceReturningToHand` / `DiceEnergyReturning`（配套 45 个 Harmony 挂载点）；
3. **`SafeGameApi`（IL2CPP 安全封装）**：安全读写敌人血量/格挡/Modifier、玩家血量/能量、手牌与棋盘通用快照（`BoardSlotSnapshot` / `HandDiceSnapshot`）、地图进度、运行进度、语言与场景查询；
4. **`MainThreadDispatcher`**：后台线程回调通过 `Enqueue` 入队，主线程每帧 `Pump` 消费，防止 Unity 非主线程崩溃；
5. **`SeedOverrideService`**：强制锁定 `SeedSystem` 种子（拒绝 999 固定首局种子）；
6. **`ProfileAndComplianceService`**：多存档 Profile 重定向、首次只读继承原版存档、解锁模式托管、成就可选与排行榜/统计强制拦截、合规探针；
7. **`CommandBridgeRegistry`**：全局命令桥注册表，测试桥/DevBridge 可透传各 Mod 控制指令而不产生编译耦合。

开发者最小示例与独立引用方式见 `docs/FRAMEWORK_GUIDE.md`。

### 6.2 刻意保持轻量的底线（不做重型负担）

- 不重写 MelonLoader 加载器与依赖解析；
- 不引入 Unity AssetBundle / 新 ScriptableObject 美术资产编译管线；
- `DitdFramework` 零引用 `DitdCoop.Protocol`/`DitdCoop.Core`，可单独以 `DitdFramework.sln` 构建与发布 `ditd-framework-v0.2.0.zip`。

---

## 7. 测试与自动化验证方案

| 层级 | 运行环境 | 耗时 | 核心覆盖 |
|---|---|---|---|
| **L1 纯逻辑单测 + 双端内存仿真** | 本机 `dotnet test`（无游戏进程） | < 3 秒 | 协议编解码、版本拒连、`EnemyLedger`（`N*n+1`、并发击杀、溢出顺延、Modifier）、受击顺序状态机、互塞骰子踢除退还逻辑、免费 1 HP 复活与 1:1 匀血边界（防扣死存活者）、`Transport.Lan` 回环 |
| **L2 单实例 Proton 冒烟** | 单 `.local/prefix` + `DevBridge` | ~30 秒 | MelonLoader 加载、45 个 Patch 全绿、隔离存档首次只读继承原版且原档零变动、非 999 统一 Seed、排行榜/统计始终拦截 |
| **L3 双实例 Proton 联机 E2E** | `.local/prefix-host` + `.local/prefix-client`，端口 `17890`/`17891` | ~60-180 秒 | 全自动脚本驱动：双开 -> 建房/加入 -> 首战 Fly 血量 `17` -> 互塞骰子与踢除退还 -> 放骰伤害实时同步 -> 受击顺序结算 -> 击杀 -> 一方倒地后验证 1 HP 免费复活与匀血 -> 各自选奖励 -> 地图同步走下一步；Phase 3 的 `e2e_phase3_runloop.py` 进一步覆盖混搭 4 角色大厅、Host 领队选路、Shop/Event/Treasure/Elite/Boss 节点离场屏障、多波精英战、Area 1 -> Area 2 区域切换与 vanilla 存档零污染 |

---

## 8. 分阶段实施路线图与工期排期（WBS）

| 阶段 | 核心交付物 | 预计规模 (LOC) | 难度 | 验收标准 (DoD) |
|---|---|---|---|---|
| **Phase 0：骨架与双开基建** | 创建 `DitdMods.sln` 6 项目骨架与 `DitdCoop.Tests`；迁移清理 `src/Probe`；改造脚本支持双实例 Proton 启动/停止（独立 prefix + 独立桥接端口） | ~600 C# + ~400 脚本 | 低 | `dotnet build/test` 全绿；单命令可稳定双开并干净双杀 |
| **Phase 1：垂直切片（引擎底座 + LAN 首战联机）** | 完成 `DitdFramework` 轻量底座（存档隔离、全解锁、屏蔽成就/榜单、Seed 注入、DevBridge）；完成 `Protocol`/`Core`/`Transport.Lan` 最小闭环；打通首战联机（`2n+1` HP、基础伤害同步、双屏障、极简 IMGUI 建房/加入） | ~2,600 C# + ~700 测试 | **高（风险清零）** | L3 双开自动化跑通首战：Fly HP=`17`，双端放骰血量同步归零，击杀获胜 |
| **Phase 2：完整战斗闭环** | 完整 `EnemyLedger`（格挡、40+ Modifier、召唤物缩放、溢出顺延）；Flash 骰子/符石即时增量；**全员受击 + 可调前后排受击顺序**（含 `IEnemyTargetPolicy` 接口）；**倒地观战 + 战后免费 1 HP 复活 + 1:1 无损自愿匀血**；状态 Hash 与失步纠偏 | ~2,200 C# + ~900 测试 | 中高 | L1 内存仿真 40+ 边界用例全绿；L3 连续打通含反伤先后手、召唤物、一方倒地复活与匀血的多场战斗 |
| **Phase 2.5：核心合作特色玩法包（已落地）** | **玩家间互塞骰子**（`PlaceDiceContext.System` 落盘、`HighlightAsGroup` 视觉区分、接收方最高优先级点击/覆盖剔除并退还发送方手牌与能量、回合末销毁不污染卡组）+ **对队友使用药水**（`SupportPotionUse/Ack/Reject` 回执、F8 面板 Teammate Support 区、粘性存档隔离与合规拦截探针） | ~1,800 C# + ~600 测试 | 中 | L3 双开自动化 `scripts/e2e_phase25_support.py` 验证：29 Patch 全绿与合规拦截、Host 塞 Attack/Boost 到 Client 棋盘生效连锁、Client 退回退还 Host 手牌与能量并取消 Ready、跨玩家 Block/Energy 药水生效、停联机后粘性隔离不污染原版存档 |
| **Phase 3：完整 Run 闭环 -> LAN MVP 交付（已落地）** | 同 Seed 地图与 Host 领队选路；奖励/商店/事件/强化/休息节点独立操作 + 离场屏障；区域切换与通关/团灭结算；全 4 角色大厅与清晰可读 IMGUI 队友 HUD；`F9` 热键迁移与 720p 自适应；LAN MVP 打包脚本与文档（协议 `0.3.0`，Hook 41 个） | ~3,200 C# + ~1,000 测试 | 中 | 双人通过 LAN / ZeroTier 完整打通一整张 Area（含商店、事件、精英、Boss）并同步进入 Area 2，零污染原版存档；`scripts/e2e_phase3_runloop.py` 与 `scripts/package-lan-mvp.sh` 全绿 |
| **Phase 4：正式分发版（已落地，协议 0.4.0）** | `DitdCoop.Transport.Steam`（`SteamMatchmaking` + `SteamNetworkingMessages` + 好友邀请）；战斗内断线重连（`SaveActiveRun` + `BattleRejoinSnapshot`）；原生风格 Canvas/TMP HUD 与战场并排替身/附着交互；`BackToLobby` 场景复位；Vanilla/Co-op 一键切换脚本 | ~2,000 C# + ~400 测试 | 中高 | 协议 0.4.0；`SteamP2PTransportCore` 与 Fake 后端全流程 L1 仿真；战斗中强退 Client 自动重连恢复并继续结算；五套双开 E2E 全绿；Clean-Room `ditd-coop-v0.4.0.zip` 打包通过 |
| **Phase 5.0（已落地，v0.5.0 / DitdFramework v0.2.0）** | 拖放松手赠骰、首次只读继承原版存档与默认消除 Debug 水印、联机成就可选/排行榜始终拦截、解除 `DitdFramework` 对 `DitdCoop.Protocol` 反向依赖、`DitdFramework.sln` 与独立引擎包、Clean-Room 扫描脚本与 GitHub Actions CI | 已完成 | 中 | 0 Warning 构建、267+ L1 全绿、双开 E2E 与 3 张 720p 实拍通过、双 Clean-Room ZIP 发布 |

**总规模汇总**：
- **Phase 0 ~ Phase 3（含互塞骰子/药水/匀血的完整 LAN MVP）**：约 **8,000 行 C# + 3,000 行测试与脚本**（AI 协作约 **9 ~ 15 个聚焦会话**）；
- **Phase 0 ~ Phase 4（含 Steam P2P 正式版）**：约 **9,800 行 C# + 3,400 行测试与脚本**（AI 协作约 **14 ~ 22 个聚焦会话**）。

---

## 9. 开源协议与版权合规防线（防原作纠纷）

为确保项目作为开源社区作品合法、安全、对原作者友好，强制执行以下四道防线：

1. **开源协议（已落地 `LICENSE`）**：
   - 本仓库全部原创代码采用 **MIT License**，附带清晰的 `AS IS / WITHOUT WARRANTY` 免责条款及 **Unofficial Fan-Made Project Notice**（明确声明非官方、非商业、无付费墙、与原开发商 ATICO 及发行商无任何关联）。
2. **严格 Clean-Room 与零游戏物料红线（已加固 `.gitignore`）**：
   - **严禁提交或分发任何游戏本体文件**：包括但不限于 `GameAssembly.dll`、`global-metadata.dat`、`Assembly-CSharp.dll`、Unity 资产包（`*.assets` / `*.resource`）、游戏贴图/音频/字体、存档样本（`*.bytes`）以及反编译出的任何 `.cs` 代码；
   - 本地开发依赖全部隔离在 `.local/`，同时受 `.gitignore` 与 `.git/info/exclude` 双重屏蔽；发布包（Release ZIP）仅包含本仓库编译产出的原创 DLL、配置文件与文档，由玩家在自己已购买的正版游戏目录中通过 MelonLoader 运行时加载。
3. **尊重正版与官方线上生态**：
   - 不包含任何绕过 Steam 校验或 DRM 的代码，所有联机玩家须持有正版《Die in the Dungeon》；
   - **强制屏蔽成就与 Steam 排行榜上传**：联机态拦截 `AchievementTracker`、`SteamLeaderboard` 与 `SteamStats` 写入，且独立存档隔离，绝不因联机/全解锁功能污染原版存档或官方 Steam 榜单。
4. **善意社区协作姿态**：
   - 在 `README.md` 致谢原游戏并引导支持正版；若官方后续发布官方联机或提出合理合规诉求，积极配合调整。

---

## 10. 研发与质量保障流程

仓库遵循“先核对 IL2CPP 程序集签名 -> 实现功能 -> 离线 L1 单测 -> 双开 Proton E2E -> 独立只读代码审查 -> Clean-Room 打包”的质量流程；所有代码编辑与验证均在隔离的本地副本与 `.local/` 环境中进行，不修改原版游戏目录。提交前必须保证 `dotnet build DitdMods.sln -c Release` 与 `dotnet build DitdFramework.sln -c Release` 均为 0 Warning / 0 Error，L1 单测全过，且 `scripts/check-clean-room.sh` 通过。
