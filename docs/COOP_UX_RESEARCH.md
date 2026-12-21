# DITD Co-op 联机玩法与交互体验调研报告

> 调研对照对象：*Slay the Spire 1* 经典联机 Mod（**Together in Spire**、**Spire with Friends**）与 *Slay the Spire 2* 官方 4 人合作模式，结合 *Die in the Dungeon*（DITD）原生棋盘骰子机制及已验证的 IL2CPP 接口，评估每项联机体验特性的玩法价值、工程成本与建议排期。

---

## 1. 横向对标：塔 1 联机 Mod vs 塔 2 官方联机

| 维度 | Together in Spire（塔 1 同步联机 Mod） | Spire with Friends（塔 1 异步/竞速 Mod） | Slay the Spire 2（官方 4 人联机） | 对 DITD Co-op 的启发 |
| :--- | :--- | :--- | :--- | :--- |
| **战斗模式** | 同屏同步回合，共享敌人与共享血量缩放，最多 10 人 | 各自独立战斗（异步/竞速），不共享同一战场 | 全员同时出牌进入共享结算队列，全部点 End Turn 后敌方行动 | 我们已实现的 Split-Board + 共享权威 `EnemyLedger` + `SelectReady`/`EndTurn` 屏障与塔 2/TiS 主流一致 |
| **敌人缩放与受击** | 敌人 HP/格挡按人数缩放；支援/减益流派价值剧增 | 无共享战斗缩放 | 2P ~2.5x、3P ~3.5x、4P ~4.5x；普通怪/精英默认**攻击全体玩家**，部分 Boss 有定向意图 | 我们当前 `N*n+1`（2P 约 2.1x）+ 全体存活玩家按可调顺序受击，后续可按手感开放倍数配置（如 2x / 2.5x） |
| **死亡与复活** | 共享团队生命池，阵亡过多扣全队最大生命 | 独立失败或竞速计分 | 只要有队友存活，战后自动复活继续攀塔 | 我们已落地：单人倒地观战（仅全灭才 GameOver）+ 战后免费 1 HP 复活 + 1:1 自主无损匀血 |
| **战场视觉与站位** | 玩家角色同屏站位，角落展示队友 HP/能量/手牌数，可点开查队友牌组/遗物/药水 | 仅进度条/排行榜与聊天提示 | 左侧玩家角色**错落并排站位**面对右侧敌人；左上角极简头像+血条+能量/牌数角标 | **高优先级视觉升级**：克隆原生 `VisualPlayer` 并排站位 + 左上角紧凑队友条 + 点击只读查看队友棋盘/骰库/遗物 |
| **地图协作** | 共享地图同步推进 | 各自选路或 Boss 后投票 | 共享地图路线投票 + **多人彩色画笔地图涂鸦**（画路线、圈商店/精英、纯整活画画） | **低成本高乐趣**：在 `Map.tilesParentTransform` 叠加归一化坐标同步折线画板 + 节点投票标记 |
| **非战斗房间协作** | 新增 **Courier（快递点）**，花金币给队友寄卡牌/遗物/药水 | 共享商店、快递邮寄、自定义联机遗物 | 营火新增 **Mend（帮队友回血）** + 角色围坐展示各人选择气泡与绿勾；宝箱产出 `N` 件遗物同选，冲突时**猜拳**决胜 | 节点选择气泡+绿勾、营火 Mend、可选宝箱共选冲突猜拳，均非常适合在 Phase 3/4 分层落地 |
| **战斗内队友互动** | 可配置友军目标开关（给队友加 Buff/治疗，甚至趣味友伤） | 无战斗内实时互动 | 跨玩家投掷药水 + 联机专属协同卡牌 + 共享易伤/虚弱/毒层数 | DITD 独门王牌：**跨棋盘互塞临时骰子（接收方最高优先级）** + 跨玩家药水支援 |

---

## 2. DITD 源码接口可行性实证（基于 `.local/game` IL2CPP 反编译）

