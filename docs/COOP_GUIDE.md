# Die in the Dungeon 双人合作联机指南（v0.5.0）

本项目是面向正版《Die in the Dungeon》的非官方、非商业开源 Mod（MIT License）。v0.5.0 消息格式沿用协议 `0.4.0`（框架 `DitdFramework` 版本 `0.2.0`），联机双方需同为 v0.5.0（握手校验 `CoopVersion`），通过 MelonLoader 在游戏运行时加载，不包含任何游戏本体文件或资源。

## 1. 安装

1. 通过 Steam 安装正版《Die in the Dungeon》（Windows x64，游戏版本 `120.0f2`）。
2. 安装 MelonLoader `v0.7.4`（x64）到游戏目录；确保游戏目录存在 `winhttp.dll` 与 `MelonLoader/`，并已安装 .NET 6 Desktop Runtime。
3. 解压 `ditd-coop-v0.5.0.zip` 到游戏目录并合并覆盖：
   - `Mods/DitdFramework.dll`
   - `Mods/DitdCoop.GameAdapter.dll`
   - `UserLibs/DitdCoop.Protocol.dll`
   - `UserLibs/DitdCoop.Core.dll`
   - `UserLibs/DitdCoop.Transport.Lan.dll`
   - `UserLibs/DitdCoop.Transport.Steam.dll`
4. 启动游戏，联机模式会自动启用隔离存档与合规拦截，不会写入原版存档。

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

## 3. 游戏内交互（原生风格联机 HUD）

- **可折叠左上角队友栏**：默认收起为左上角小胶囊 `[队友 P1:20/20 >]` / `[Party P1:20/20 >]`，点击展开紧凑队友明细卡（仅远端队友），显示角色徽标、生命/护盾、能量 `E`、手牌/棋盘 `H/B`、前后排与状态徽标；展开状态持久化到 MelonPreferences，也可在 F9 面板切换。
- **战场全身动画替身与原生血心克隆**：队友使用纯视觉全身 Animator 替身与本地玩家并排站位，头顶克隆原生 `EntityCanvas` 视觉树（像素红心、液面数字与蓝盾），脚下暖深棕金边名牌提供 `[换]`/`[Swap]` 与 `[棋盘]`/`[Board]` 按钮；可双端同步交换受击顺序与站位。
- **查看队友实时棋盘（只读）**：战斗中点击 `[棋盘]`/`[Board]` 或按 `Tab` 打开原位只读覆盖层，复用本地原生棋盘底图、格位与克隆骰子展示队友棋盘及手牌；`Esc`/`Tab`/`[返回]` 关闭，绝不修改本地棋盘真实状态。
- **点击 + 拖放双支持赠骰**：`SelectDice` 阶段选中己方手牌骰子后，队友全身外围会出现青金脉冲提示框；既可以先点击手牌再点击队友替身/队友卡/查看器空位，也可以**按住手牌骰子直接拖到队友全身热区或查看器空位后松开左键**完成赠骰。两条通道共享去重门，同一次点击/松手不会重复送出两颗骰子。受赠骰子在接收方棋盘内可自由拖动换格且不扣能量；移出棋盘自动拦截并退还赠出方手牌与能量；若留在棋盘上打出，下一回合会从接收方全部牌堆清除并归还赠出方弃牌堆。
- **直觉跨玩家药水支援**：`SelectDice` 阶段持有可支援队友的药水时，队友脚下名牌下方会出现快捷按钮；也可在原版药水栏按住 `Shift` 点击药水快捷支援。
- **战后分血**：战斗胜利后，队友脚下名牌下方会出现 `[+1]` `[+3]` `[均分]`/`[Even]` 按钮，按 1:1 无损比例分血且强制保留自身至少 1 HP。
- **顶部状态提示条与 Toast**：`D1` 徽章下方、`FINISH` 上方安全区显示等待 Ready、节点离场等待、断线重连、换位/赠骰/分血 Toast。
- **自动跟随游戏语言（中/英双语）与 HUD 字体**：HUD 默认 `Auto` 跟随游戏语言，可切换中文/英文并持久化；字体支持 HD（拉丁 `LiberationSans SDF` + 中文 fallback `NotoSansSC-Bold LW`，运行时自检 `missing_cjk_count == 0`）与像素字体切换。

