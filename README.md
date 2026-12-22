# DITD Mods

Die in the Dungeon (Windows x64 IL2CPP `120.0f2`) 的 MelonLoader mod 引擎与双人合作联机项目（非官方、MIT）。

- **架构与排期**：[`docs/TECHNICAL_PLAN.md`](docs/TECHNICAL_PLAN.md)
- **LAN MVP 安装与联机指南**：[`docs/LAN_MVP_GUIDE.md`](docs/LAN_MVP_GUIDE.md)
- **联机玩法/UX 调研**：[`docs/COOP_UX_RESEARCH.md`](docs/COOP_UX_RESEARCH.md)
- **PoC 交接（早期调研/验证记录）**：[`HANDOFF.md`](HANDOFF.md)

## 工程结构

- `src/DitdFramework/` — 轻量 mod 引擎底座：安全 Patch 注册、事件总线、SafeGameApi、存档/解锁隔离与合规拦截、DevBridge
- `src/DitdCoop.Protocol/` — 纯 .NET 协议层（消息 DTO、帧编解码、版本常量）
- `src/DitdCoop.Core/` — 纯 .NET 规则层（CoopSession 状态机、EnemyLedger、回合屏障、倒地/复活/匀血、赠骰/药水支援规则；无 Unity 依赖）
- `src/DitdCoop.Transport.Lan/` — LAN TCP 传输（长度帧 + 心跳/自动重连）
- `src/DitdCoop.GameAdapter/` — MelonLoader/Harmony 游戏适配、联机 HUD（IMGUI）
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

## LAN MVP 打包

完成 Release 构建后运行 `bash scripts/package-lan-mvp.sh`，脚本只收集本仓库原创 DLL、LICENSE 与 [`docs/LAN_MVP_GUIDE.md`](docs/LAN_MVP_GUIDE.md)，在 `.local/dist/` 生成 Clean-Room 的 `ditd-coop-lan-mvp-v0.3.0.zip`，并强制扫描文件清单阻止游戏物料或探针文件混入发布包。安装与联机步骤见 [`docs/LAN_MVP_GUIDE.md`](docs/LAN_MVP_GUIDE.md)。
