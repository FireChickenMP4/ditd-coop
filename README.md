# DITD Mods

Die in the Dungeon (Windows x64 IL2CPP `120.0f2`) 的 MelonLoader mod 引擎与双人合作联机项目（非官方、MIT）。

- **架构与排期**：[`docs/TECHNICAL_PLAN.md`](docs/TECHNICAL_PLAN.md)
- **完整安装与联机指南（v0.4.2）**：[`docs/COOP_GUIDE.md`](docs/COOP_GUIDE.md)
- **历史 LAN MVP 指南**：[`docs/LAN_MVP_GUIDE.md`](docs/LAN_MVP_GUIDE.md)
- **联机玩法/UX 调研**：[`docs/COOP_UX_RESEARCH.md`](docs/COOP_UX_RESEARCH.md)
- **PoC 交接（早期调研/验证记录）**：[`HANDOFF.md`](HANDOFF.md)

## 工程结构

- `src/DitdFramework/` — 轻量 mod 引擎底座：安全 Patch 注册、事件总线、SafeGameApi、存档/解锁隔离与合规拦截、DevBridge
- `src/DitdCoop.Protocol/` — 纯 .NET 协议层（消息 DTO、帧编解码、版本常量）
- `src/DitdCoop.Core/` — 纯 .NET 规则层（CoopSession 状态机、EnemyLedger、回合屏障、倒地/复活/匀血、赠骰/药水支援规则；无 Unity 依赖）
- `src/DitdCoop.Transport.Lan/` — LAN TCP 传输（长度帧 + 心跳/自动重连）
- `src/DitdCoop.Transport.Steam/` — Steamworks.NET（IL2CPP）P2P 传输与好友大厅邀请
- `src/DitdCoop.GameAdapter/` — MelonLoader/Harmony 游戏适配、原生 Canvas/TMP 联机 HUD、视觉替身与断线重连协调
- `src/Probe/` — 早期 PoC 探针 mod（DevBridge 控制服务）
- `tests/DitdCoop.Tests/` — 零 NuGet 依赖的自定义测试运行器（纯逻辑 + 内存双端仿真）
- `scripts/` — Proton 双实例启动/停止脚本与 E2E 验证脚本

## 构建与测试

```bash
export DOTNET_ROOT="$PWD/.local/tools/dotnet"
export PATH="$DOTNET_ROOT:$PATH"
dotnet build DitdMods.sln -c Release
dotnet run --project tests/DitdCoop.Tests/DitdCoop.Tests.csproj -c Release --no-build
```

本地游戏副本、Proton prefix、反编译产物与日志都在 `.local/`（已 git ignore，不入库）。

## 正式发布打包（v0.4.2）

完成 Release 构建后运行 `bash scripts/package-release.sh`（`scripts/package-lan-mvp.sh` 保留为兼容入口），脚本只收集本仓库原创 DLL、一键切换脚本、LICENSE 与 [`docs/COOP_GUIDE.md`](docs/COOP_GUIDE.md)，在 `.local/dist/` 生成 Clean-Room 的 `ditd-coop-v0.4.2.zip`，并强制扫描文件清单与禁止正则阻止游戏物料、反编译代码或探针文件混入发布包。安装、Steam P2P / LAN 联机、原生 HUD 交互、断线重连与 Vanilla/Co-op 一键切换见 [`docs/COOP_GUIDE.md`](docs/COOP_GUIDE.md)。

v0.4.2 消息格式保持协议 `0.4.0`，联机双方需同为 v0.4.2（握手校验 `CoopVersion`），新增克隆原生 `EntityCanvas` 头顶像素红心/蓝盾、原生质感只读队友实时棋盘与手牌查看（支持选骰点击空位精准赠骰）、受赠骰子棋盘内换格/移出自动退还/打出后归还赠出方弃牌堆、中文零缺字运行时字形自检、顶栏避让 `D1` 徽章与暖深棕金边名牌质感，以及事件驱动轻量诊断探针 `CoopDiagnosticsProbe` 与 F9 诊断快照导出；同时保留 Steam P2P 好友大厅、战斗/Run 断线重连、附着交互、`BackToLobby` 场景复位与 Linux/Windows 无损模式切换脚本。