以下均已核实原生接口存在，无需引入外部 3D/2D 美术资产：

1. **战斗玩家并排站位替身（塔 2 图 1 同款）—— 可行性：高**
   - 原生接口：
     - `GameData.GetPlayerData(Player.CharacterName)` 获取任意已选角色的 `PlayerSkinData`；
     - `VisualPlayer.LoadSkin(PlayerSkinData)` 直接加载该角色原生骨骼/精灵动画；
     - `VisualEntity` 暴露完整动画状态与哈希：`AnimStateIdle` / `AnimParamAttackHash` / `AnimParamDamage` / `DeathHash`；
     - `EntityCanvas` 拥有原生血条/护盾/状态图标容器。
   - 推荐实现方式：
     - **只克隆轻量视觉替身，绝不复制第二套 `Player` 逻辑组件**（确保原版单 `BattleInfo.player` 逻辑 100% 稳定）；
     - 左侧按 `AttackOrder`（`[P1 -> P2 -> ...]`）水平错落排列：前排防御者靠右面向怪物，后排队友略靠左后；
     - 当 `EnemyPhaseTurnGrant` 轮到某位玩家挨打时，在其角色头顶/脚下显示高亮受击指示箭头；队友出击/受击/倒地时同步触发替身对应动画，倒地时压暗/播放倒地态。

2. **左上角极简队友 HUD + 点击查看队友详情（塔 2 图 1 + TiS）—— 可行性：高**
   - 现有 `TeammateStatusMessage` 已定时同步 HP/MaxHP/Block/Energy/HandCount/BoardCount/IsDowned/IsReady；
   - 扩展一个轻量低频快照 `TeammateLoadoutSnapshot`（仅在变更或点击查看时拉取）：同步手牌骰子类型与点数、棋盘当前摆法、遗物列表与药水列表；
   - 左上角保持塔 2 同款克制排版（头像/角色色标 + 血条 + 护盾 + 能量/手牌数 + Ready 绿勾），点击任意队友才展开只读详情卡，不遮挡棋盘。

3. **共享地图涂鸦画板 + 路线投票（塔 2 图 2 同款）—— 可行性：极高，性价比之王**
   - 原生接口：`Map.canvas`、`Map.tilesParentTransform`、`Map.allVisualTiles`、`Map.selectedTileOnPathSelectionEvent`、`Map.MapUIDisplayEvent`。
   - 实现方案：
     - 地图界面按住右键（或切换左下角画笔按钮）绘制涂鸦，采样折线点转为 `tilesParentTransform` 局部坐标后经 `MapDrawStroke(playerId, strokeId, colorIndex, points)` 广播；
     - 附带橡皮/一键清空按钮，画作随地图拖动同步移动；
     - 点击未锁定路线地块时，先广播 `MapTileVote(playerId, coord)` 在地块旁贴上玩家色标，全员一致或 Host 确认后触发真实移动（`Map.ClickOnMapTile`）。

4. **营火/事件/奖励节点状态气泡 + 营火 Mend（塔 2 图 3 同款）—— 可行性：高**
   - 玩家处于 Rest / Shop / Event / Reward / Loot 时，广播 `RoomPresenceStatus(playerId, roomType, currentActionLabel, isFinished)`；
   - 画面顶部/角色旁显示队友当前行为气泡与绿色对勾（例如 `P2: Smithing...` -> `[OK] Ready to leave`），进入 `NodeExitBarrier` 时一眼明确在等谁；
   - Rest 节点在联机菜单提供 **Mend（治疗队友）** 选项：消耗本端本次 Rest 机会，通过已验证的 `SetPlayerHealth`（同步写 `RunInfo.CurrentRun.PlayerEntity`）为指定队友恢复对应比例生命。

