# SmokeLog（结构化 JSONL 冒烟测试观测器）

纯只读观测型诊断模组：通过只读 Harmony 后置监听器在本地写出结构化 JSONL 会话日志（`session` / `checkpoint` / `card_played` / `power_applied` / `relic_triggered` / `turn` / `error`），便于自动化冒烟测试与排错，不修改任何游戏逻辑或存档。

> **English**: Diagnostic-only observer that writes structured JSONL telemetry rows via read-only Harmony postfixes without mutating gameplay, saves, or pools.

- **Current Version**: `0.1.1`（built & verified against Slay the Spire 2 **`v0.114.0`**; `min_game_version: 0.113.0` is retained from earlier releases and **has not been runtime-verified on pre-`0.114.0` hosts (`[U]`)** — players on older game builds should upgrade to `v0.114.0` if load issues occur）
- **Steam Workshop**: [3846650357](https://steamcommunity.com/sharedfiles/filedetails/?id=3846650357)
- **Runtime Dependencies**: 无（不依赖 BaseLib）

## 环境变量配置 / Environment Variables

- `SMOKELOG_OFF=1`：完全关闭（不安装任何 Harmony 补丁，不写文件）。
- `SMOKELOG_DIR=<path>`：指定 JSONL 日志输出目录；未设置时默认输出到游戏用户数据目录的 `smokelog` 子目录（Windows 默认为 `%APPDATA%\SlayTheSpire2\smokelog\`，通过 `Godot.OS.GetUserDataDir()` 解析）。

## 安装 / Installation

- **创意工坊**：订阅 [SmokeLog](https://steamcommunity.com/sharedfiles/filedetails/?id=3846650357)。
- **手动安装**：从本仓库 [Releases](https://github.com/Twelve-eight/sts2-smokelog/releases) 下载压缩包，解压至 `<Slay the Spire 2>/mods/`，得到 `mods/SmokeLog/{SmokeLog.dll,SmokeLog.json}`（**请勿**同时启用工坊版与手动本地版）。

## 从源码构建 / Building from source

前置要求：**.NET 9 SDK** 与已安装的《杀戮尖塔 2》。

```bash
dotnet build mod/SmokeLog.csproj -c Release \
  -p:Sts2Path="<path-to-Slay-the-Spire-2>" \
  -p:CopyToModsFolderOnBuild=false
```

详细设计与回归验证说明见 [DEVELOP.md](DEVELOP.md) 与 [docs/REGRESSION.md](docs/REGRESSION.md)。
