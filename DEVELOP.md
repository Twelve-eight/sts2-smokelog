# sts2-smokelog — 设计契约

## 目的

一个**记录型**诊断 mod：在游戏内记录烟测内容与结果，把结构化日志写到磁盘，供主会话/CI 读取判定"某个版本机制是否按预期工作"。

**非目标**：不改变任何游戏行为（no gameplay mutation）、不注册任何游戏内容（卡/遗物/药水/事件/角色）。

## 为什么需要它

`sts2-clawd` 有 A/B/C 三套机制（`clawd-b`/`clawd-c` 分支 + `main` 的 A 版），机制的正确性只能靠**实机行为**验证。现有做法是人工看屏幕 + 读游戏 stdout 日志，缺点：
- stdout 日志混在一起，难以解析
- 无法区分"我打了这张牌"和"这张牌正确结算了"
- 无法跨版本对比（A/B/C 的同一张牌 ID 不同）

SmokeLog 提供**声明式断言**：烟测脚本（或人工）在游戏内触发一个"检查点"（例如打出某张牌），mod 自动读取引擎状态，把 `checkpoint_id + 期望 + 实际 + 通过/失败` 写进 JSONL 文件。

## 架构

```
mod/SmokeLogCode/
  MainFile.cs              — [ModInitializer], Harmony 安装, 配置读取
  SmokeLog.cs              — 核心: 日志写入器 (JSONL append, 线程安全, 有界)
  Checks/                  — 各类检查点实现 (Harmony patches)
    CardPlayedCheck.cs     — 记录每张打出的牌 + 结算后的关键状态
    PowerAppliedCheck.cs   — 记录能力应用
    RelicTriggeredCheck.cs — 记录遗物触发
    TurnCheck.cs           — 回合开始/结束快照
  Api/
    SmokeApi.cs            — 公开静态 API: SmokeLog.Mark(id, data), SmokeLog.Assert(id, expected, actual)
  SmokeLog.json            — manifest
```

## 日志格式（JSONL，每行一个对象）

```json
{"ts":"2026-10-13T10:23:45.123Z","seq":42,"kind":"checkpoint","id":"clawd.full_load.triggered","pass":true,"expected":{"handCount":7},"actual":{"handCount":7},"note":"CFullWindow"}
{"ts":"...","seq":43,"kind":"card_played","card":"CLAWD-C-FULL_WINDOW","cost":1,"target":"Gremlin","combat":{"turn":3,"energy":2,"handCount":6}}
{"ts":"...","seq":44,"kind":"session","event":"combat_start","act":1,"room":"combat","character":"Clawd","deckSize":10}
```

字段约定：
- `ts` — ISO8601 UTC，毫秒精度
- `seq` — 单调递增整数，进程内唯一（判定乱序/丢失）
- `kind` — `session` | `checkpoint` | `card_played` | `power_applied` | `relic_triggered` | `turn` | `error`
- `pass` — 仅 checkpoint 有；true/false
- `note` — 自由文本（ASCII + 中文允许）

## 输出位置

`%USERPROFILE%\Documents\sts2-smokelog\<session-id>.jsonl`（Windows 下即 `C:\Users\<user>\Documents\...`）。

**注意**：用户机器 C: 空间紧张 → 默认写 `G:\omp works\.tmp\smokelog\<session-id>.jsonl`，可用环境变量 `SMOKELOG_DIR` 覆盖。默认路径写死在代码里，不读注册表/配置。

**环境变量**：
- `SMOKELOG_DIR` — 输出目录（默认 `G:\omp works\.tmp\smokelog`）
- `SMOKELOG_OFF=1` — 完全禁用（不装 patch、不写文件）

## 关键 API（供烟测脚本/其它 mod 调用）

```csharp
// 手动检查点：烟测者按下一个热键或在控制台调用时记录
SmokeLog.Mark(string id, object? data = null);
SmokeLog.Assert(string id, object? expected, object? actual, string? note = null);

// 会话
SmokeLog.SessionStart(string character, int act, string room);
```

**Harmony 自动钩子**（无需手动调用，默认开）：
实现时对设计目标做了修正（全部在 decompile 中实证，见 `docs/dev-reports/smokelog-impl.md`）：

| 事件 | 实际 patch 目标 | 为什么不是最初设想 |
|---|---|---|
| `card_played` | `CombatHistory.CardPlayFinished(ICombatState, CardPlay)` | `CardModel.OnPlayWrapper` 是 `async Task`，postfix 会在首个 await 处提前返回 |
| `power_applied` | `Creature.InvokePowerModified(PowerModel, int, bool)` | `PowerCmd.Apply<T>` 是 open generic（Harmony 不能 patch）且 async |
| `relic_triggered` | `RelicModel.Flash(IEnumerable<Creature>)` | 语义是"遗物闪了"，商店/奖励界面的预览闪烁也会触发（8/9 调用点是 UI） |
| `turn` | `PlayerCombatState.Phase` setter（进入 `PlayerTurnPhase.Play`） | 唯一精确的"玩家回合开始"信号 |
| `session`/shutdown | `NGame._ExitTree` | 退出钩子 |
- 回合边界 → 记录 `turn`

## 硬约束

1. **零 gameplay 影响**：所有 patch 是 postfix 观察者，绝不修改参数/返回值，绝不抛出（全部 try/catch 吞掉并写 `error` 行）。
2. **有界**：单会话最多 50000 行；超限后写一行 `{"kind":"error","note":"log truncated"}` 并停止写入（不刷爆磁盘）。
3. **不阻塞主线程**：文件写入用 `StreamWriter` + `AutoFlush=false` + 每 N 行 flush，或后台队列。绝不 `Task.Wait()` 在游戏线程上。
4. **线程安全**：所有写入走一个 lock。
5. **失败可诊断**：任何自身异常写 `{"kind":"error","note":"..."}` 到日志（以及游戏 stdout），绝不静默。
6. **不写 C:**（AGENTS.md §3）：默认目录是 G:，`SMOKELOG_DIR` 可覆盖。
7. **无依赖**：仅 sts2.dll + 0Harmony（不依赖 BaseLib）——这样它能观察 BaseLib 自己的行为。

## 验收

- [ ] `dotnet build` 0 错
- [ ] 部署到 `E:\sts2smokeA\mods\SmokeLog\` 后，游戏启动不崩
- [ ] 启动后 `G:\omp works\.tmp\smokelog\*.jsonl` 出现 `session` 行
- [ ] 打一场战斗后，`card_played` 行数量 == 打出的牌数
- [ ] `SMOKELOG_OFF=1` 时无文件写入、无 patch 安装
- [ ] 日志文件可被 `python -c "import json;[json.loads(l) for l in open(p)]"` 逐行解析

## 不做

- 不做游戏内 UI（无设置页、无 HUD）
- 不做断言 DSL（脚本侧用 python 读 JSONL 判定）
- 不做网络/上传（纯本地文件）
- 不碰 clawd 的任何代码（独立 mod，独立仓库）
