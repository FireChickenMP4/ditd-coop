# Die in the Dungeon 双人合作联机指南（v0.4.2）

本项目是面向正版《Die in the Dungeon》的非官方、非商业开源 Mod（MIT License），v0.4.2 消息格式沿用协议 0.4.0，联机双方需同为 v0.4.2（握手校验 `CoopVersion`），
通过 MelonLoader 在游戏运行时加载，不包含任何游戏本体文件或资源。

## 1. 安装

1. 通过 Steam 安装正版《Die in the Dungeon》（Windows x64，游戏版本 `120.0f2`）。
2. 安装 MelonLoader `v0.7.4`（x64）到游戏目录；确保游戏目录存在 `winhttp.dll` 与 `MelonLoader/`。
3. 解压 `ditd-coop-v0.4.2.zip` 到游戏目录并合并覆盖：
   - `Mods/DitdFramework.dll`
   - `Mods/DitdCoop.GameAdapter.dll`
   - `UserLibs/DitdCoop.Protocol.dll`
   - `UserLibs/DitdCoop.Core.dll`
   - `UserLibs/DitdCoop.Transport.Lan.dll`
   - `UserLibs/DitdCoop.Transport.Steam.dll`
4. 启动游戏，联机模式会自动启用隔离存档与成就/排行榜拦截，不会写入原版存档。

## 2. 联机传输模式

### 2.1 Steam P2P 好友大厅（推荐）

- 双方登录 Steam 并启动游戏，按 `F9` 打开联机面板，连接区选择 `Steam P2P`。
- Host 点击 `[Create Steam Lobby]`，面板会显示 `Lobby ID`，点击 `[Copy]` 可复制。
- Host 点击 `[Invite Friend]` 打开 Steam 好友邀请界面，或直接点击在线好友列表中的 `[Invite]`。
- Client 在 Steam 接受邀请后会自动加入大厅；也可以手动输入 `Lobby ID` 点击 `[Join Lobby]`。
- 若 Steam 未初始化（离线或未启动客户端），面板会提示 `Steam offline - switch to LAN mode`，此时可切换到 LAN TCP。

### 2.2 LAN / ZeroTier 回退

- 面板连接区切换到 `LAN TCP`。
- Host 填写端口（默认 `17900`）点击 `[Host]`；Client 填写 Host 的局域网或 ZeroTier IP 与端口点击 `[Join]`。
- 连接建立后双方角色、难度与 `Ready` 状态会同步到大厅；Host 点击 `[Start Run]` 开局。

## 3. 游戏内交互（类《杀戮尖塔 2》原生联机 HUD）

- **可折叠左上角队友栏**：默认收起为左上角小胶囊 `[队友 P1:20/20 >]` / `[Party P1:20/20 >]`，不遮挡玩家头顶红心；点击胶囊展开紧凑队友明细卡（仅远端队友，210x62），显示角色徽标、生命/护盾、能量 `E`、手牌/棋盘 `H/B`、前后排 `[1前]`/`[1st]` 与状态徽标（`准备`/`READY`、`倒地`/`DOWNED`、`掉线`/`OFFLINE`、`重连中`/`REJOIN`、`等待:商店`/`WAIT:Shop`），展开状态持久化到 MelonPreferences，也可在 F9 面板同步切换。
- **战场全身动画并排替身与原生血心克隆**：队友使用纯视觉全身 Animator 替身与本地玩家严格同水平线并排（面向右侧敌人、保留完整 Idle/受击/倒地动画），头顶克隆本地玩家原生 `EntityCanvas` 视觉树（大像素红心含液面 `fillAmount`、多层描边数字与原生蓝盾），与本地玩家和怪物 100% 像素级一致；脚下为 132x22 贴合地牢暖深棕名牌（`Cinder [1st] [Swap]` / `Cinder [1前] [换]`）并在右侧提供 `[棋盘]`/`[Board]` 按钮；点击 `[Swap]`/`[换]` 可请求双端同步交换受击顺序与站位（前排靠右先挨打，后排靠左）。
- **查看队友实时棋盘（只读）**：战斗中点击队友名牌右侧 `[棋盘]`/`[Board]` 或按 `Tab` 打开原生质感只读覆盖层，复用本地 `BattleBoard.boardImage`、`BoardSlot` 原生贴图与克隆 `VisualDice` 实时展示队友棋盘各格骰子与下方手牌，顶部显示只读标题/能量与 `[返回]` 按钮；`Esc`/`Tab` 或返回按钮关闭，绝不修改本地棋盘真实状态。选骰状态下可直接点击覆盖层中的空位把骰子精准赠送到队友该格位。
- **直觉互塞骰子与受赠手感**：`SelectDice` 阶段选中己方手牌骰子后，队友全身外围会出现青金脉冲提示框与 `[点击赠骰]`/`[Click: Gift]` 小标；点击替身热区或展开后的队友卡即可把该骰子送进队友棋盘，成功后会清除本端选中态并显示浮动提示。受赠骰子在接收方棋盘内可像自己骰子一样自由拖动换格且不扣能量；移到棋盘外会自动拦截并退还赠出方手牌与能量；若留在棋盘上打出，下一回合会从接收方全部牌堆清除并归还赠出方弃牌堆，整局 `CurrentRunDeck` 始终保留。
- **直觉跨玩家药水支援**：`SelectDice` 阶段持有可支援队友的药水时，队友脚下名牌下方会出现 `[Potion: +6 护盾]` 等快捷按钮；也可在原版药水栏按住 `Shift` 点击药水快捷支援（双人房默认投喂唯一队友）。
- **战后分血**：战斗胜利后，队友脚下名牌下方会出现 `[+1]` `[+3]` `[均分]`/`[Even]` 按钮，按 1:1 无损比例分血且强制保留自身至少 1 HP；也可在 F9 面板使用传统分血回退按钮。
- **顶部状态提示条与 Toast**：无需打开 F9，`D1` 徽章下方、`FINISH` 上方安全空隙会显示等待 Ready、节点离场等待、等待 Host 选路、队友断线等待重连与换位/赠骰/分血 Toast，不与 `D1` 徽章重叠。
- **自动跟随游戏语言（中/英双语）**：原生 HUD 默认 `Auto` 模式，实时读取游戏 `Localization.CurrentLanguage`（兜底 `LocalizationManager.CurrentLanguageCode`），简体中文自动切换整套 HUD 中文文案与节点名，其他语言使用英文；F9 面板可切换 `HUD Lang: Auto (中文) / Auto (EN) / 中文 / EN` 并持久化。
- **HUD 字体**：默认使用游戏内高清字体（拉丁字符 `LiberationSans SDF` + 中文 fallback `NotoSansSC-Bold LW`），小字号清晰且支持中文；可在 F9 面板点击 `HUD Font` 在 HD 与 Pixel（`4x3-pixel SDF`）之间切换，设置持久化保存。

