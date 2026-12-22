# DITD Co-op LAN MVP 使用指南（v0.3.0）

本指南说明如何把 `ditd-coop-lan-mvp-v0.3.0` 安装到正版《Die in the Dungeon》上，并通过局域网、ZeroTier 或 Tailscale 进行双人合作。

> 本项目为非官方社区 Mod（MIT License），与原开发商 ATICO 及发行商无关联，不包含任何游戏本体文件、游戏资源或绕过 DRM 的代码。请先购买并安装正版游戏。

## 1. 前置条件

- Windows x64 正版《Die in the Dungeon》`120.0f2`（游戏内显示 `5.2.0 (120.0f2)`）。
- [MelonLoader v0.7.4](https://melonwiki.xyz/) 已安装到游戏目录，且 .NET 6 Desktop Runtime 可用。
- 联机双方使用相同游戏版本与相同 Mod 版本（协议 `0.3.0`）。

## 2. 安装步骤

1. 关闭游戏与 MelonLoader 控制台。
2. 将发布包内容复制到游戏根目录（覆盖同名目录即可）：
   - `Mods/DitdFramework.dll`
   - `Mods/DitdCoop.GameAdapter.dll`
   - `UserLibs/DitdCoop.Protocol.dll`
   - `UserLibs/DitdCoop.Core.dll`
   - `UserLibs/DitdCoop.Transport.Lan.dll`
3. 启动游戏一次，确认 MelonLoader 日志出现 `DITD Framework initialized`、`DITD Co-op initialized: protocol=0.3.0` 与 `patches installed: succeeded=41 failed=0`。
4. 进入标题画面后按 `F9` 或点击右上角 `[Co-op F9]` 打开联机面板。

## 3. 联机面板与热键

- 默认热键：`F9` 切换联机面板；`F8` 保留给游戏原生 Send Feedback 功能，不会与联机面板冲突。
- 右上角常驻状态栏显示房主/客户端、Seed、区域与等待提示，并内置 `[Co-op F9]` / `[Hide F9]` 可点击按钮。
- 自定义热键（二选一）：
  - 在 MelonLoader 用户配置中修改 Category `DitdCoop`、Entry `OverlayToggleKey` 的值为目标按键（例如 `F10`），重启游戏；
  - 或设置环境变量 `DITD_COOP_TOGGLE_KEY=F10` 后启动游戏。非法按键值会回退为 `F9` 并在日志中给出警告。
- 面板内可设置监听/加入端口，默认 TCP `17900`；房主点击 `Host`，另一方输入房主地址后点击 `Join`。
- 建房后双方在 Lobby 区选择角色（`Cinder` / `Lisver` / `Nera` / `Mango`），房主可切换难度（`D0`~`D3`），点击 `Ready` 后由房主点击 `Start Run` 开始。

## 4. 局域网 / ZeroTier / Tailscale 联机

1. 房主在游戏内打开联机面板，确认端口为 `17900`，点击 `Host`。
2. 同一局域网内：加入方在面板填写房主局域网 IP 与本机空闲端口，点击 `Join`（格式为“房主地址:端口”，端口与房主监听端口一致）。
3. 跨网络：
   - **ZeroTier**：双方加入同一虚拟局域网后，把房主虚拟网卡 IP 当作局域网 IP 使用；
   - **Tailscale**：双方登录同一 tailnet 后，把房主机名或 Tailscale 分配的虚拟地址填给加入方。
4. 若系统防火墙拦截，请允许游戏进程在所选 TCP 端口（默认 `17900`）上的入站/出站连接。
5. 双方日志出现 `client joined` / `remote connected` 后，按 Lobby 流程准备开局。

## 5. 合作机制说明

- **全 4 角色混搭**：每名玩家拥有独立原生棋盘、手牌、能量、圣物与药水，支持任意角色组合。
- **敌人血量缩放**：所有参战敌人（含精英、Boss 与中途召唤物）最大/初始生命按 `N * n + 1` 缩放，双人即 `2n + 1`。
- **回合流**：双方在 `SelectDice` 并行摆骰，点击结束回合进入 Ready 屏障；全员 Ready 后统一结算，回合末由房主权威快照对齐。
- **受击顺序**：敌人默认攻击所有存活玩家，可通过 `[Swap Order]` 调整先后顺序；前排反伤/击杀可即时影响后排结算。
- **倒地与复活**：单人 HP 归零进入观战，不立即失败；全员倒地才 Game Over。战斗胜利后倒地者免费获得 1 HP 复活。
- **战后匀血**：奖励/离场界面提供 `[+1 HP]` / `[+3 HP]` / `[Even]` 按钮，按 1:1 无损比例匀血，并强制保留自身至少 1 HP。
- **互塞骰子**：`SelectDice` 阶段可把己方骰子支援到队友棋盘空槽（不扣队友能量，完整触发棋盘连锁）；接收方可随时踢除或顶掉，发送方自动退回手牌与能量。
- **跨玩家药水**：对己方增益/治疗/格挡/回能药水可切换为对队友使用，并带确认回执。
- **地图领队与离场屏障**：地图仅房主领队选路并广播坐标；客户端本地选路被拦截并提示等待。商店、事件、宝箱、休息、强化、弃牌、锻造、精英战、Boss 战与区域切换均设离场屏障，双方完成后一起推进。
- **区域与结算**：击败区域 Boss 后双方同步进入下一区域；通关/团灭由房主广播结算摘要，可返回 Lobby 开启下一局。

## 6. 存档隔离与合规声明

- 联机开始后自动启用粘性存档隔离，写入重定向到 `SaveData_COOP_slot{n}.bytes`，不会修改原版 `SaveData_RELEASE.bytes`。
- 联机期间自动启用全解锁展示并拦截成就、Steam 统计与排行榜上传，避免污染原版进度与官方榜单。
- 粘性隔离需重启游戏后彻底解除；面板会提示当前仍处于隔离会话。

## 7. 常见故障恢复

- **界面卡在“等待对方完成某节点”**：
  1. 确认双方网络仍连接；
  2. 在面板点击 `[Force Resync]` 请求对端补发大厅/地图/最近屏障状态；
  3. 若对端已掉线或收尾动画卡住，由任一方点击 `[Force Unlock]` 强制释放本地节点屏障并重放收尾，避免单人卡死。
- **找不到对方房间**：确认双方虚拟局域网互通、端口一致且防火墙放行；跨网优先使用 ZeroTier/Tailscale。
- **版本被拒连**：确认双方 `Mods`/`UserLibs` 中 DLL 均来自同一发布包（协议 `0.3.0`）。
- **热键无效**：检查是否与其他 Mod 冲突；可改用 `DITD_COOP_TOGGLE_KEY` 或 MelonPreferences 的 `DitdCoop/OverlayToggleKey`。
- **需要完整恢复单人原版**：退出游戏后移除 `Mods/DitdCoop.GameAdapter.dll`、`Mods/DitdFramework.dll` 与 `UserLibs/DitdCoop.*.dll`，原版存档不受影响。
