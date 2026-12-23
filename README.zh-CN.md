# DITD Co-op v0.5.0 + DitdFramework v0.2.0

[English](README.md) | [简体中文](README.zh-CN.md)

面向正版《Die in the Dungeon》(Windows x64 IL2CPP `120.0f2`) 的非官方、MIT 开源项目，单仓同时交付两部分成果：

1. **开箱即用的双人在线联机 Mod（DITD Co-op v0.5.0）**
   - Steam P2P 好友大厅邀请 + LAN TCP 回退（ZeroTier/Tailscale 可用）
   - 双端原生棋盘与手牌，Host 权威敌人账本、可调受击顺序、倒地观战/战后复活与 1:1 匀血
   - 原生 Canvas/TMP 联机 HUD、队友全身动画替身与原生头顶红心/蓝盾、只读队友棋盘查看器
   - `SelectDice` 阶段互塞骰子（点击选骰 + **按住拖动松手**双支持）、跨玩家药水支援、受赠骰棋盘内换格/移出退还/打出后归还赠出方弃牌堆
   - 战斗与 Run 断线重连、节点/回合双屏障、完整 Run 流程与 `BackToLobby` 场景复位
   - 首次进入联机自动**只读拷贝原版存档**继承进度；默认关闭全解锁 Debug 模式，**彻底消除左上角 Debug 水印**；联机成就默认禁用但可在 F9 手动开启，Steam 排行榜/统计始终强制拦截
2. **零反向依赖、可供其他 Mod 复用的通用引擎（DitdFramework v0.2.0）**
   - `SafePatchRegistry`（补丁隔离与报告）、`GameEventHub` 事件总线、`SafeGameApi`（IL2CPP 安全封装）、`MainThreadDispatcher`、`SeedOverrideService`、`ProfileAndComplianceService`（存档隔离与合规拦截）、`CommandBridgeRegistry`
   - 不依赖 `DitdCoop.Protocol`/`DitdCoop.Core`，随 Release 提供独立纯引擎包 `ditd-framework-v0.2.0.zip`
   - 开发者接入指南见 [`docs/FRAMEWORK_GUIDE.md`](docs/FRAMEWORK_GUIDE.md)

## 架构分层

```
                 ┌──────────────────────────────────────────────┐
                 │  DitdCoop.GameAdapter (MelonLoader/Harmony)  │
                 │  原生 HUD / 队友替身 / 棋盘查看器 / 拖放赠骰  │
                 └───────────┬──────────────────┬───────────────┘
                             │                  │
        ┌────────────────────▼─────┐   ┌────────▼─────────────────────┐
        │ DitdFramework v0.2.0     │   │ DitdCoop.Core / Protocol     │
        │ 零反向依赖 · 可独立打包  │   │ / Transport.Lan / Steam      │
        │ 补丁/事件/安全 API/隔离  │   │ 纯 .NET 状态机与协议(0.4.0)  │
        └──────────────────────────┘   └────────┬─────────────────────┘
                                                │ 零 Unity/IL2CPP 引用
                                       ┌────────▼──────────┐
                                       │ DitdCoop.Transport│
                                       │ .Lan / .Steam     │
                                       └───────────────────┘
```

- `src/DitdFramework/` — 可复用底层 Mod 引擎（不引用任何 `DitdCoop.*` 项目）
- `src/DitdCoop.Protocol/` — 纯 .NET 6 协议层（消息 DTO、帧编解码、版本常量；协议保持 `0.4.0`）
- `src/DitdCoop.Core/` — 纯 .NET 6 规则层（`CoopSession` 状态机、`EnemyLedger`、屏障、赠骰/药水规则、UI 去重门）
- `src/DitdCoop.Transport.Lan/` — LAN TCP 传输（长度帧 + 心跳/自动重连）
- `src/DitdCoop.Transport.Steam/` — Steamworks.NET（IL2CPP）P2P 传输与好友大厅邀请
- `src/DitdCoop.GameAdapter/` — Harmony 游戏适配、原生 Canvas/TMP 联机 HUD、队友视觉替身、棋盘查看器与断线重连协调
- `src/Probe/` — 早期自动化控制桥（DevBridge）探针 Mod
- `tests/DitdCoop.Tests/` — 零 NuGet 依赖的自定义测试运行器（L1 单测 + 内存双端仿真）
- `scripts/` — Proton 双实例启动/停止、E2E 验证、发布打包与模式切换脚本

## 快速安装

