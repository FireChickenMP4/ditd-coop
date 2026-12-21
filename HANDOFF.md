# Die in the Dungeon 联机与 Mod 引擎：概念验证交接（给 Neon）

> 目的：本文档汇总「Die in the Dungeon（Steam 中文名：骰死地牢）」的调研结论和本机概念验证（PoC）实测结果，供 Neon 撰写具体的 mod 引擎与双人联机方案书。
> 当前阶段只做了 PoC 验证，尚未写正式 mod 引擎/联机 mod；本仓库里的 `src/Probe`、`scripts/` 是 PoC 脚手架与证据。

## 0. 结论速览

- 游戏为 **Unity 2022.3.62f3 + IL2CPP**，官方纯单人，无 Steam 创意工坊、无官方 mod 支持。Steam 页面只有 Single-player 与 Steam Achievements。
- 社区唯一的 mod 是 GitHub 上的 `Skytttle/DITD-Archipelago`（Archipelago 多世界随机化，MelonLoader + Harmony），不是联机 mod；无任何现成 co-op/netplay mod。
- 本机 PoC 已验证：
  1. 在 Proton 下用 **MelonLoader v0.7.4 + .NET 6 Desktop Runtime** 成功注入游戏副本，Il2CppInterop 成功生成程序集；
  2. **12 个 Harmony patch 全部安装成功**，覆盖 GameManager/StartRun、BattleSystem.ChangeState、SeedSystem 等关键方法；
  3. mod 内自建 TCP 控制服务（`127.0.0.1:17890`），可从外部脚本**无键鼠全自动**完成：读取游戏状态、程序化开始 run、读取棋盘/手牌/敌人/HP/能量/RNG steps、放骰子、结束回合、击杀敌人、触发 SaveActiveRun、退出；
  4. 完整跑通一轮战斗：放 `Attack:3` + `Boost:3` -> 结束回合 -> 敌人 Fly 8->5 HP -> 进入下一回合（详见第 3 节和 `.local/logs/events-final.log`）；
  5. 存档 `SaveData_RELEASE.bytes` 是 **Odin Serializer JSON**（非标准 JSON，带 `$id/$type/$iref/$rcontent`），包含完整 `activeRunData`（地图层 run 状态：deck 每个骰子与面、圣物、药水、地图移动、seedSaveData(seed+rngSteps)、统计等），但**不包含战斗内状态**。
- 需要 Neon 重点拍板/设计的：双人玩法规则、同步架构（host 权威 vs lockstep）、解锁进度与存档隔离策略、mod 引擎边界与仓库组织、Steam vs LAN 传输。

---

## 1. 环境与复现方式（都在本机 `.local/`，被 git exclude，不进仓库）

| 项目 | 值/路径 |
|---|---|
| 仓库根 | `/home/fcmp4/workspace/DITD/` |
| 游戏副本（已装 MelonLoader） | `.local/game/`（约 1.5GB，原版安装目录未改动） |
| Proton prefix（独立，全新存档） | `.local/prefix/pfx/`（Proton Experimental 11.0-100） |
| 工具 | `.local/tools/`：MelonLoader v0.7.4 zip、windowsdesktop-runtime-6.0.36-win-x64.exe、dotnet SDK 6.0.428（`tools/dotnet/dotnet`）、Cpp2IL.exe、ilspycmd |
| 日志 | `.local/logs/`、`.local/game/MelonLoader/Latest.log`、`.local/game/UserData/DitdProbe/events.log`、prefix 下 `AppData/LocalLow/ATICO/Die in the Dungeon/Player.log` |
| 反编译产物 | `.local/decompiled/*.cs`（关键类 ILSpy 反编译）、`.local/notes/classes.txt`（3252 个类型） |
| 存档文件 | `.local/prefix/pfx/drive_c/users/steamuser/AppData/LocalLow/ATICO/Die in the Dungeon/SaveData_RELEASE.bytes` |

关键环境事实：

- 游戏版本：`120.0f2`（游戏内右上角显示 `5.2.0 (120.0f2)`）；`GameAssembly.dll` 46MB，`global-metadata.dat` 12.4MB；游戏目录内共 939 个 `Assets\Scripts\*.cs`（来自 metadata）。
- MelonLoader v0.7.4 的代理 DLL 是 **`winhttp.dll`**（不是旧文档里的 `version.dll`），Proton 启动需 `WINEDLLOVERRIDES="winhttp=n,b"`。
- IL2CPP 游戏需要 **Windows 版 .NET 6 Desktop Runtime 6.0.36 安装进 Proton prefix**（本机没装 protontricks，直接 `proton run windowsdesktop-runtime-6.0.36-win-x64.exe /install /quiet /norestart` 成功）。host 还需要 dotnet SDK 6.0.428 用来编译 mod。
- 首次启动需要 MelonLoader 下载 Cpp2IL 与 UnityDependencies：本机走了本地代理 `127.0.0.1:7897`（Clash 本地端口，无需切节点），之后已缓存；重跑无需网络。
- 启动脚本：`scripts/launch-game.sh`（设置上述环境变量 + `--melonloader.hideconsole`）；停止脚本：`scripts/stop-game.sh`（只杀 `.local/game` 副本进程与 PoC prefix wineserver）。注意：`SteamAppId/SteamGameId` 必须保留才能离线启动；如果本机 Steam 客户端正在登录状态，副本的 `SteamAPI_Init()` 可能成功并连接真实账号（触发时长/成就/云存档副作用），离线 PoC 请确认 Steam 未运行或使用独立账号/独立 prefix。
- `SaveGameData` / `SaveActiveRun` 写入的是 Odin JSON，带 `$iref:8` 这种非标准写法，Python 不能直接 `json.loads`；后续建议用游戏自带的 `Il2CppSirenix.Serialization` 读写。
- Steam API：在没有 Steam 客户端时 `Player.log` 有 `[Steamworks.NET] SteamAPI_Init() failed`，但游戏仍可离线运行；要验证 Steam 联机传输需要启动 Steam 并通过 Steam 以 AppID 2026820 启动（或配置 `steam_appid.txt`）。
- 截图：`niri msg action screenshot-window --id <窗口id> --write-to-disk true` 可在**不聚焦**游戏窗口的情况下截取该窗口到 `~/Pictures/Screenshots/`（副作用是同时写入剪贴板）。本轮验证时截过一次，确认能拍到游戏画面（教程对话框界面）。

