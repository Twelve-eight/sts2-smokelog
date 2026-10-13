# sts2-smokelog — implementation report

Worker: `SL-Impl`. Scope: `G:\omp works\Sts\sts2-smokelog\mod\` (csproj, manifest, build props, `SmokeLogCode/*.cs`).

Contract source: `G:\omp works\Sts\sts2-smokelog\DEVELOP.md`.
Precedents copied: `sts2-boottimer/mod/BootTimer.csproj` + `BootTimerCode/MainFile.cs` (mod shape, `[ModInitializer]` pattern, per-patch-type try/catch install), `sts2-clawd/mod/Directory.Build.props` (pinned build-output root).

## Confirmed

### Environment / tooling

- `G:\omp works\.tmp\mpcs-sts2\src\` is the decompiled engine used to verify every signature below.
- Game data for `CheckDependencyPaths`: `E:\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll` and `0Harmony.dll` both exist, and `Sts2PathDiscovery.props` resolves that copy (`Sts2Path` -> `E:/Slay the Spire 2`). No `local.props` is needed.
- `dotnet` SDK 9.0.317 is installed (`C:\Program Files\dotnet\sdk\9.0.317\`), so `net9.0` builds.
- NuGet packages needed by the csproj are already in the shared cache `G:\omp works\Sts\.nuget\packages\`: `godot.net.sdk/4.5.1`, `godot.sourcegenerators/4.5.1`, `godotsharp/4.5.1`, `krafs.publicizer/2.3.0`, `alchyr.sts2.modanalyzers/0.1.9`, `lib.harmony/2.4.2`.

### Files created

| File | Purpose |
| --- | --- |
| `mod/SmokeLog.csproj` | Build config (Godot.NET.Sdk 4.5.1, net9.0, no deploy target). |
| `mod/SmokeLog.json` | Manifest: id `SmokeLog`, `has_pck:false`, `has_dll:true`, `dependencies:[]`, `affects_gameplay:false`. |
| `mod/Directory.Build.props` | Pins every output/intermediate path under `G:\omp works\.tmp\smokelog-build\`. |
| `mod/NuGet.config` | Pins `globalPackagesFolder`/`repositoryPath` to `G:\omp works\Sts\.nuget\packages` so restore writes nothing to `C:`. |
| `mod/project.godot` | Build metadata; present in all 9 sibling mod projects, `config/name`/`assembly_name` = `SmokeLog`. |
| `mod/SmokeLogCode/SmokeLog.cs` | Core JSONL writer (bounded, thread-safe, exception-proof). |
| `mod/SmokeLogCode/MainFile.cs` | `[ModInitializer]` entry: init, independent patch install, session row. |
| `mod/SmokeLogCode/Checks/CardPlayedCheck.cs` | `card_played` observer. |
| `mod/SmokeLogCode/Checks/PowerAppliedCheck.cs` | `power_applied` observer. |
| `mod/SmokeLogCode/Checks/RelicTriggeredCheck.cs` | `relic_triggered` observer. |
| `mod/SmokeLogCode/Checks/TurnCheck.cs` | `turn` (player turn start) observer. |
| `mod/SmokeLogCode/Checks/GameExitCheck.cs` | Flush/close on shutdown. |
| `mod/SmokeLogCode/Api/SmokeApi.cs` | Public facade for scripts/other mods. |

Pre-existing scaffold files left untouched: `mod/Sts2PathDiscovery.props`, `mod/GlobalUsings.cs` (only its project-name comment was corrected: `BootTimer` -> `SmokeLog`).

### Verified engine signatures (quoted from the decompile)

Every patch target below was read in `G:\omp works\.tmp\mpcs-sts2\src\`, not guessed.

1. `MegaCrit.Sts2.Core.Models/CardModel.cs:1858` — **why `OnPlayWrapper` is NOT patched**:
   ```csharp
   public async Task OnPlayWrapper(PlayerChoiceContext choiceContext, Creature? target, bool isAutoPlay, ResourceInfo resources, bool skipCardPileVisuals = false)
   ```
   It is `async Task`, so a Harmony postfix runs when the compiler-generated stub returns its Task (the first suspension point), not after the card resolves.

2. `MegaCrit.Sts2.Core.Combat.History/CombatHistory.cs:43` — **the target actually patched for `card_played`**:
   ```csharp
   public void CardPlayFinished(ICombatState combatState, CardPlay cardPlay)
   ```
   Synchronous. Called from `CardModel.OnPlayWrapper` at `CardModel.cs:1961` *after* `OnPlay`, the enchantment and the affliction have all resolved, inside `if (CombatManager.Instance.IsCurrentLiveCombat(effectCombatId))`.

3. `MegaCrit.Sts2.Core.Entities.Creatures/Creature.cs:627` — **the target actually patched for `power_applied`**:
   ```csharp
   public void InvokePowerModified(PowerModel power, int change, bool silent)
   ```
   Synchronous, exactly one overload. Both `PowerCmd.Apply` overloads are `async Task` (`PowerCmd.cs:37` and `:67`), and the generic one is an open generic Harmony cannot bind. The synchronous funnel is `PowerModel.SetAmount` (`PowerModel.cs:542`) -> `Creature.InvokePowerModified(this, num, silent)` at `PowerModel.cs:551`; reached both from `PowerModel.ApplyInternal` (`:570`) and from `PowerCmd.ModifyAmount` (`PowerCmd.cs:241`).

4. `MegaCrit.Sts2.Core.Entities.Players/PlayerCombatState.cs:44` — **the target actually patched for `turn`**:
   ```csharp
   public PlayerTurnPhase Phase { get; set; }   // setter: if (value != _phase) { _phase = value; PlayerTurnPhaseChanged?.Invoke(); }
   ```
   The engine sets `Phase = PlayerTurnPhase.Play` at `CombatManager.cs:868`, i.e. after `SetupPlayerTurn` completed (energy reset, hand drawn, `Hook.AfterAutoPreTurnStart` fired). `CombatManager.SetupPlayerTurn` and `Hook.AfterPlayerTurnStart` are `async Task` and therefore unusable as postfix targets.

5. `MegaCrit.Sts2.Core.Models/RelicModel.cs:463` — **the target actually patched for `relic_triggered`**:
   ```csharp
   public void Flash(IEnumerable<Creature> targets)   // raises the Flashed event
   ```
   `public void Flash()` at `:458` is a one-line forwarder into it (`Flash(new _003C_003Ez__ReadOnlySingleElementList<Creature>(Owner.Creature))`). Only the enumerable overload is patched: patching both would double-log, and selecting a parameterless overload from an annotation is ambiguous (an empty `Type[]` is not a reliable zero-parameter filter). `nameof(RelicModel.Flash)` plus `new[] { typeof(IEnumerable<Creature>) }` selects the right overload unambiguously. `Flashed` is `public event Action<RelicModel, IEnumerable<Creature>>?` at `:424`.

6. `MegaCrit.Sts2.Core.Nodes/NGame.cs:749` — shutdown hook:
   ```csharp
   public override void _ExitTree()   // unsubscribes ModManager and disposes it
   ```
   The only synchronous teardown point; no other quit hook exists.

7. Supporting members verified (each read, not assumed): `AbstractModel.cs` `Id`/`IsMutable`/`IsCanonical`; `ModelId.cs` `Entry`/`Category`; `CardModel.cs` `Owner` (`:334`), `EnergyCost` (`:379`), `CombatState` (`:1018`), `Type` (`:289`); `CardEnergyCost.GetResolved()` (`:155`, returns `CapturedXValue` for X-cost cards else `max(0, GetWithModifiers(All))` — the documented "cost AFTER it was played" accessor); `CardPlay.cs` `Card`/`Player`/`Target`/`ResultPile`/`Resources`/`IsAutoPlay`/`PlayIndex`/`PlayCount`; `PlayerCombatState.cs` `TurnNumber`/`Hand`/`DrawPile`/`DiscardPile`/`ExhaustPile`/`Energy`; `CardPile.cs:25` `Cards`; `PowerModel.cs` `Amount`/`AmountOnTurnStart`/`Applier`; `Creature.cs:125` `CombatState`, `:150` `LogName`; `Player.cs:44` `Character`, `:114` `PlayerCombatState`; `RelicModel.cs:212` `Owner`, `:330` `Status`; `ICombatState.cs:61` `RoundNumber`; `Log.cs:53` `Log.Info(string, int skipFrames = 2)`; `ModInitializerAttribute.cs` (`[AttributeUsage(AttributeTargets.Class, Inherited = false)]`, `initializerMethod` field); `ModManager.cs:933` `CallModInitializer` (uses `GetMethod(..., Static|Public|NonPublic)`, so `public static void Initialize()` is found).
   Namespaces confirmed: `MegaCrit.Sts2.Core.Models` (CardModel, PowerModel, RelicModel, AbstractModel, ModelId), `MegaCrit.Sts2.Core.Combat` (CombatManager, ICombatState, PlayerTurnPhase), `MegaCrit.Sts2.Core.Combat.History` (CombatHistory), `MegaCrit.Sts2.Core.Entities.Cards` (CardPlay, CardPile, CardEnergyCost, CardType, ResourceInfo), `MegaCrit.Sts2.Core.Entities.Players` (Player, PlayerCombatState), `MegaCrit.Sts2.Core.Entities.Creatures` (Creature), `MegaCrit.Sts2.Core.Entities.Relics` (RelicStatus), `MegaCrit.Sts2.Core.Nodes` (NGame), `MegaCrit.Sts2.Core.Modding` (ModInitializerAttribute), `MegaCrit.Sts2.Core.Logging` (Log).

8. Harmony annotation constructors confirmed against the shipped `0Harmony.xml` (`G:\omp works\Sts\.nuget\packages\lib.harmony\2.4.2\lib\net9.0\0Harmony.xml`): `HarmonyPatch(Type, string)`, `HarmonyPatch(Type, string, Type[])`, `HarmonyPatch(Type, string, MethodType)`, and `MethodType.Setter`. The `[HarmonyArgument]` attribute also exists.

### Build config (written)

- `mod/Directory.Build.props` — the clawd shape, root renamed to `SmokeLogBuildRoot` = `G:\omp works\.tmp\smokelog-build\`; pins `BaseOutputPath`, `OutputPath`, `BaseIntermediateOutputPath`, `IntermediateOutputPath`. These must live here rather than in the csproj because `Godot.NET.Sdk/4.5.1`'s `Sdk.props` assigns `BaseOutputPath`/`OutputPath` unconditionally and very early, while `Directory.Build.props` is imported by `Microsoft.Common.props` afterwards. `GodotPath` is forced empty: the `C:/megadot/...` path the upstream templates reference does not exist here and `C:` is off limits, and a plain `dotnet build` never reads it.
- `mod/SmokeLog.csproj` — `Godot.NET.Sdk/4.5.1`, `InitialTargets="CheckDependencyPaths"`, imports `.\Sts2PathDiscovery.props`; `net9.0`, `ImplicitUsings`, `Nullable`, `Publicize`, `AllowUnsafeBlocks`, `AppOutputBase`/`PathMap`, `GodotDisabledSourceGenerators=GodotPluginsInitializer`; `NoWarn=$(NoWarn);MSB3270;STS002` (STS002 is the localization-additional-files warning; SmokeLog registers no models and ships no localization tables); references `0Harmony` + `sts2` from `$(Sts2DataDir)` with `Private=false`; `Krafs.Publicizer 2.3.0`; `Alchyr.Sts2.ModAnalyzers *`; `MSBuildProjectExtensionsPath` defaults to `$(SmokeLogBuildRoot)obj\` when not overridden; `CheckDependencyPaths` error target. **`CopyToModsFolderOnBuild` is deliberately absent**, so a plain `dotnet build` cannot deploy.
- `mod/SmokeLog.json` — id `SmokeLog`, `has_pck: false`, `has_dll: true`, `dependencies: []`, `affects_gameplay: false`, `version: 0.1.0`, `min_game_version: 0.111.0` (same floor as the sibling manifests). Field names match `ModManifest.cs` (`JsonPropertyName` `id`/`name`/`author`/`description`/`version`/`has_pck`/`has_dll`/`dependencies`/`affects_gameplay`/`min_game_version`).

### Writer behaviour implemented (DEVELOP.md contract)

- One compact JSON object per line. Hand-rolled with `StringBuilder` (no JSON library: `sts2.dll` exposes none publicly). Escapes `"`, `\`, `\b`, `\f`, `\n`, `\r`, `\t` and all other control chars as `\uXXXX`; non-ASCII (Chinese, emoji) is emitted verbatim through a UTF-8 `StreamWriter`.
- Fields per row: `ts` (`yyyy-MM-dd'T'HH:mm:ss.fff'Z'`, UTC, `InvariantCulture`), `seq` (`Interlocked.Increment` on a `long`), `kind`, then payload fields.
- Kinds: `session` | `checkpoint` | `card_played` | `power_applied` | `relic_triggered` | `turn` | `error`.
- Bounded: `MaxLinesPerSession = 50000`; on reaching the cap one `{"kind":"error","note":"log truncated"}` row is written and writing stops.
- Thread safety: one `lock (Gate)` around the writer, the sequence counter and the line counter.
- File: `Path.Combine(dir, sessionId + ".jsonl")`, `sessionId = DateTime.Now:yyyyMMdd-HHmmss + "-" + Environment.ProcessId`. Opened `FileMode.Create`, `FileShare.Read` so a CI reader can tail it.
- `AutoFlush = false`; batched kinds flush every `FlushEveryLines = 10` rows (the last <10 rows of a burst may be lost on a hard crash — the accepted trade from DEVELOP.md; `Shutdown()` flushes on a clean exit). `session` and `error` rows bypass the batching and flush immediately, so the launch `session` row is on disk at once and a truncation/failure notice survives a hard kill.
- `SMOKELOG_DIR` used verbatim (created if missing, failures caught); default `G:\omp works\.tmp\smokelog`. `SMOKELOG_OFF` disables on exactly `"1"` (ordinal): `Init()` opens nothing and `MainFile` installs no patches at all.
- Never throws: every entry point is wrapped; failures go to `{"kind":"error"}` rows and to `MegaCrit.Sts2.Core.Logging.Log.Info("[SmokeLog] ...")`.
- Payload expansion is restricted to dictionaries, compiler-generated anonymous types and types declared in this assembly; anything else is `ToString()`-rendered and bounded to 4096 chars, so a patch can never walk a Godot/engine object graph.
- `Assert` computes `pass` itself (numeric compare for two numerics, otherwise ordinal compare of the serialized values) so callers never decide the comparison.

### Verification the ticket asked for (exec)

**Run by `Main` (this worker's agent definition — `G:\omp works\.omp\agents\dsv-dev.md` — grants only `read, grep, glob, edit, write, hub`, so no `bash`/exec is available in this session; `proc://` cannot spawn a job from a worker, `mcp://` has no servers, `ssh://` has no hosts).** Command, run from `G:\omp works\Sts\sts2-smokelog\`:

```
dotnet build mod/SmokeLog.csproj -c Release '/p:BaseIntermediateOutputPath=G:\tmp\smokelog-obj\' '/p:MSBuildProjectExtensionsPath=G:\tmp\smokelog-obj\'
```

Result (verbatim compiler text, 2026-10-13):

```
  正在确定要还原的项目…
  已还原 G:\omp works\Sts\sts2-smokelog\mod\SmokeLog.csproj (用时 1.73 秒)。
  SmokeLog -> G:\omp works\.tmp\smokelog-build\bin\Release\SmokeLog.dll

已成功生成。
    0 个警告
    0 个错误
```

**0 errors, 0 warnings — the ticket's acceptance criterion is met.** Artifacts: `G:\omp works\.tmp\smokelog-build\bin\Release\SmokeLog.dll` (+ `.pdb`, `.deps.json`). The two `/p:` paths differ from the `Directory.Build.props` default (`G:\omp works\.tmp\smokelog-build\obj\`) only because the command line wins over the props; the props default is used when the flags are omitted. Nothing was written to `C:` and no game install was touched (the resolved output path confirms the pin held).

**One post-build change requires a re-run.** After that build, the flush policy in `SmokeLog.cs` was corrected (see "Post-build fix" below): `AppendAndFlush` gained a `kind` parameter (3 call sites updated, all verified by grep) and a new `IsImmediateKind` helper was added. The change is mechanical and self-contained — no new API usage — but the compiled artifact predates it, so `Main` must re-run the same command to re-validate.

## Post-build fix (after Main's clean build)

**The flush policy defeated DEVELOP.md's launch acceptance check.** `FlushEveryLines = 10` batched everything, but mod init produces exactly ONE row (the `session` row). A smoke script polling the file right after launch would have seen an **empty** file, failing "启动后 `G:\omp works\.tmp\smokelog\*.jsonl` 出现 `session` 行" even though the row was written into the buffer.

Fix: `AppendAndFlush(string row, string kind)` now flushes immediately for the two low-volume kinds via the new `IsImmediateKind(kind)` helper (`"session"`, `"error"`, ordinal compare). High-volume kinds (`card_played`, `power_applied`, `relic_triggered`, `turn`, `checkpoint`) keep the every-10-lines batching, so nothing about steady-state write cost changed. "error" is flushed for the same reason: a truncation notice or a failure report must survive a hard kill. All 3 call sites were updated and verified by grep; the two doc comments that described the old policy were corrected.

## Which observers actually bound, and the rows to expect

`Main`'s build proves all five patch classes **compile**, but compiling is not the same as Harmony binding — binding happens at runtime in the game, and a failed bind is caught and recorded rather than fatal (`MainFile` patches each class in its own try/catch). Status of each target:

- **`CardPlayedCheck`** — patches `CombatHistory.CardPlayFinished(ICombatState, CardPlay)`. A plain public non-generic method; expected to bind. Row: `card_played`.
- **`PowerAppliedCheck`** — patches `Creature.InvokePowerModified(PowerModel, int, bool)`. **This is NOT the generic `PowerCmd.Apply<T>` and there is no generic/open-generic patching anywhere in the mod** — that was the ticket's suggested target and it was deliberately replaced precisely because an open generic cannot be bound. `InvokePowerModified` is a plain public non-generic method with exactly one overload (verified: `Creature.cs:627` is the only match in the decompile), so it is a normal, bindable target. Row: `power_applied` (also emitted for duration tick-downs, with negative `amount`).
- **`RelicTriggeredCheck`** — patches `RelicModel.Flash(IEnumerable<Creature>)`, selected unambiguously by its explicit parameter type. `Flash()` is a non-virtual public method that forwards into it, so the patch does not depend on overriding. Row: `relic_triggered`.
- **`TurnCheck`** — patches the `PlayerCombatState.Phase` setter via `MethodType.Setter` (annotation form verified against the shipped `0Harmony.xml`). Row: `turn`, only on the transition into `PlayerTurnPhase.Play`.
- **`GameExitCheck`** — patches `NGame._ExitTree` (public override). Row: `session` with `event = "mod_shutdown"`.

**No observer is a stub, a no-op or a fake.** Every one has a real body that reads engine state and writes a row; none has a `TODO`, a placeholder return or a `NotImplementedException` (grep over the repo returns none).

**Bind failures are visible, not silent:** if any class fails to install, `MainFile` writes `{"kind":"error","note":"hook install failed: <Class> -> <Exception>"}`, and `error` rows are now flushed immediately. A smoke run should therefore treat a missing row kind as "check the log for a `hook install failed` row" rather than as "the mechanic did not happen". The definitive per-run answer is the row set in the session file plus the `[SmokeLog] hooks installed; session file ...` line in the game log; it cannot be established without launching the game, which is a main-session step.

## Session row on first launch — yes

`MainFile.Initialize()` writes it **unconditionally whenever the mod is enabled**: after `SmokeLog.Init()` succeeds and `Enabled` is true, it installs the hooks and then calls

```csharp
SmokeLog.Event("session", new { @event = "mod_init", mod = ModId, version = ModVersion });
```

with no condition on any observer having bound (a failed patch is caught and logged, never allowed to skip the row). So the first launch produces `{"ts":...,"seq":1,"kind":"session","event":"mod_init","mod":"SmokeLog","version":"0.1.0"}` as the file's first line, and — with the post-build fix above — it is **on disk immediately**, not after 10 rows. When `SMOKELOG_OFF` is exactly `"1"` nothing is written at all (by design).

**Exact default output path:** the directory defaults to `G:\omp works\.tmp\smokelog` (`SmokeLog.DefaultDir`, hard-coded; overridden only by `SMOKELOG_DIR`, used verbatim), and the file is `Path.Combine(dir, sessionId + ".jsonl")` where `sessionId = DateTime.Now:yyyyMMdd-HHmmss + "-" + Environment.ProcessId`. Example:

```
G:\omp works\.tmp\smokelog\20261013-143005-12345.jsonl
```

## Unknown

- **Runtime bind status of the five observers, and the actual row set of a real run.** Both are only observable by launching the game, which is a main-session step; see "Which observers actually bound" above for the per-target expectation and for how a failure would surface.
- **Re-validation of the post-build flush fix.** The compiled artifact predates it; the same build command must be re-run to confirm 0 errors.
- Nothing else is outstanding; the code has no `UNCONFIRMED` placeholder and no `TODO`/stub/no-op (grep over the repo returns none).

## Deviations from the ticket (all four check classes) and what could not be patched

1. **`CardPlayedCheck` patches `CombatHistory.CardPlayFinished`, not `CardModel.OnPlayWrapper`.** `OnPlayWrapper` is `async Task`; a postfix would fire at the first suspension point (before the card resolves) and once per method entry. `CardPlayFinished` is the synchronous call made immediately after resolution and carries the exact `CardPlay`.
2. **`PowerAppliedCheck` patches `Creature.InvokePowerModified`, not `PowerCmd.Apply<T>`.** Both `Apply` overloads are `async Task` and the generic one is an open generic Harmony cannot bind. `InvokePowerModified` is the synchronous funnel for both new applications and stacking.
3. **`TurnCheck` patches the `PlayerCombatState.Phase` setter, not `CombatManager.SetupPlayerTurn`.** `SetupPlayerTurn` and `Hook.AfterPlayerTurnStart` are `async Task`. Firing only on `value == PlayerTurnPhase.Play` gives exactly one row per fully set-up player turn.
4. **`RelicTriggeredCheck` was NOT skipped**, because a clean synchronous hook exists. It patches `RelicModel.Flash(IEnumerable<Creature>)` (see §5 above).
5. **Extra 5th patch class `GameExitCheck`** (not in the ticket spec): `SmokeLog.Shutdown()`'s "called on quit if hookable" requirement has no other synchronous hook than `NGame._ExitTree`.

### Residual limitations (documented in the source, not hidden)

- **`relic_triggered` means "this relic flashed", not "this relic changed game state".** Relics that never call `Flash()` produce no row (the convention is not enforced), and UI code that flashes a relic to preview a modification (shop, card-reward and card-select screens call `relic.Flash()`) also produces a row.
- **`power_applied` includes duration tick-downs.** A Vulnerable/Weak decrement at end of turn travels the same `SetAmount` funnel and emits a row with a negative `amount`; a consumer that wants applications only should filter on `amount > 0`. The engine exposes no per-call signal at this funnel that separates the two without patching an async method.
- **`card_played` is emitted once per completed `CardPlay`,** so a Replay card produces one row per play (`play_index`/`play_count` distinguish them) rather than one row per card.

## Deliberate non-actions

- **No deploy, no commit** (per the ticket).
- Nothing was written to `C:`, to the Steam copy of Slay the Spire 2, to `E:\Slay the Spire 2`, or to any `mod_configs` directory. `E:\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll` is only *read* as a build reference, which is what the copied scaffold does.
- `mod/Sts2PathDiscovery.props` was not modified.
