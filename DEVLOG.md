# sts2-smokelog DEVLOG

### 2026-10-13 建立 + 首次实现

- **动机**: `sts2-clawd` 有 A/B/C 三套机制（`main` = A 版、`clawd-b`、`clawd-c`），正确性只能靠实机验证。现有做法是人工看屏幕 + 读混在一起的 stdout 日志，无法区分"打了这张牌"和"这张牌正确结算了"，也无法跨版本对比。
- **设计**: `DEVELOP.md`（声明式检查点 + JSONL 落盘 + 零 gameplay 影响 + 不写 C:）。
- **实现** (worker `SL-Impl`, dsv4.1f): 13 个文件，构建 0 错 0 警告。
  - `SmokeLogCode/SmokeLog.cs` — 核心 JSONL 写入器（有界 50000 行、线程安全、异常吞掉写 error 行、session/error 立即 flush，其余每 10 行）。
  - `SmokeLogCode/MainFile.cs` — `[ModInitializer]`，每个 patch 独立 try/catch 安装，无条件写 session 行。
  - `SmokeLogCode/Checks/{CardPlayed,PowerApplied,RelicTriggered,Turn,GameExit}Check.cs` — 5 个观察者。
- **关键 API 修正（worker 在 decompile 里实证，推翻 ticket 的假设）**:
  - `CardModel.OnPlayWrapper` 是 `async Task` → postfix 会在首个 await 处提前返回，**不能**用来记录"牌已结算"。改用同步的 `CombatHistory.CardPlayFinished(ICombatState, CardPlay)`（`CardModel.cs:1961` 在 OnPlay 后调用）。
  - `PowerCmd.Apply<T>` 是 open generic（Harmony 不能 patch）+ async。改用同步 funnel `Creature.InvokePowerModified(PowerModel, int, bool)`（`Creature.cs:627`）。注意：能力层数下降也会触发（amount 为负），过滤 `amount > 0` 才是"应用"。
  - 回合钩子用 `PlayerCombatState.Phase` setter（只在进入 `PlayerTurnPhase.Play` 时）。
  - 遗物钩子用 `RelicModel.Flash(IEnumerable<Creature>)` — 语义是"该遗物闪了"，商店/奖励/选择界面的预览闪烁也会产生行。
- **构建**: `dotnet build mod/SmokeLog.csproj -c Release '/p:BaseIntermediateOutputPath=G:\tmp\smokelog-obj\' '/p:MSBuildProjectExtensionsPath=G:\tmp\smokelog-obj\'` → 0 错 0 警告，产物 `G:\omp works\.tmp\smokelog-build\bin\Release\SmokeLog.dll`。
- **构建后缺陷修复**: `FlushEveryLines=10` 会让只有一行（session）的启动日志滞留缓冲区 → 磁盘上文件为空，违反验收。改为 session/error 行立即 flush。
- **输出路径**: 默认 `G:\omp works\.tmp\smokelog\<yyyyMMdd-HHmmss>-<pid>.jsonl`；`SMOKELOG_DIR` 覆盖；`SMOKELOG_OFF=1` 完全禁用。
- **未做**: 实机启动验证（待烟测阶段）。

### 2026-10-13 实机验证 + 两轮审查 + 缺陷修复

#### 实机验证（`E:\sts2smokeA` + `E:\sts2smokeB`）

- **启动即工作**：首次启动即在 `G:\omp works\.tmp\smokelog\20261013-161055-19568.jsonl` 写入
  session 行（立即 flush 修复生效，此前会滞留缓冲区导致文件为空）。
- **四轮烟测累计数据**（A 版 3 轮 + B/C 各 1 轮）：

| 会话 | 行数 | card_played | power_applied | turn | relic_triggered | JSON 解析失败 |
|---|---|---|---|---|---|---|
| C 版（Act 1→3） | 794 | 348 | 306 | 63 | 75 | **0** |
| B 版（通关） | 945 | 463 | 351 | 85 | 44 | **0** |
| A 版第 2 轮 | 569 | 274 | 229 | 47 | 17 | **0** |
| A 版第 3 轮 | 160+ | 69 | 69 | 10 | 2 | **0** |

- **关键能力**：区分了"打出"与"结算"（`card_played` 在 OnPlay 之后触发），记录了引擎的
  真实支付（`cost`/`energy_spent`，见下方 M1 修复），并暴露了 `auto_play` 标志 —— 正是它让
  审查者发现"自动烟测 100% auto_play，3 个 `!IsAutoPlay` 效果从未被覆盖"。

#### 审查 1：SL-Review（独立 reviewer）

**6 PASS / 1 FAIL**（latent）：

- **item 4 FAIL**：`NaN`/`Infinity` 被当作裸 token 输出（`double.IsFinite` 缺失），
  经 `SmokeApi` 传入 `double`/`float` 时会产生不可解析行。已修（`197c9ef`：非有限值输出为带引号字符串）。
- 其余全部通过：5 个 patch 类全是纯 postfix、无 `__result`/`ref` 改写；单锁 + 有界 50000 行；
  session/error 立即 flush；键与值在所有路径都转义；枚举在 `GetTypeCode` 之前处理（避开底层整数陷阱）。

#### 审查 2：SL-DeepReview（更深一层）

