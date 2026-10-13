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