5. **跨棋盘互塞骰子 + 跨玩家药水（DITD 独家王牌）—— 可行性：高**
   - 已核实 `BattleBoard.PlaceDiceOnSlot(..., PlaceDiceContext.System, ...)` 与 `BattleBoard.DestroyDiceFromBoard` 原生存在；
   - 接收方拥有最高优先级：点击或用自己骰子覆盖队友塞来的临时骰子时，立即本地销毁并发送 `GiftDiceReject`，发送方当场退回手牌骰子与能量（若已点 Ready 自动取消 Ready 防误结算）；
   - 留到结算的临时骰子原生参与棋盘 Boost / Mirror / Terrain / Combo 联动，回合结束直接销毁不污染接收方牌库。

6. **宝箱多人共选遗物 + 冲突猜拳（塔 2 图 4 同款）—— 可行性：中高（建议放 Phase 4 可选趣味开关）**
   - 宝箱节点由 Host 基于共享种子生成 `N` 件遗物列表广播，所有玩家同步看到队友指向哪件遗物；
   - 若指向不同，各自获得所选遗物；若指向同一件，弹出 3 秒快节奏猜拳面板（Rock / Paper / Scissors），胜者得首选、败者从剩余池获取（超时随机防卡死）。

---

## 3. 建议优先级与阶段融合路线

为避免功能膨胀拖慢核心可玩版本，建议按「核心闭环 -> 高乐趣联机体验 -> 锦上添花」分层合入：

| 优先级 | 特性 | 成本 | 乐趣/体感提升 | 建议落地阶段 |
| :--- | :--- | :--- | :--- | :--- |
| **P0** | 跨棋盘互塞骰子（Receiver 最高优先级）+ 跨玩家药水 | 中 | 极高（DITD 独有核心协作） | **Phase 2.5** |
| **P0** | 完整跑图闭环（共享地图推进 + 节点离场屏障 + 4 角色大厅） | 中 | 必选（LAN MVP） | **Phase 3** |
| **P1** | 战斗玩家并排站位替身（原生 `VisualPlayer` 皮肤与动画）+ 左上角紧凑队友 HUD | 中 | 极高（联机第一眼观感质变） | **Phase 3** |
| **P1** | 共享地图涂鸦画板 + 路线投票 + 房间选择气泡/对勾 | 低 | 极高（塔 2 最出圈社交功能） | **Phase 3** |
| **P1** | 营火 **Mend**（帮队友回血）+ 点击查看队友骰库/棋盘/遗物 | 低~中 | 高（策略深度大幅增强） | **Phase 3 / 4** |
| **P2** | Steam P2P 好友邀请 + 战中断线重连 | 中 | 发布必选 | **Phase 4** |
| **P2** | 宝箱遗物共选 + 冲突猜拳 / 快递点（寄骰子/药水）/ 可配置怪物血量倍率（2x / 2.5x） | 中 | 中~高（长线可玩性） | **Phase 4 / 5** |
| **P2** | 动态怪物 AI 选目标与实时意图更新（`DynamicAiTargetPolicy`） | 中 | 高（和怪博弈） | **Phase 5** |

---

## 4. 对自动化测试与 `computer-use` 的结合建议

- **纯逻辑与协议层（继续由 `DitdCoop.Tests` 保障）**：无窗口、秒级执行，覆盖所有状态机、防卡死、边界与并发竞态。
- **内部同步链路回归（继续由 `ProbeMod` E2E 保障）**：快速验证 Patch 挂载、账本、StateHash、存档隔离。
- **真实玩家 UI / 交互验收（后续接入你的 `computer-use` 无头 X11）**：
  - 重点补齐目前测不到的 4 类场景：
    1. 真实鼠标拖拽骰子、互塞骰子覆盖/退回、点击药水给队友；
    2. 战场并排站位替身与左上角 HUD 的真实截图视觉核查（检查是否遮挡怪物/棋盘/按钮）；
    3. 共享地图涂鸦绘制、路线点击投票、营火/商店/奖励界面真实点击完整跑完一层 Area；
    4. 无头 X11 彻底隔离宿主 Wayland 桌面，后台跑真机回归不抢焦点。