---

## 2. 游戏内部结构（PoC 实测，供方案设计参考）

### 2.1 代码/事件体系

- `Assembly-CSharp.dll` 类型很多，命名空间统一被 Il2CppInterop 生成为 `Il2Cpp`；游戏脚本按 `Board/`、`Floor/Battle/`、`Map/`、`Managers/GameManager/`、`Run/`、`Dice/`、`Entities/`、`Relics/`、`Runestones/`、`SaveData/` 等分层。
- 大量 `I...Responsive` 响应接口（如 `IBattleTurnStartResponsive`、`IBattleEndTurnResponsive`、`IBattlePreExecuteDiceResponsive`），说明事件驱动结构清晰。
- 自定义事件容器 `SafeEvent<T>`：字段是 `Action<Object,T> InternalSafeEvent` + `AddObserver/RemoveObserver/TryAddObserver(identifier, action)`；`SafeEvent` 本身不是 C# event，接入可用 `AddObserver` 或直接 Harmony patch。已知静态事件：
  - `GameManager.GameStateChangeEvent`、`GameManager.StarRunEvent`
  - `BattleSystem.IntroEvent / StartTurnEvent / EndTurnEvent / EnterChangeTurnStateEvent / EnterTurnBeginningActionsEvent / EnterPreExecuteDiceEvent / EnterEnemyPhaseAfterPlayerEvent`
  - `RunInfo.CurrentFloorChangeEvent`
  - `Map.changeMapStateEvent / executeTileActionEvent / finishTileActionEvent / ...`
- 角色棋盘为独立子类：`CinderBoard / LisverBoard / MangoBoard / MangoBoardAlt / NeraBoard`（`BattleBoard` 为基类，含 `boardSlots` 等）。
- 可用的关键入口/查询：
  - `GameManager.Instance`（`Singleton<GameManager>.Instance`）、`GameManager.GetCurrentGameState()`
  - `GameManager.StartRun(RunInfo.NewRunData, ActiveCustomRun, bool playTransition)`
  - `RunInfo.CurrentRun`（`CurrentRunData`）、`RunInfo.CurrentFloor`（`Floor`）
  - `GameManager.LoadRun(SaveData)`、`SaveDataManager.SaveActiveRun()/SaveGameData()/LoadGameData()/StartContinueActiveRun()`
  - `GameManager.LoadNewBattle(ActiveMapTile, Il2CppReferenceArray<ActiveMob>)`
  - `DiceManager.Instance`、`SeedSystem.Rng`、`RunInfo.CurrentRun.Seed`
- `GameState` 枚举：`NONE, GameBoot, TitleScreen, RunStart, Map, MapDeath, MapAreaFinish, FloorInit, BattleFloor, EventFloor, LootFloor, ShopFloor, DungeonFloorInit, DungeonFloorProgress, FloorEndSuccess, FloorEndFail, GameOver, RunFinish, GameWin`。

### 2.2 开局/流程实测

- 构造 `RunInfo.NewRunData`：
  ```csharp
  new RunInfo.NewRunData(
      Player.CharacterName.Cinder,          // 初始只有 Cinder 解锁
      PlayerSkinData.Name.CinderDefault,
      Companion.Name.None,
      new Il2CppCollections.List<RelicData.Title>(), // 初始圣物列表
      Difficulty.Level.D1,
      RunInfo.NewRunData.TutorialMode.ForceTutorialInactive)
  ```
- `GameManager.StartRun(newRunData, null, false)`（`playTransition=false`）：
  - 自动进入 Map 状态并触发 `SaveDataManager.SaveActiveRun()`（约 1 秒内）；
  - 随后自动加载首场战斗，不需要任何点击；应用 `Application.runInBackground=true`/关 vsync 后，从 `startrun` 到 `SelectDice` 约 8.5 秒（未优化且窗口在非活动 workspace 时曾观察到 12~45 秒）；
  - 状态推进：`Intro -> StartTurn -> DrawDice -> PreBoardActions -> ShowBoard -> TurnBeginningActions -> SelectDice`，全部通过 `BattleSystem.ChangeState` 可 patch/记录。
  - 如果 `playTransition=true`（游戏正常 UI 流程默认）：会播放开场过场/教程；**首局默认 D0 + TutorialMode.LetRunDecide 会弹出教程对话**（截图确认：Instructoad “Welcome to Die in the Dungeon!”），需点击才会继续，因此自动化测试建议 `playTransition=false` 或 `ForceTutorialInactive`。
