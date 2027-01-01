# Mcc.BotServer

一个专为 `mcc-fakeplayer-client` 设计的**超精简、单进程多假人** Minecraft 无头守护服务端，直接基于 `Umpk.Client`（0.10.0-beta）构建，彻底移除原版 MCC 2.0 的 Avalonia/Consolonia TUI、ASP.NET Core、Roslyn 编译器、Beacon 脚本、插件市场与本地化资源包。

## 核心特性
- **单进程多假人守护模式**：所有离线假人运行在同一个轻量进程内，按协议版本全局共享 `JavaGameData` 静态注册表、方块碰撞箱与实体几何数据，多开路标/挂机假人内存占用极低且秒级启动。
- **Carpet 对齐的 `use` / `attack` 动作系统**：
  - 20 TPS 精确调度，严格遵循 `fabric-carpet` `EntityPlayerActionPack.onUpdate()` 顺序（先 `USE`，`USE` 消费时跳过 `ATTACK`；`ATTACK` 成功且 `USE` 未消费时同 tick 重试 `USE`）。
  - 基于精确实体 AABB 与方块碰撞体轮廓的 `Tracer.rayTrace` 射线检测。
  - `attack continuous` 仅挖方块不打实体（对齐 Carpet）；`attack interval <ticks>` 定时攻击实体；`use continuous` 支持副手自动吃食物且满饱食度时不阻塞主手攻击。
- **GCA 对齐的背包与 `/enderchest` 容器控制**：
  - 完整玩家背包（46 槽 + 光标 + 快捷栏 + 附魔/Lore/耐久），支持左/右键、双击归集（`PickupAll`）、Shift 快移、1–9 / `F` 副手交换、`Q`/`Ctrl+Q` 丢弃、窗口外点击丢弃光标物品。
  - 支持执行 `/enderchest`（或自定义指令）打开服务端末影箱容器，并实时同步与操作全部容器槽位和关闭窗口。
- **路标与防掉线**：内置 `AutoTpAccept`（支持 Essential Commands 英文/简中/繁中点击确认与回退定时，自动过滤玩家聊天防伪造）、死亡自动重生、可选断线重连。

## 构建与发布

需要 .NET 10 SDK：

```powershell
# 运行单元测试
dotnet test Mcc.BotServer.slnx -c Release

# 发布自包含裁剪单文件 (Windows x64)
.\scripts\publish.ps1 -Runtime win-x64

# 若本机已安装 .NET 10 运行时，也可发布极小体积框架依赖版
.\scripts\publish.ps1 -Runtime win-x64 -FrameworkDependent
```

## 启动参数

```text
Mcc.BotServer [--port <port>] [--token <token>] [--version] [--help]
```

默认监听 `127.0.0.1:25590`，也可通过环境变量 `MCC_BOT_CONTROL_PORT` 与 `MCC_BOT_CONTROL_TOKEN` 配置。