## 4. 战斗断线重连

- Host 在局内保留权威敌人账本、会话 Token、Lobby 槽位、受击顺序与节点屏障状态，不会因 Client 掉线炸局。
- Client 异常退出后重新启动游戏，`F9` 面板重新选择同一大厅加入（或接受同一 Steam 邀请）；Host 会自动识别为局内重连并下发 `RunRejoinSnapshot`。
- Client 优先从隔离存档 `SaveData_COOP_slot{n}.bytes` 恢复卡组、圣物、药水与地图进度；存档缺失或种子不匹配时会以相同种子重新开局并追赶当前战斗。
- 进入战斗后客户端会对齐所有敌人当前 HP/格挡/Modifier、已死亡敌人、倒地/Ready 状态、受击顺序与最后已知血量，并同步刷新右上角原生 `TURN` 文本，随后回报 `RejoinComplete` 并继续同步结算。

## 5. Vanilla / Co-op 一键切换脚本

发布包 `scripts/` 目录提供 Linux/Steam Deck 与 Windows 两个无损切换脚本：

```bash
# Linux / Proton / Steam Deck
bash scripts/ditd-switch-mode.sh status
bash scripts/ditd-switch-mode.sh vanilla
bash scripts/ditd-switch-mode.sh coop
bash scripts/ditd-switch-mode.sh --game-dir "/path/to/Die in the Dungeon" status
```

```powershell
# Windows PowerShell
pwsh -File scripts/ditd-switch-mode.ps1 status
pwsh -File scripts/ditd-switch-mode.ps1 vanilla
pwsh -File scripts/ditd-switch-mode.ps1 coop
pwsh -File scripts/ditd-switch-mode.ps1 -GameDir "C:\...\Die in the Dungeon" status
```

脚本通过游戏目录下的隔离停用目录 `.ditd-coop-disabled/` 无损移入/移出 `winhttp.dll`（优先停用，Vanilla 模式零 MelonLoader 加载与性能开销）；若不存在 `winhttp.dll` 则切换 `Mods/Ditd*.dll`。重复切换幂等，且绝不会触碰任何 `SaveData*.bytes` 存档文件。未提供游戏目录时会按常见 Steam 安装路径探测，探测失败会明确退出而非猜测路径。

## 6. 合规与存档隔离声明

- 联机态自动将存档重定向到 `SaveData_COOP_slot{n}.bytes`，并通过 Harmony Prefix 拦截 `AchievementTracker`、`SteamLeaderboard` 与 `SteamStats` 写入，确保原版存档与官方榜单零污染。
- 联机态仅使用 `SteamMatchmaking`、`SteamNetworkingMessages`、`SteamFriends` 与 `SteamUser` 实现大厅、邀请与点对点传输，不绕过任何正版校验，也不修改原版成就/排行榜逻辑。
- 本项目采用 MIT License，与 ATICO 及发行商无任何关联；请支持正版。

## 7. 故障恢复

- `F9` 展开面板保留故障兜底：
  - `[Force Resync]`：请求 Host 重发权威敌人快照与当前回合屏障；
  - `[Force Unlock]`：卡在节点离开/回合拦截时释放本地屏障并重放原生收尾；
  - `[Dump Snapshot]` / `[导出日志快照]`：立即把当前会话/队友/棋盘/牌堆/赠骰与最近事件写入 `UserData/DitdCoop_Diagnostics.jsonl`（滚动保留最近 3 份，单文件上限 5MB），同时支持 DevBridge `coop_dump_diag`；
  - `[Back to Lobby]`：结束当前结算并真正切回标题大厅场景；
  - 传统赠骰/药水/分血回退按钮。
- 若出现严重状态不一致，建议双方回到标题后重新建房；联机存档隔离会保持到游戏进程退出。