- 通过 UI 路径复现：`CanvasTitleScreen.OnClickNewRunButton()` -> `CharacterSelection` 显示 -> `CharacterSelection.SelectedCharacter(list[0])` 会直接触发游戏自己的 `GameManager.StartRun`（D0、seed=999）。这条路径同样受教程对话/过场影响，且需要窗口可见否则过场卡住。
- 实测完整一轮战斗（`scripts/poc_smoke.py` 手工等价操作）：
  1. 进战斗 `SelectDice` 时：玩家 Cinder HP 20/20，能量 3，手牌 5 个骰子（Boost:3, Attack:3, Block:2, Boost:2, Heal:1），敌人 `Fly` HP 8；
  2. `board.PlaceDiceOnSlot(activeDice, player, slot, BattleBoard.PlaceDiceContext.Player, false, null)` 把 Attack:3 放到 (4,4)、Boost:3 放到 (5,4)，能量 3->1，`diceOnBoard` 两个骰子，`BoardSlot.TryGetPlacedDice` 能查到；
  3. `FinishTurnUI.OnClickFinishTurnButton()` 触发结算：`PreExecuteDice -> EnemyPhaseBeforePlayer -> ExecuteDice -> EnemyPhaseAfterPlayer -> EndTurn -> StartTurn -> DrawDice`，Fly HP 8->5，玩家 HP 20->18（吃 Fly 2 点伤害），进入第 2 回合；
  4. `BattleSystem.DebugKillAllEnemies()` 触发胜利流程 `DefeatedAllEnemies -> WinBattle -> SelectReward`，金币 0->1。

> 注意：直接调用 `GameObjectDice.PlaceOnBoard(slot, entity, ctx)` 会把骰子从手牌移到 board 列表并扣能量，但**不会**挂到 `BoardSlot`、不会产生战斗效果（实测攻击/格挡都未生效）。必须用 `BattleBoard.PlaceDiceOnSlot(ActiveDice, Entity, BoardSlot, PlaceDiceContext, ...)` 或走 UI 的 `BoardSlot.OnPointerClick`。

### 2.3 战斗/骰子相关 API

- `BattleSystem`：
  - `CurrentTurnState`（`TurnState` 枚举）、`currentTurnCount` 字段（注意 `CurrentTurnCount` 是 `ref int` 属性，interop 读出来是垃圾值，别用）；
  - `battleInfo`（`BattleInfo`）里有 `Player/player`、`CurrentActiveEnemies`（`List<Enemy>`）、`CurrentTurnNumber`、`RandomBattleSeed`、`RandomTurnSeed`、`isBattleEnded`、`isFirstTutorial` 等；
  - `Player`、`BattleValues`、`GameData` 属性；
  - 状态入口 `ChangeState/EnterSelectDice/StartBattleActions/EnterPreExecuteDice/EnterEnemyPhaseBeforePlayer/.../EnterEndTurn/EnterWinBattle/EnterSelectReward/EnterCompleteArea/EnterCompleteRun`；
  - 调试方法 `DebugKillAllEnemies()/DebugKillSelectedEnemy()/DebugForceFinish()/SkipToWinScreen()/SetShouldEnemiesAttack(bool)` 等（适合自动化测试）。
- `Entity`：`CurrentHealth / MaxHealth / CurrentBlock / IsDead` 等；`Enemy` 有 `EnemyName`；角色类 `CinderPlayer/LisverPlayer/NeraPlayer/MangoPlayer`。
- `DiceManager.Instance`：`diceInHand`/`diceOnBoard`（`DiceList.allDice: List<ActiveDice>`）、`diceInDrawPile`/`diceInDiscardPile`、`currentEnergy`、`GetAllGODicesOnHand()`（`GameObjectDice[]`）、`GetAllPlayerGODicesOnBoard()`、`ResetEnergy()/ReplenishEnergy()/MoveDiceToBoard(ActiveDice)` 等；`ActiveDice` 有 `FirstType/CurrentFace/CurrentFaceValue/uid/permanentProperties/...`。
- `BattleBoard`：`boardSlots`（4x4 坐标；Cinder 有 9 个 active 槽，坐标 x/y 在 3..7 区间，如 (4,4)..(6,6)）、`activeBoardSlots`、`GetAvailableEmptySlots()`、`FindSlotWithThisCoord(Vector2Int)`、`PlaceDiceOnSlot(...)`、`PlaceDiceOnBoard(...)`、`GetSlotThisDiceIsIn`、`GetTargetSlots` 等；
- `BoardSlot`：`coord`、`TryGetPlacedDice(out GameObjectDice)`、`HasPlacedDice`、`IsEmptyAndAvailable()`、`locked`、`PlaceDice(GameObjectDice)`、`GetBattleActions()` 等；
- `FinishTurnUI`：`OnClickFinishTurnButton()`（模拟结束回合按钮）；`IsFinishTurnButtonInteractable()`。

### 2.4 种子与 RNG（联机同步关键）

- `SeedSystem`（在 `CurrentRunData.Seed` 实例上）：
  - 字段 `seed`；常量 `Null_Seed_Value = -1`、`First_Seed_Value = 999`；
  - 方法 `Seed(bool mapGeneration=false)`（返回 int）、`InitSeed()`、`ForceSeed(ref int seed)`、`ForceRngStepsFromSaveData()`、`StartRun(NewRunData, ActiveCustomRun)`、`LoadRun(ActiveRunData)`、`EndRun(bool)`、`ResetRun()`、`SeedEndsInThisNumber(int)`；
  - 静态 `SeedSystem.Rng`：**9 个随机上下文**（`Context` enum：General / Battle / Hand / Dice / Enemy / Relic / Event / Reward / Potion）；`RngSteps` 里另有独立的 `mapRngStep` 字段（没有 Context.Map）；`RngSteps` 字段：`generalRngStep/handRngStep/battleRngStep/diceRngStep/enemyRngStep/relicRngStep/eventRngStep/mapRngStep/rewardRngStep/potionRngStep`（初始 -1 或 0）；`Rng.CurrentRNGSteps`、`Rng.ResetSteps()`、`Rng.ForceRngSteps(ref RngSteps)`；
  - RNG API：`Rng.RandomIntRange(ref int min, ref int max, Context ctx)`、`RandomIntRange(ref int, ref int, ref Random)`、`RandomFloatRange`、`RandomInt/RandomDouble/RandomValue`、`EnumerableIntRange`、`GetRandomRng(Context)` 等；
  - 保存结构 `SaveData.ActiveSeedSaveData { int seed; RngSteps rngSteps; }`（存在 `activeRunData.seedSaveData`）。