前置条件：正版《Die in the Dungeon》`120.0f2`（Windows x64）、[MelonLoader v0.7.4](https://melonwiki.xyz/)（x64，游戏目录需有 `winhttp.dll` 与 `MelonLoader/`，并安装 .NET 6 Desktop Runtime）。

### 一键安装（推荐）

- **Windows**：直接双击 [`scripts/install-ditd-coop.bat`](scripts/install-ditd-coop.bat) —— 自动定位 Steam 游戏目录、检查/安装 .NET 6 Desktop Runtime、安装 MelonLoader v0.7.4 与最新联机 Mod（同目录放离线包时优先离线安装）。
- **Linux / Steam Deck**：执行 `bash scripts/install-ditd-coop.sh` —— 自动定位 Steam 库与 Proton prefix，安装 MelonLoader、联机 Mod 与 .NET 6（同目录放离线包时优先离线安装）；随后按提示在 Steam 启动选项添加 `WINEDLLOVERRIDES="winhttp=n,b" %command%`。

### 手动安装

1. 下载 Release 中的 `ditd-coop-v0.5.0.zip` 并解压合并到游戏目录：
   - `Mods/DitdFramework.dll`、`Mods/DitdCoop.GameAdapter.dll`
   - `UserLibs/DitdCoop.Protocol.dll`、`DitdCoop.Core.dll`、`DitdCoop.Transport.Lan.dll`、`DitdCoop.Transport.Steam.dll`
   - `scripts/ditd-switch-mode.sh` / `ditd-switch-mode.ps1`（Linux/Steam Deck 与 Windows 一键切换脚本）
   - `COOP_GUIDE.md` / `docs/COOP_GUIDE.md`、`LICENSE`
2. 启动游戏，按 `F9` 打开联机面板；连接流程、拖放赠骰、存档隔离与故障恢复见 [`docs/COOP_GUIDE.md`](docs/COOP_GUIDE.md)。
3. 仅想复用 Mod 引擎的开发者可下载 `ditd-framework-v0.2.0.zip`，见 [`docs/FRAMEWORK_GUIDE.md`](docs/FRAMEWORK_GUIDE.md)。

更多文档：[`docs/COOP_GUIDE.md`](docs/COOP_GUIDE.md) · [`docs/FRAMEWORK_GUIDE.md`](docs/FRAMEWORK_GUIDE.md) · [`docs/TECHNICAL_PLAN.md`](docs/TECHNICAL_PLAN.md) · [`docs/LAN_MVP_GUIDE.md`](docs/LAN_MVP_GUIDE.md)（历史 v0.3.0 指南） · [`docs/COOP_UX_RESEARCH.md`](docs/COOP_UX_RESEARCH.md)

## 构建与测试

```bash
export DOTNET_ROOT="$PWD/.local/tools/dotnet"   # 如使用仓库本地工具链
export PATH="$DOTNET_ROOT:$PATH"

dotnet build DitdMods.sln -c Release --nologo
dotnet build DitdFramework.sln -c Release --nologo
dotnet run --project tests/DitdCoop.Tests/DitdCoop.Tests.csproj -c Release --no-build
bash scripts/check-clean-room.sh
```

本地游戏副本、Proton prefix、工具链、反编译参照与运行日志统一位于 `.local/`（已 git ignore，不入库）。

## 发布打包与 Clean-Room

完成 Release 构建后运行 `bash scripts/package-release.sh`：在 `.local/dist/` 生成两个 Clean-Room 压缩包并强制校验文件白名单：

- `ditd-coop-v0.5.0.zip`（12 文件：框架 DLL + 联机组件 + 切换脚本 + 中英文文档 + LICENSE）
- `ditd-framework-v0.2.0.zip`（4 文件：`LICENSE`、中英文 `FRAMEWORK_GUIDE`、`Mods/DitdFramework.dll`）

`bash scripts/check-clean-room.sh` 在本地与 GitHub Actions 共用，检查所有 git tracked 文件：禁止跟踪 `.dll/.exe/.bytes/.pdb/.local`、核心层零 Unity/IL2CPP/MelonLoader/Steamworks 引用、`DitdFramework` 零 `DitdCoop` 反向引用、零个人路径/密钥/内网地址。

## 合规声明

- 仓库不包含任何游戏本体二进制、资源、存档样本或反编译源码；Clean-Room 开发，仅在本机合法游戏副本上运行时加载。
- 联机态自动使用独立存档 `SaveData_COOP_slot{n}.bytes` 并首次只读继承原版进度；默认不改写原版存档、不显示全解锁 Debug 水印；联机成就默认禁用（可在 F9 手动允许），Steam 排行榜与统计始终强制拦截。
- 本项目采用 MIT License，与 ATICO 及发行商无任何关联；请支持正版。
