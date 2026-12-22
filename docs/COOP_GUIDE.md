# Die in the Dungeon 双人合作联机指南（v0.4.0）

本项目是面向正版《Die in the Dungeon》的非官方、非商业开源 Mod（MIT License），
通过 MelonLoader 在游戏运行时加载，不包含任何游戏本体文件或资源。

## 1. 安装

1. 通过 Steam 安装正版《Die in the Dungeon》（Windows x64，游戏版本 `120.0f2`）。
2. 安装 MelonLoader `v0.7.4`（x64）到游戏目录；确保游戏目录存在 `winhttp.dll` 与 `MelonLoader/`。
3. 解压 `ditd-coop-v0.4.0.zip` 到游戏目录并合并覆盖：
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

- **左上角队伍栏**：常驻显示每位玩家的角色徽标、名字、状态徽标（`READY`/`DOWNED`/`WAIT:Shop`/`REJOIN`）、图形血条与格挡/能量/手牌/棋盘数以及前后排 `[1st]`/`[2nd]`。
- **战场并排替身与血条**：队友以纯视觉替身并排站在本地玩家左侧，脚下显示血条、格挡、`[1st]`/`[2nd]` 与 `[Swap]` 换位按钮；点击 `[Swap]` 可请求双端同步交换受击顺序与站位（前排先挨打，后排靠左后方错开）。
- **直觉互塞骰子**：`SelectDice` 阶段选中己方手牌骰子后，队友替身会出现青金脉冲热区，左上角队友卡也会显示 `[Click -> Gift Dice]`；点击替身或队友卡即可把该骰子送进队友棋盘，成功后会清除本端选中态并显示浮动提示。
- **直觉跨玩家药水支援**：`SelectDice` 阶段持有可支援队友的药水时，队友血条下方会出现 `[Potion: +6 Blk]` 等快捷按钮；也可在原版药水栏按住 `Shift` 点击药水快捷支援（双人房默认投喂唯一队友）。
- **战后匀血**：战斗胜利后，队友血条下方会出现 `[+1]` `[+3]` `[Even]` 按钮，按 1:1 无损比例匀血且强制保留自身至少 1 HP；也可在 F9 面板使用传统匀血回退按钮。
- **顶部状态提示条**：无需打开 F9，顶部居中会显示等待 Ready、节点离场等待、等待 Host 选路与队友断线等待重连等提示。
- **HUD 字体**：默认使用游戏内高清字体（拉丁字符 `LiberationSans SDF` + 中文 fallback `NotoSansSC-Bold LW`），小字号清晰且支持中文；可在 F9 面板点击 `HUD Font` 在 HD 与 Pixel（`4x3-pixel SDF`）之间切换，设置持久化保存。

## 4. 战斗断线重连

- Host 在局内保留权威敌人账本、会话 Token、Lobby 槽位、受击顺序与节点屏障状态，不会因 Client 掉线炸局。
- Client 异常退出后重新启动游戏，`F9` 面板重新选择同一大厅加入（或接受同一 Steam 邀请）；Host 会自动识别为局内重连并下发 `RunRejoinSnapshot`。
- Client 优先从隔离存档 `SaveData_COOP_slot{n}.bytes` 恢复卡组、圣物、药水与地图进度；存档缺失或种子不匹配时会以相同种子重新开局并追赶当前战斗。
- 进入战斗后客户端会对齐所有敌人当前 HP/格挡/Modifier、已死亡敌人、倒地/Ready 状态、受击顺序与最后已知血量，随后回报 `RejoinComplete` 并继续同步结算。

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
  - `[Back to Lobby]`：结束当前结算并真正切回标题大厅场景；
  - 传统赠骰/药水/匀血回退按钮。
- 若出现严重状态不一致，建议双方回到标题后重新建房；联机存档隔离会保持到游戏进程退出。