- 实测现象（需 Neon/后续继续确认）：
  - `GameManager.StartRun` / `SeedSystem.StartRun` 后 `seed=999`（First_Seed_Value），**未观察到 `SeedSystem.Seed()` 被调用**（已 patch 但零次触发）；`InitSeed()` 也会把 seed 重置回 999；`ForceSeed(111)` 能把 seed 改成 111，但随后 `InitSeed()` 又变回 999。
  - 两次独立重启 + 全新 run 的首战逐字段一致（已落盘证据：`.local/logs/poc_smoke_runA.jsonl` 与 `poc_smoke_runB.jsonl`）：敌人 Fly(8HP)、手牌 (Boost:3/Attack:3/Block:2/Boost:2/Heal:1)、`random_battle_seed=1351050993`、`random_turn_seed=1351050994`；首回合结束后的结果也完全一致（Fly 5HP、玩家 18HP、turn=2、`random_turn_seed=1351050995`、RNG steps 相同）。另外较早的多次直接 run 也观察到相同首战数值。
  - 说明：seed + rngSteps 的确定性是成立的（同样 seed+steps 得到相同随机序列）；首战可能是固定教学/首战，或正常 UI 流程在别处做了种子随机化（尚未验证）。**做 lockstep 前必须搞清正常新游戏的 seed 来源**；做 host-authoritative 则影响较小。
  - `SaveActiveRun` 中保存了 `seedSaveData`（seed + rngSteps），`LoadRun` 可恢复；`ForceRngStepsFromSaveData` 用于从存档恢复。

### 2.5 存档与解锁

- 存档结构（`SaveData_RELEASE.bytes`，Odin JSON）：
  - `userData`: `stats`, `info`, `completedAchievements`（`List<Achievements.Title>`）, `runHistoryEntries`, `testerName` 等 —— **解锁进度由 `completedAchievements` + `Unlockables.IsUnlockable` 驱动**（角色、骰子、圣物、药水等；初始角色只有 Cinder，`CharacterSelection.GetNumberOfAvailableCharacters()`=1）。
  - `activeRunData`（`SaveData.ActiveRunData`）字段（实测保存文件）：`version, timestamp, deck(ActiveDeckSaveData: dice/faces/uid/types/properties), relics, potions, defeatedEnemies, allMinionDragonflyFleed, mapMoveData, coordHistory, dungeonIndex, achievementsCompletedBeforeRun, achievementsCompletedDuringRun, selectedChallenges, completedChallenges, failedChallenges, seedSaveData, stats, timer, mapAreas, tutorials, playerEntity, playerName, playerSkin, companionName, initialRelics, maxRelicsLimit, currencyAmount, diceUID, moveDiceUID, difficultyLevel, startingExperience, activeCustomRunSaveData, startedTrueEnding, futureBattleChanges/futureEventChanges/futureShopChanges/futureMapChanges, ...` 等。
  - `SaveDataManager` 静态入口：`SavedData`, `SavePath`, `GetSaveFileName(slot)`, `GetSavePath(slot)`, `TotalAmountSlots`, `DefaultActiveSlot`, `CurrentActiveSlot`, `ChangeActiveSlot(int)`, `SaveGameData/LoadGameData/CreateNewGameData/Init/ResetAll/ReloadTitleScreen`, `ShouldLoadActiveRun`, `SaveActiveRun/DeleteActiveRun/StartContinueActiveRun/EndContinueActiveRun/CaptureActiveRunScreenshot/LoadActiveRunScreenshot`。
  - 游戏在 `OnEnterRunMap` 会自动 `SaveActiveRun()`；手动调用 `SaveActiveRun()` 在战斗中只会保存地图层 run 状态（**不含战斗内敌人/手牌/回合状态**），因此“战斗中断线重连/中途存档”需要自行序列化战斗态或用 seed+steps+输入 replay。
- 存档隔离：PoC 通过独立 Proton prefix 天然隔离（全新 `SaveData_RELEASE.bytes`，不影响真实存档）。Mod 引擎可进一步 hook `SaveDataManager` 的路径/槽位方法，或在启动器层为 vanilla / modded 使用不同用户目录/prefix/存档名。

### 2.6 联机相关现状

- 游戏自己的代码里**没有联机/Lobby/Netcode**（metadata 中只有 Steamworks.NET 与 Unity InputSystem 的 MultiplayerEventSystem 之类引擎字符串）。
- 自带 `com.rlabrecque.steamworks.net.dll` + `Assets/Scripts/Steam/SteamManager.cs`、`SteamScript.cs`，理论可用 Steam Networking（`SteamNetworkingMessages`/P2P/Lobby）；但游戏未初始化 Steam 房间/联机逻辑，需要 mod 自己写。
- 可选传输：
  1. **LAN TCP/UDP/WebSocket**：PoC 用 127.0.0.1 TCP 已验证可行；局域网、ZeroTier/Tailscale 虚拟内网都能直接用；实现最简单，适合先做 PoC/联机本体。
  2. **Steam P2P**：Steamworks.NET 的 `SteamNetworkingMessages` 或 `SteamNetworkingSockets` + Lobby；需要 Steam 客户端运行且通过 Steam 启动 AppID 2026820，测试需要真实 Steam 环境/双账号；优点是不用端口/内网穿透。
  3. 其他：直接公网 IP 端口映射（不推荐，除非用户自担风险）。

---

## 3. 本 PoC 已做的验证（证据与脚本）