## 4. 存档继承、无水印体验与合规开关

- **首次进入联机只读继承原版存档**：首次启动联机且隔离档 `SaveData_COOP_slot{n}.bytes` 不存在时，自动只读拷贝同目录原版存档（`SaveData_RELEASE.bytes` / `SaveData_RELEASE_slot{n}.bytes`）作为隔离初始档，先写 `.seed.tmp` 再原子移动；原版存档全程只读，SHA-256 零变动。后续联机进度写入隔离档。
- **默认无水印**：`Unlock All (Debug)` 默认关闭，不再开启 `Unlockables.ForceMode = ForceAllUnlockedAndSeen`，左上角 `Debug Unlockables Mode: ForceAllUnlockedAndSeen` 水印彻底消失；F9 面板设置区可手动切换 `Unlock All (Debug): Off / On` 并持久化。
  - 自动化测试环境可用环境变量 `DITD_COOP_FORCE_UNLOCK=1` 临时覆盖为开启。
- **联机成就与排行榜拆分**：
  - `Co-op Achievements: Blocked (Default)`（默认禁用）：隔离态下 AchievementTracker、SteamLeaderboard 与 SteamStats 写入均被拦截；
  - F9 面板可切换为 `Co-op Achievements: Allowed`（中文 `联机成就: 允许`）并持久化，开启时排行榜与统计仍保持强制拦截并提示；
  - DevBridge 命令 `coop_set_allow_achievements <on|off>` 与 `compliance_status`/`coop_compliance_status` 可查询当前状态与拦截计数。
- **粘性隔离**：隔离期间已开局后关闭联机会保持隔离直到重启游戏，避免联机内存态写回原版存档。

## 5. 战斗断线重连

- Host 在局内保留权威敌人账本、会话 Token、Lobby 槽位、受击顺序与节点屏障状态，不会因 Client 掉线炸局。
- Client 异常退出后重新启动游戏，`F9` 面板重新加入同一大厅（或接受同一 Steam 邀请）；Host 自动识别为局内重连并下发 `RunRejoinSnapshot`。
- Client 优先从隔离存档 `SaveData_COOP_slot{n}.bytes` 恢复卡组、圣物、药水与地图进度；存档缺失或种子不匹配时会以相同种子重新开局并追赶当前战斗。
- 进入战斗后客户端对齐敌人 HP/格挡/Modifier、死亡态、倒地/Ready、受击顺序与血量，并同步刷新原生 `TURN` 文本。

## 6. Vanilla / Co-op 一键切换脚本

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

脚本通过隔离停用目录 `.ditd-coop-disabled/` 无损移入/移出 `winhttp.dll`（优先停用，Vanilla 模式零 MelonLoader 加载开销）；不存在 `winhttp.dll` 时切换 `Mods/Ditd*.dll`。重复切换幂等，且绝不会触碰任何 `SaveData*.bytes` 存档文件。

## 7. 诊断与故障恢复

- `F9` 面板保留：
  - `[Dump Snapshot]` / `[导出日志快照]`：将当前会话/队友/棋盘/牌堆/赠骰与最近事件写入 `UserData/DitdCoop_Diagnostics.jsonl`（滚动保留最近 3 份，单文件上限 5MB），也支持 DevBridge `coop_dump_diag`；
  - `[Force Resync]`：请求 Host 重发权威敌人快照与当前回合屏障；
  - `[Force Unlock]`：卡在节点/回合屏障时释放本地屏障并重放原生收尾；
  - `[Back to Lobby]`：结束当前结算并切回标题大厅；
  - 设置区：`Co-op Achievements`、`Unlock All (Debug)`、`HUD Font`、`HUD Lang`、`Party Panel`。
- `coop_ui_status` 暴露 `teammate_board_*`（`face_ratio >= 0.35`、`visual_mode=native_visual_dice`）、`missing_cjk_count`、`gift_hotzones`、`teammate_board_slot_hits` 等实时诊断字段供自动化验收。
- 若出现严重状态不一致，建议双方回到标题后重新建房；联机存档隔离会保持到游戏进程退出。