**0 blocker / 0 major / 3 minor / 3 nit / 20 verified-safe**：

- **M1（已修 `2111d97`）**：`card_played.cost` 用 `card.EnergyCost.GetResolved()` —— 该调用会
  **二次派发**整条费用 hook 链，而牌已结算（`VoidFormPower`/`BrilliantScarf` 等按回合/牌堆状态
  门控的 hook 会给出不同答案）。改为 `cardPlay.Resources.EnergyValue`（引擎记录的真实值）+
  新增 `energy_spent`。
- **OPS-A（运维注意）**：不能要求 `mod_shutdown` 行 —— 观察到的 6 个会话中只有 3 个有（其余被强杀；
  其中 2 个只留 mod_init 行，恰好证明 session 行的立即 flush 生效）。
- **M3（语义限制）**：`relic_triggered` 的 `RelicModel.Flash` 有 8/9 个调用点是 UI 预览
  （商店/奖励/选择界面），行本身无法区分"触发"与"预览"。已在代码注释与报告中标注。

#### 环境陷阱（已记入 clawd 的 `ENGINE-CONTRACTS.md §11`）

- **测试副本启动检查**：启动 exe 后必须确认 `godot.log` 的 `Found mod manifest` 行指向副本的
  `mods/`，而非 Steam 库（首次误读，已核实 Steam mods 目录未被污染）。
- **PunchOff 事件日志暴涨**：原版 PunchOff 事件耗尽 Godot RID 后每帧刷屏，5.77GB/数分钟。
  SmokeLog 自身有 50000 行上限，不受影响。

#### 当前状态

- 仓库 `https://github.com/Twelve-eight/sts2-smokelog`，`master` = `023dc23`，0 未推送。
- 部署位置：`E:\sts2smokeA\mods\SmokeLog\` + `E:\sts2smokeB\mods\SmokeLog\`。
- 未做：无。所有 review 缺陷已修，实机验证通过。

### 2026-10-14 回归检查的严重设计缺陷修复 + 首个实机 PASS

#### 缺陷：两个检查只能 PASS，永不 FAIL

**问题**（由外部审查指出，已核实）：故障发生时检查**静默**，与"未触发"不可区分 —— 静默被当成了通过。

| 检查 | 原缺陷 | 修复 |
|---|---|---|
| `regression.delegate.chain` | 只在「armed && sawPending && 队列回 0」时断言，其余分支全部 `return`。委派入队后**永不结算**（正是它要防的故障）→ **零输出** | 补两条 FAIL 路径：`NotePendingTimeout`（队列非空超 3 个回合）、`NoteCombatEnded`（新增 `CombatEndHook` on `Hook.AfterCombatEnd`：战斗结束时队列仍有委派）。两者各产出一行 FAIL 并停止检查（`b8e335c`） |
| `regression.shell` | 只记 `screen_opened`，屏幕被丢弃时零输出 | 读精确信号：mod 在 arm offer 前把 `ChoiceAct` 写进玩家的 `SystemPromptBase` 遗物，所以「该值已覆盖当前 act 但从未观察到屏幕」= offer 被丢弃 → FAIL。用反射读（无编译依赖）。同时把 PASS 变成真正的 checkpoint 行 `regression.shell.screen_opened`（`2581b4b`） |

**另**：`regression-check.py` 现在**区分"检查静默"与"未触发"** —— 对无判定行的检查，若其事件行出现过（如 `regression.delegate` 的 `source_played`），会提示"机制已触发但无判定行"（`73f7f5b`）。

#### 其他修复

- **迁移检查对 C 版误报**：C 版无词元系统，`ClawdTokens.Max==30` 是正确的（残留代码）。现在同时读 `CVersion.Enabled` 并报 skip（`217657b`）。
- **版本标签**：每条 `clawd_state` 行现在带 `version: a|b|c|none`（从 toggle 反射读），否则同一个数值探针在三个版本下含义不同、无法解读（`217657b`）。
- **委派链信号改队列深度**：原用 `!isAutoPlay` 识别"玩家自己打的委派牌"，但 AutoSlay **每张牌**都走 auto-play 路径（实测 344/344 全是 `auto_play=true`），永不触发。改为：打出委派来源 → 队列 >0 → 回到 0（`3286185`）。

#### 首个实机 PASS

`VA1` 会话（A 版，AutoSlay）：
```
{"kind":"checkpoint","id":"regression.migration.token_cap","pass":true,"note":"ClawdTokens.Max=60 ..."}
{"kind":"checkpoint","id":"regression.shell.screen_opened","pass":true,"note":"the per-act relic screen actually reached the screen node"}
```
- `clawd_state` 行带 `version: a` ✓
- AutoSlay 日志：`Handling screen: NChooseARelicSelection` → `Selecting relic` → `Finished screen`（引擎内置 handler，无需改动）
- **委派链行仍未产出**：该局太短（26 张牌、7 回合）未打到委派牌

#### 部署

`E:\sts2smokeA\mods\SmokeLog\` + `E:\sts2smokeB\mods\SmokeLog\`（最新 DLL）。

#### 未闭合

- 委派链检查的**实机验证**（需一局打到委派牌）
- 外壳检查 FAIL 路径的实机验证（需一局真的丢弃屏幕）