### 3.1 Probe mod（`src/Probe/`）

- `DitdProbe.csproj`：net6.0 类库，引用 `.local/game/MelonLoader/net6` 的 MelonLoader / 0Harmony / Il2CppInterop.Runtime 和 `.local/game/MelonLoader/Il2CppAssemblies` 的 Assembly-CSharp / Il2Cppmscorlib / Il2CppSystem / Il2CppSirenix.Serialization 等；编译后自动复制 DLL 到 `.local/game/Mods/`。
- `ProbeMod.cs`：MelonLoader Mod，`OnInitializeMelon` 启动 TCP 服务 `127.0.0.1:17890`，命令在 `OnUpdate` 主线程执行（避免 Unity/IL2CPP 线程问题）；事件写入 `.local/game/UserData/DitdProbe/events.log`。
- 已安装的 12 个 Harmony patch（全部 `patch OK`）：
  `GameManager.StartRun`、`GameManager.LoadRun`、`GameManager.OnEnterBattle`、`GameManager.OnEnterRunMap`、`BattleSystem.ChangeState`、`SeedSystem.Seed`、`SeedSystem.ForceSeed`、`SeedSystem.InitSeed`、`SeedSystem.StartRun`、`SeedSystem.ForceRngStepsFromSaveData`、`FloorSystem.FloorStart`、`SaveDataManager.SaveActiveRun`。
- 控制命令（换行分隔，一行一请求一响应；客户端 `scripts/probe-client.py` / `scripts/probe_lib.py`）：
  - `ping`
  - `status` -> JSON：scene、game_state、run（seed/currency/player/difficulty/rng steps）、floor、battle（turn_state/turn_count/random_battle_seed/random_turn_seed/player HP/block/enemies HP/block）、dice（energy/hand/board）
  - `board` -> 棋盘所有槽位坐标/active/locked/dice
  - `slot <x> <y>` -> `TryGetPlacedDice` 检查
  - `startrun [Character] [Difficulty] [transition]`（默认 Cinder D1 false；false 可免过场）
  - `place <handIndex> [x y]` -> `BattleBoard.PlaceDiceOnSlot`
  - `finish` -> `FinishTurnUI.OnClickFinishTurnButton()`
  - `debugkill` -> `BattleSystem.DebugKillAllEnemies()`
  - `loadrun`、`save`、`savegame`；**已移除 `battle` 命令**：实测 `GameManager.LoadNewBattle(null, null)` 会在 `Floor+RoomBattle.GetTheme()` 抛 `IndexOutOfRange`，需要有效地图 tile/ActiveMob 才能手动开战；正常 `startrun` 会自动进首战
  - `seed`、`force_seed <int>`、`gen_seed [bool]`、`init_seed`、`rng_reset`（注：`next_seed` 已移除，因为 `SeedSystem.Seed` 在 `StartRun` 路径根本不被调用，之前通过 Seed postfix 覆盖的方案无效）
  - `events [n]`（返回 JSON 字符串数组）、`types [filter]`（返回转义后的单行 JSON 字符串）、`help`、`quit`；所有响应均为单行，避免多行帧边界问题
  - UI 辅助：`ui_list [filter]`、`ui_click <substr>`、`ui_newrun`、`charstate`、`selectchar <idx>`、`startchar [input|response]`
- 限制/已知问题：
  - `BattleSystem.CurrentTurnCount` 是 ref 属性，interop 读出来垃圾值；已改用 `currentTurnCount` 或 `BattleInfo.CurrentTurnNumber`。
  - 直接 `GameObjectDice.PlaceOnBoard` 不挂槽，已改用 `BattleBoard.PlaceDiceOnSlot`。
  - `RunInfo.CurrentFloor` 在部分时机/手动 LoadNewBattle 时可能为 null（正常从 StartRun 进首战时非 null 且 `IsRoomBattle=true`）。
  - 游戏窗口放在非活动 niri workspace 时状态机/DOTween 明显变慢（未优化时每步约 2 秒，整场到 SelectDice 曾需 40+ 秒）；已在 `OnInitializeMelon` 设置 `Application.runInBackground = true`、`QualitySettings.vSyncCount = 0`、`Application.targetFrameRate = 60` 后，非活动窗口下 startrun->SelectDice 约 8.5 秒（证据 runA/runB）。
  - `Player.log` 在两次 run 里都有 `ERROR! Stuck while choosing type for tile! Defaulting to Battle type...`（`MapStart -> CreateTilesProcedural`）；尚不确定是自定义 `NewRunData`/tutorial 禁用/seed=999 引起还是原版行为，后续做地图/联机前需确认。
  - 控制服务是无认证的 loopback TCP，只适合开发/PoC；如果集成进 mod 引擎必须默认关闭或加 token/白名单，并确保只写隔离 profile。
  - 无 Steam 客户端时 `SteamAPI_Init() failed`，不影响离线流程。

### 3.2 自动化脚本

- `scripts/launch-game.sh`：启动 PoC 副本（含环境变量、`--melonloader.hideconsole`）。
- `scripts/stop-game.sh`：按路径只杀 `.local/game` 实例并 `wineserver -k` PoC prefix。
- `scripts/probe-client.py`：发一条命令并打印响应。
- `scripts/probe_lib.py`：`send()/cmd_json()/wait_for()` 封装。
- `scripts/poc_smoke.py [tag]`：自动开始 run、等待 `SelectDice`、放 `Attack` 与 `Boost` 到槽位并断言 `placed=true`/能量下降/board 占用、`finish`、等待 `turn_count` 递增、断言敌人掉血与回合推进；输出 `.local/logs/poc_smoke_<tag>.jsonl`，失败会抛异常退出非 0。runA/runB 均 PASS。
- 关键日志：
  - `.local/logs/events-runA.log`、`events-runB.log`：两次完整 run 的 Harmony 事件序列（`startrun -> OnEnterRunMap -> SaveActiveRun -> Battle Intro..SelectDice -> ...`）；
  - `.local/logs/poc_smoke_runA.jsonl`、`poc_smoke_runB.jsonl`：两次自动化的完整状态/棋盘/放置/结算记录（含 enemy HP 8->5、turn 1->2、player 20->18，两次一致）；
  - `.local/logs/events-final.log`：更早一次 DebugKill 流程（`SelectDice -> DebugKill -> EnemyPhaseAfterPlayer -> EndTurn -> DefeatedAllEnemies -> WinBattle -> SelectReward`）。

### 3.3 证据文件索引

- 事件日志：`.local/logs/events-final.log`
- 反编译关键类：`.local/decompiled/`（`SeedSystem.cs`、`RngSteps.cs`、`BattleSystem.cs`、`BattleBoard.cs`、`BoardSlot.cs`、`DiceManager.cs`、`GameManager.cs`、`SaveDataManager.cs`、`SaveData.cs`、`CurrentRunData.cs`、`RunInfo.cs`、`CharacterSelection.cs`、`FinishTurnUI.cs`、`CharacterSelectorStartButtonController.cs` 等；`SaveData` 的嵌套类型都在 `SaveData.cs` 一个文件里）
- 类型清单：`.local/notes/classes.txt`
- 存档样本：`.local/prefix/pfx/drive_c/users/steamuser/AppData/LocalLow/ATICO/Die in the Dungeon/SaveData_RELEASE.bytes`
- 游戏日志：`.local/game/MelonLoader/Latest.log`、prefix 下 `Player.log`
- 截图（已删除临时测试图；命令可用）：`niri msg action screenshot-window --id <id> --write-to-disk true`

---

## 4. 给 Neon 的方案设计输入（重点）

### 4.1 双人合作玩法（用户设定）

- 用户需求：两个人一起打怪，类似杀戮尖塔 co-op；敌人血量设计 `2n+1`（相对于单人血量 n）。
- 待设计的问题：
  1. 两人各自一个角色/一块棋盘在同一场战斗，还是共用一块棋盘？
  2. 回合顺序：共享回合（各自放骰后一起结算）、轮流行动、还是同时倒计时？DITD 单人 `SelectDice` 是放置阶段、`FinishTurnUI` 结束回合；双人需要决定怎么合并 `SelectDice` 与 `FinishTurn`。
  3. 敌人共享还是各自敌人？目标选择、护盾/治疗/增益跨玩家作用如何判定？
  4. 地图/商店/事件/奖励/圣物/骰子池：共享进度（host 决定）还是各拿各的？掉落怎么分？
  5. 死亡/失败/复活：一人死亡另一人继续还是团灭？
  6. 解锁内容是否在联机可用（见 4.3）。
- 建议第一版玩法：同场战斗、双角色双棋盘（各自手牌/能量）、共享敌人列表与 turn flow（双方都点结束回合后进入结算）、敌人 HP 按 `2n+1`；地图/奖励走 host 权威；先用 `Cinder` 默认角色降低复杂度（其他角色需解锁）。

### 4.2 联机同步架构建议

两条路线：

**A. Host 权威（推荐先做 PoC）**
- host 实例跑真实游戏逻辑；client 同步输入/渲染/UI。
- 动作协议：`PlaceDice(uid, x, y)`、`FinishTurn`、`SelectReward(...)`、地图移动等；host 执行后广播状态事件（或周期 snapshot + 增量）。
- 快照：
  - 地图层可直接利用游戏现有 `SaveActiveRun`（Odin JSON，含完整 deck/relic/map/seed steps）给 client 做“Continue Run”/恢复；`GameManager.LoadRun(SaveData)` 可加载；
  - 战斗内没有现成序列化，需要自建战斗 snapshot（玩家/敌人 HP/block/modifiers、dice 状态、board slot、turn state、BattleInfo 随机 seed）或采用“host 只广播动作/结果事件 + client 本地播放”的近似方案。
- 优点：不依赖全链路确定性，能容忍动画/协程异步；缺点：要写状态序列化/同步与去同步校验（状态 hash）。

**B. 确定性 lockstep**
- 利用 `SeedSystem` + `RngSteps` + 输入序列：双方从相同 seed 与 steps 开始，按相同顺序应用动作；每步比对状态 hash。
- 需要先解决第 2.4 节的 seed 来源疑问（正常新局种子在哪随机化/首战是否固定），以及验证敌人 AI/目标选择/动画计时没有额外非确定性；可用 `SaveActiveRun` 的 `seedSaveData.seedStep` 做校验点。
- 实现更轻量（不需要每帧状态同步），但风险高、排错难；可作为 host 权威的校验层，而不是第一版主架构。

**网络传输**：先 LAN TCP（本机/内网/ZeroTier；PoC 已证明 TCP 控制通道可行），再包一层 Steamworks.NET（SteamNetworkingMessages + Lobby）用于正式分发。

### 4.3 解锁进度与存档隔离

用户的想法：联机可能涉及解锁进度问题，倾向“单独一个额外存档全解锁打”或“以进度落后一方为准”。

- 现状：解锁由 `SaveData.userData.completedAchievements` + `Unlockables.IsUnlockable` 控制；PoC 独立 prefix 是全新存档（仅 Cinder），所以目前只能测试 Cinder。
- 方案 A：**专用联机 profile，全解锁**（推荐先做）
  - 优点：联机双方内容一致，测试可复现，不污染原版解锁/成就；
  - 实现：mod 引擎提供独立存档文件/目录（例如 `SaveData_MODDED.bytes` 或独立 profile slot），首次生成一份全解锁存档（或读取 host 全解锁档复制）；启动器选择 vanilla/modded profile。
- 方案 B：**以进度落后一方为准 / 双方交集**
  - 公平但复杂：需要读取双方 `completedAchievements` 求交集/最小集合并限制可选内容；联机中解锁是否写回原档也要决定；建议只在引擎层做 profile 隔离后再考虑。
- 存档隔离实现候选：
  - mod 引擎 hook `SaveDataManager` 的存档路径/槽位（`SavePath` / `GetSavePath` / `GetSaveFileName` / `ChangeActiveSlot`），为 modded 使用独立目录或独立 slot；
  - 或启动器为 vanilla/modded 使用不同 Proton prefix/用户目录（PoC 已验证这种方式最简单可靠）；
  - 注意还有截图文件/References 缓存文件同目录。

### 4.4 Mod 引擎与仓库组织（用户关注点）

- **不要把 loader 重写成引擎**：MelonLoader v0.7.4 已可用（IL2CPP interop、Harmony、程序集生成、Mods 目录、UserData）；BepInEx 6 IL2CPP 是备选但更不成熟且与 MelonLoader 互斥，社区现有 mod（Archipelago）用 MelonLoader，建议沿用 MelonLoader。
- “Mod 引擎”建议做成 MelonLoader 上的框架 mod（类似 BaseMod/ModTheSpire）：
  - 必备 MVP：mod manifest/依赖发现、统一日志/配置、事件与 Harmony 钩子注册中心（封装 `HarmonyInstance.Patch`、失败日志、版本检查）、**存档隔离 profile**、**测试控制服务**（PoC 已实现雏形）、启动期检查/版本探针；
  - 进阶：内容注册（新 Dice/Relic/Potion/Enemy；需要克隆 ScriptableObject/资产与 IL2CPP 类注入，工作量最大，建议后置）、UI 扩展、网络抽象层（LAN/Steam transport）；
  - 风险：IL2CPP 反射/资源注入难度高、游戏更新（120.0f2）会破坏 patch、官方无 mod 支持。
- 仓库组织：
  - 建议 `ditd-framework`（引擎，SemVer 发布 DLL/API 文档）与 `ditd-coop`（联机 mod，依赖引擎）分开；
  - **Git submodule 注意**：submodule 适合共享源码，但容易出现 detached HEAD、拉取忘记 `--recursive`、版本升级要两次提交（子模块指针+父仓）、CI 配置繁琐；更推荐 **NuGet 包/GitHub Packages 或本地 NuGet feed** 发布引擎 DLL+API，coop 通过 `PackageReference` 引用；如果坚持用 submodule，建议 pin 到 release tag，并在 README 写清更新/初始化流程；
  - 当前 PoC 阶段：本仓库 `/home/fcmp4/workspace/DITD/` 已 `git init`，`.local/` 通过 `.git/info/exclude` 排除（存本地副本/工具/反编译/日志，不进仓库）；正式拆分时可新建两个 repo，`src/Probe` 可作为 `ditd-framework` 的起点。
  - 后续可做 mod 启动器：选择 vanilla / mod engine；vanilla 方案可用 `--no-mods`（MelonLoader 仍加载但跳过 mod）或独立干净副本/不同 prefix；modded 用 `WINEDLLOVERRIDES=winhttp=n,b` + MelonLoader。

### 4.6 平台范围与 host/client 代码组织建议

**平台范围（Proton 的影响）**
- 本 PoC 跑的是游戏的 **Windows x64 IL2CPP 构建**，在 Linux 上只是用 Proton 包一层 Wine；mod 是 net6.0 的 Windows DLL，在 Wine 里看到的路径/环境都是 Windows 语义（`Z:\...`、`AppData\LocalLow`）。因此不需要给 mod 做 Linux 原生移植，也不需要考虑 Proton 与 Windows 之间的 ABI 差异。
- 建议正式项目**只支持 Windows x64 构建**（Steam 直接运行或 Proton/Steam Deck 运行都一样），不处理 macOS 原生版（游戏有 macOS 版本，但 IL2CPP mod loader 支持度与 Windows 不同，首版直接排除）。host 和 client 必须使用**相同的游戏版本 + 相同的 mod 版本 + 相同的引擎版本**，握手时校验版本号并在不一致时拒绝连接。
- CI/自动化测试只需 Linux + Proton（本 PoC 已验证），或 Windows 原生跑同样流程。

**为什么需要把 host / client 代码隔开**
- 虽然 host 也是玩家（listen-server 模式：host 进程里同时跑权威逻辑和本地玩家），但**权威逻辑**和**客户端逻辑**的职责完全不同：前者只有 host 能执行，后者只做输入发送、状态镜像和表现。如果混在一个类里，很容易出现“client 也改了本地战斗状态导致不同步”或者 host 代码泄漏进 client 路径的问题，后续做断线重连、状态校验会非常难。

**建议的模块/项目拆分（由内到外）**
- `Coop.Protocol`：纯 .NET（尽量不引用 Il2Cpp）的共享库：消息 DTO、序列化（建议 JSON 或内存二进制）、协议版本、玩家 ID、消息类型、状态 hash、错误码。可单测、可作为引擎和 coop 之间的契约。
- `Coop.Runtime` / `Coop.Core`：纯逻辑：回合/会话状态机、动作校验、重放/去重、序号 ack、snapshot/delta 合并；不直接访问 UnityEngine/IL2CPP 对象，靠适配器接口与游戏交互。
- `Coop.Host`（server 端）：`ICoopAuthority` 的实现 + 游戏权威适配器。只允许在 host 进程创建：把 client 意图（`PlaceDice/FinishTurn/...`）应用到真实游戏逻辑，产出事件/快照/hash 广播；本地玩家也走同一套意图路径（本地环回），不要为本地玩家写特权捷径，避免 host/remote 行为不一致。
- `Coop.Client`：`ICoopView` 的实现：只保存 host 同步来的镜像状态，发送输入意图，接收事件并驱动表现/UI；不直接修改权威 run/battle 状态。client 进程里不应该引用 `Coop.Host` 类型。
- `Coop.Transport.*`：`ITransport` 接口的 LAN TCP 实现、后续 Steam（SteamNetworkingMessages）实现；只负责收发字节/消息，不理解游戏逻辑。
- `Engine/Adapter`：与游戏强耦合的 MelonLoader/Harmony 钩子、IL2CPP 反射/存档读写、状态快照读写，集中在适配器层；尽量薄，把数据转成 `Coop.Runtime` 的纯数据模型。引擎本身不包含联机业务规则。

**代码层面的硬边界建议**
- host 与 client 共用 `Coop.Protocol`/`Coop.Runtime`，但 `Coop.Host` 与 `Coop.Client` 分别引用、分别编译成独立程序集（或至少独立 namespace + 明确目录）；client 只暴露 `ICoopView`，host 只暴露 `ICoopAuthority`，两边不直接互相调用。
- 所有状态变更只通过 host 广播的 `Snapshot/Delta/Event` 应用到 client；client 的输入只是**意图**，必须等 host ack 后才体现在权威状态里。
- host 也是玩家的本地视图同样通过 `ICoopView` 读取，避免 host 代码直接读真实游戏对象给 UI/逻辑用，保证 host 与 remote 视图一致性。
- 协议带 `protocolVersion` + `gameVersion` + `modVersion`；每条消息带 `seq`/`ack`；周期发送状态 hash（可在 `Coop.Runtime` 用纯逻辑计算），发现不一致时拒绝继续或请求全量 snapshot。
- 联机入口做成 `CoopSession.StartHost()/StartClient()`，不要散落在 Harmony patch 里；patch 只负责把游戏事件转成适配器事件。

### 4.5 自动化测试（用户问题）

- 结论：**本机自动化可行**，Probe mod + TCP 控制服务已验证无键鼠跑完整流程；不需要用户一直协助。
- 建议测试分层：
  1. 纯逻辑单元测试（协议编解码、状态 diff/hash、存档序列化）；
  2. 单实例集成测试：启动 PoC prefix -> `startrun ... false` -> 等 `SelectDice` -> `place/finish` -> 断言 HP/回合/状态；`save`/`loadrun`/重连测试；固定 seed+动作序列对比状态 hash（回归）；
  3. 双实例联机测试：两个独立 prefix/工作目录 + 不同本地端口（或不同 127.0.0.1 端口），用 `scripts/probe_lib.py` 驱动两端；CI 需要 Linux + Proton + 显示环境（本机用 niri；无头环境需另搭虚拟 Wayland/Xvfb 或保留可见窗口，窗口非活动时动画慢但可用）；
- 需要用户协助的场景：真实 Steam 双账号/Steam P2P 验证、Windows/macOS 端行为、需要人工点教程/视频的 UI 流程、发布前真机体验。其余（启动、注入、命令驱动、断言、截图）可自动化完成。
- 自动化注意：测试时用独立 prefix/存档，避免污染真实存档；`save` 只在 map 层完整，战斗断线重连要按第 4.2 节设计 snapshot；窗口可见性影响速度（见 3.1）。

---

## 5. 待确认问题 / 风险清单（建议 Neon 在方案书中明确）

1. 双人玩法规则细节（棋盘共享/独立、回合顺序、敌人 HP 2n+1 的换算、奖励/地图/死亡）。
2. 同步架构选型：host 权威快照 vs deterministic lockstep；建议先 host 权威。
3. 正常新游戏 seed 初始化路径（2.4 节）；首战固定化是否影响 lockstep。
4. 战斗内状态快照/重连方案（ActiveRunData 只到地图层）。
5. 解锁策略：全解锁独立 profile（推荐）vs 落后方/交集；存档隔离实现层（引擎 hook vs 启动器 prefix）。
6. Steam P2P 验证路线（需要 Steam 运行 + AppID 2026820；LAN 优先）。
7. Mod 引擎 MVP 范围与仓库拆分（framework/coop、NuGet vs submodule）。
8. 版本锁定与更新维护策略（当前 120.0f2 / UI 5.2.0；MelonLoader 0.7.4；Proton prefix 固定 .NET 6.0.36）。
9. 合规/分发：官方无 mod 支持，非官方 fan project；不修改/分发游戏本体资源。

---

## 6. 命令速查

```bash
# 启动/停止 PoC 副本（Linux + Proton）
cd /home/fcmp4/workspace/DITD
scripts/launch-game.sh          # 后台/前台启动，日志 .local/logs/game-launch.log
scripts/stop-game.sh

# 控制 probe（游戏运行时）
python3 scripts/probe-client.py ping
python3 scripts/probe-client.py status
python3 scripts/probe-client.py startrun Cinder D1 false
python3 scripts/probe-client.py board
python3 scripts/probe-client.py place 1 4 4
python3 scripts/probe-client.py finish
python3 scripts/probe-client.py events 50

# 编译 probe mod
export DOTNET_ROOT=$PWD/.local/tools/dotnet
export PATH=$DOTNET_ROOT:$PATH
dotnet build src/Probe/DitdProbe.csproj -c Release

# 反编译查询（如需更多类）
export PATH=$PWD/.local/tools/tools-bin:$PATH
A=.local/game/MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll
ilspycmd -t Il2Cpp.<TypeName> "$A" > .local/decompiled/<TypeName>.cs
```
