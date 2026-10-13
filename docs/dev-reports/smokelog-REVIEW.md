# sts2-smokelog — independent code review

Reviewer: `SL-Review` (read-only; no source file was modified by this review).
Target: `G:\omp works\Sts\sts2-smokelog\` @ `a7a7230`.
Ground truth for every engine claim: decompile `G:\omp works\.tmp\mpcs-sts2\src\`.
Harmony API claims: `G:\omp works\Sts\.nuget\packages\lib.harmony\2.4.2\lib\net9.0\0Harmony.xml`.
Build facts quoted from the main session (0 errors, 0 warnings, artifact `G:\omp works\.tmp\smokelog-build\bin\Release\SmokeLog.dll`); no build was run here.

Files read in full: `mod/SmokeLogCode/SmokeLog.cs`, `MainFile.cs`, `Api/SmokeApi.cs`,
`Checks/{CardPlayedCheck,PowerAppliedCheck,RelicTriggeredCheck,TurnCheck,GameExitCheck}.cs`,
`mod/SmokeLog.csproj`, `mod/SmokeLog.json`, `mod/Directory.Build.props`, `mod/Sts2PathDiscovery.props`,
`mod/NuGet.config`, `mod/project.godot`, `mod/GlobalUsings.cs`, `DEVELOP.md`, `DEVLOG.md`,
`docs/dev-reports/smokelog-impl.md`.

## Verdict summary

| # | Item | Verdict |
| --- | --- | --- |
| 1 | Zero gameplay impact (postfix-only, exception-proof) | **PASS** (one documented low-risk caveat) |
| 2a | `card_played` target `CombatHistory.CardPlayFinished` | **PASS** |
| 2b | `power_applied` target `Creature.InvokePowerModified` | **PASS as documented limitation** (no `amount > 0` filter — reported below) |
| 2c | `relic_triggered` target `RelicModel.Flash(IEnumerable<Creature>)` | **PASS as implemented, but the signal is "flashed", not "triggered"** (confirmed false-positive sources) |
| 2d | `turn` target `PlayerCombatState.Phase` setter | **PASS** |
| 2e | shutdown target `NGame._ExitTree` | **PASS** |
| 3 | Thread safety + bounding + flush policy | **PASS** |
| 4 | JSON validity of the hand-built writer | **FAIL** — one latent defect: unguarded `NaN`/`Infinity` for `double`/`float` (`SmokeLog.cs:482-487`) |
| 5 | No `C:` writes / no game-install writes / no deploy target | **PASS** |
| 6 | No gameplay content registered; `affects_gameplay: false` accurate | **PASS** |
| 7 | DEVELOP.md acceptance checklist | **2 met, 3 cannot-verify-statically, 1 not met (deploy)** |

One defect blocks a clean bill of health (item 4); it is latent, not reachable from the five shipped observers.

---

## 1. Zero gameplay impact — PASS

**No patch kind other than POSTFIX exists.** Grep over `mod/` for
`Prefix|Transpiler|Finalizer|ReversePatch|__result|__state|HarmonyArgument|TargetMethod` returns only
prose inside XML doc comments (`CardPlayedCheck.cs:17-21`, `PowerAppliedCheck.cs:15-25`, `TurnCheck.cs:15-19`)
that *describes* engine-side `async Task` methods. There is no `__result`, no `__state`, no `ref`/`out`
patch parameter anywhere; the only `ref`/`out` occurrences in the mod are
`Interlocked.Exchange(ref _initDone, 1)` (`SmokeLog.cs:94`), `Interlocked.Increment(ref _seq)` (`SmokeLog.cs:317`)
and `out List<KeyValuePair<string, object?>>` on local helpers. No patch can therefore alter an argument
or a return value.

**No non-POSTFIX install path.** `MainFile.cs:49-62` installs exactly five classes through
`harmony.CreateClassProcessor(patchType).Patch()`; every class carries a `[HarmonyPatch]` annotation and
declares exactly one `Postfix` method:
`CardPlayedCheck.cs:34`, `PowerAppliedCheck.cs:32`, `RelicTriggeredCheck.cs:45`, `TurnCheck.cs:31`,
`GameExitCheck.cs:22`. `ModManager` does **not** additionally call `Harmony.PatchAll` for this assembly:
`ModManager.cs:843-853` collects types carrying `ModInitializerAttribute` and, when at least one exists,
takes the `CallModInitializer` branch; the `Harmony.PatchAll(assembly)` call at `ModManager.cs:859-861` is
the `else` branch. `CallModInitializer` (`ModManager.cs:933-959`) resolves the method with
`BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic` and invokes it inside a `try/catch`,
so a throw from `Initialize()` is logged and does not kill the game.

**Every body is wrapped.** Postfix bodies: `CardPlayedCheck.cs:36-78`, `PowerAppliedCheck.cs:34-56`,
`RelicTriggeredCheck.cs:47-69`, `TurnCheck.cs:33-54`, `GameExitCheck.cs:24-31`. Writer entry points:
`Init` (`SmokeLog.cs:92-138`), `Mark` (`:150-164`), `Assert` (`:198-208`), `Event`/`Error` via `Write`
(`:269-284`), `Shutdown` (`:232-266`), `ReportFailure` (`:354-367`), `Note` (`:372-382`). The helper
`SafeRound` in `CardPlayedCheck.cs:82-93` and `RelicTriggeredCheck.cs:88-104`, and `ReadProperty`
(`SmokeLog.cs:666-676`) each catch independently. `SmokeApi` wraps every facade call
(`Api/SmokeApi.cs:30-38, 47-55, 64-72, 81-89`).

**One caveat (low risk, documented, not a defect).** `CardPlayedCheck.cs:66` reads
`card.EnergyCost.GetResolved()`. For a non-X card that resolves to
`Math.Max(0, GetWithModifiers(CostModifiers.All))` (`CardEnergyCost.cs:155-162`) which, in combat, calls
`Hook.ModifyEnergyCostInCombat` (`CardEnergyCost.cs:115-118` → `Hook.cs:1583-1599`) and therefore
dispatches `TryModifyEnergyCostInCombat`/`...Late` over `combatState.IterateHookListeners()`. That is a
*read* of game state, but it does re-enter engine hook code from inside an observer, so an engine hook
implementation with a side effect would be evaluated one extra time. Every implementation sampled is a
pure calculator: `BorrowedTimePower.cs:21-30`, `CorruptionPower.cs:16-24`, `TangledPower.cs:59-68`,
`BrilliantScarf.cs:57-75` (its `ShouldModifyCost` reads `CombatManager.Instance.IsInProgress`,
`BrilliantScarf.cs:113-116`), `VoidFormPower.cs:81-99` (`ShouldSkip` reads only, `:127-130`).
`GetResolved()` is also the engine's own "cost after the card was played" accessor, so the same chain is
dispatched by the game itself in the same situations. [INFERENCE] Residual risk is low; no counter-example
found. A cheaper alternative would have been `card.EnergyCost.GetWithModifiers(CostModifiers.Local)`, but
that would change the recorded semantics, so this is a note, not a required change.

**Shutdown is idempotent.** `SmokeLog.Shutdown` returns immediately when `_writer == null`
(`SmokeLog.cs:242-245`), and `_ExitTree` may legitimately fire more than once per process
(`NGame.Reset()` at `NGame.cs:961-965` queues the node for deletion after clearing `Instance`).

## 2. Patch-target correctness

### 2a. `card_played` → `CombatHistory.CardPlayFinished(ICombatState, CardPlay)` — PASS

- Exists with the claimed signature and is **not** async:
  `CombatHistory.cs:43-46` — `public void CardPlayFinished(ICombatState combatState, CardPlay cardPlay)` →
  `Add(combatState, new CardPlayFinishedEntry(cardPlay, combatState.RoundNumber, combatState.CurrentSide, this, combatState.Players));`
  No `async` keyword, returns `void`. `CombatHistoryEntry`'s ctor dereferences
  `cardPlay.Card.Owner.Creature` (`CardPlayFinishedEntry.cs:41-44`), i.e. the engine itself requires a
  mutable, owned card here — matching the observer's own `!card.IsMutable` guard.
- Sole call site is the tail of `CardModel.OnPlayWrapper`: `CardModel.cs:1961`, inside
  `if (CombatManager.Instance.IsCurrentLiveCombat(effectCombatId))`. The statement is reached after
  `OnPlay` completed (`:1907-1910`, awaited through `AssignTaskAndWaitForPauseOrCompletion`), after
  `Enchantment.OnPlay` (`:1918`) and after `Affliction.OnPlay` (`:1926`) — i.e. after the play resolved.
- Ordering nuance (correct, worth recording): `CardPlayFinished` fires **before** `Hook.AfterCardPlayed`
  (`CardModel.cs:1963-1967`). This matches the engine's own definition of "finished" — `CombatHistory`'s
  class doc says each entry is logged immediately after the event and before its `AfterX` hook. So a
  `card_played` row means "this card's own effects resolved", not "every reaction to it has run".
- `Add` only appends when `combatState.IsLiveCombat()` (`CombatHistory.cs:122-128`), but the postfix runs
  on every call regardless. In the non-live case the observer's own guards
  (`CardPlayedCheck.cs:38-54`: null card, `!IsMutable`, null owner, null `PlayerCombatState`) suppress the
  row. No throw path into the engine: `CardModel.Owner` calls `AssertMutable()` (`CardModel.cs:334-338`)
  and the guard returns before it is touched.
- Rows per play, not per card: the `CardPlayFinished` call sits inside `for (int i = 0; i < playCount; i++)`
  (`CardModel.cs:1901-1962`), so a Replay card yields one row per play; `play_index`/`play_count`
  (`CardPlayedCheck.cs:68-69`) disambiguate. The worker documented this.

### 2b. `power_applied` → `Creature.InvokePowerModified(PowerModel, int, bool)` — PASS as documented limitation

- Exists with the claimed signature, single overload: `Creature.cs:627-641`
  (`public void InvokePowerModified(PowerModel power, int change, bool silent)`); the only two grep hits for
  the name are the declaration and its call site.
- It is the synchronous funnel. `PowerModel._amount` has exactly **one** write site in the whole model:
  `PowerModel.cs:549`, inside `SetAmount` (`:542-553`), which immediately calls
  `Owner.InvokePowerModified(this, num, silent)` at `:551`. `SetAmount` is reached from
  `PowerModel.ApplyInternal` (`:564-572`), from `PowerCmd.ModifyAmount` (`PowerCmd.cs:241`) and from the
  private `Amount` setter (`PowerModel.cs:190-196`). `ApplyPowerInternal` (`Creature.cs:612-622`) is a
  separate, amount-free notification for newly added powers, so the worker's choice is the right one for
  amount changes.
- **Amounts can be negative — confirmed, and the code does NOT filter `amount > 0`.**
  `PowerCmd.Apply`'s own doc says the offset "can be positive or negative" (`PowerCmd.cs:210-215`);
  `TickDownDuration` (`PowerCmd.cs:194-203`) decrements Vulnerable/Weak/Frail
  (`VulnerablePower.cs:64`, `WeakPower.cs:53`, `FrailPower.cs:39`) through the same `SetAmount` funnel.
  `PowerAppliedCheck.cs:41-51` emits a row for **every** invocation, `amount = (decimal)change` at `:47`
  — there is no positivity filter. Consequence: end-of-turn duration tick-downs produce `power_applied`
  rows with negative `amount`. This is exactly what the review spec asked to confirm; it is **not hidden**:
  it is stated in the class doc comment (`PowerAppliedCheck.cs:22-25`) and in the worker report. A consumer
  that wants applications only must filter on `amount > 0`. Because the engine exposes no per-call
  discriminator at this funnel, this is an inherent limitation of the chosen target, not an implementation
  error — recorded here so the smoke-test script does the filtering.
- `change` is never 0 (`SetAmount` only calls through when `num != 0`, `PowerModel.cs:547-551`), so
  `amount == 0` rows cannot occur.
- `silent` is deliberately not recorded; note that `NCreature.OnPowerIncreased` skips VFX when `silent`
  is true (`NCreature.cs:800-803`), so `silent` would have been a useful extra field but its absence is
  cosmetic.

### 2c. `relic_triggered` → `RelicModel.Flash(IEnumerable<Creature>)` — PASS as implemented; the signal is "flashed", not "triggered"

- Signature confirmed: `RelicModel.cs:463-466` — `public void Flash(IEnumerable<Creature> targets)` →
  `this.Flashed?.Invoke(this, targets)`; the event is `Action<RelicModel, IEnumerable<Creature>>?`
  (`RelicModel.cs:424`).
- **Reachability resolved (this was the open question): the patched overload is reached by every flash.**
  The parameterless overload is a one-line forwarder into it:
  `RelicModel.cs:458-461` — `public void Flash() { Flash(new _003C_003Ez__ReadOnlySingleElementList<Creature>(Owner.Creature)); }`.
  A whole-decompile grep for `Flash(` with an argument matches **only** that line, so no caller anywhere
  passes explicit targets and no other overload exists. Both `Flash` methods are non-virtual and no relic
  overrides them (grep for `override ... Flash` / `new void Flash` returns only `FlashSfx` /
  `ShouldFlashOnPlayer` overrides), so one patched body covers the entire relic set. There is no false
  negative from a missed overload, and patching only the enumerable overload is the correct choice — patching
  both would double-log.
- **It is a false-positive machine outside combat — confirmed with call sites.** `Flash()` is a UI
  convention, not a trigger contract. Non-trigger callers in the decompile:
  `CardCmd.cs:887-897 FlashRelics` → `item.Flash()` at `:895`, invoked from the card-preview tween callback
  `CardCmd.cs:840-841` (this is the shared preview path, so it fires for previews of relic-modified cards);
  `NMerchantCard.cs:182-184` (`DoRelicFlash`, on shop inventory open);
  `NCardRewardSelectionScreen.cs:296-298`; `NCombatPileCardSelectScreen.cs:246-248`;
  `NSimpleCardSelectScreen.cs:231-233`; `NSimpleCardsViewScreen.cs:157-159`; `NCardTransformVfx.cs:141-143`;
  `NCardTransformShineVfx.cs:293-295`; `NTreasureRoomRelicCollection.cs:380`
  (`SilverCrucible().FirstOrDefault()?.Flash()`). Genuine trigger callers are the overwhelming majority in
  combat: `Anchor.cs:21`, `Akabeko.cs:27`, `BagOfMarbles.cs:27`, `MawBank.cs:47` and `:66`,
  `RippleBasin.cs:30`, `HistoryCourse.cs:24`, `Bellows.cs:25`, `BeltBuckle.cs:102`/`:112`,
  `BigHat.cs:32`/`:34`, and 157 relic files in total.
- Assessment: the target is the strongest synchronous choke point the engine offers, and the worker
  documents the exact semantics and both limitations in the source (`RelicTriggeredCheck.cs:28-36`) and in
  the report. The row means "this relic flashed". A smoke test must not read a `relic_triggered` row as
  "the relic changed game state" without checking `round`/`status`/context. `status = __instance.Status`
  (`:60`) and `round` (`:62`, via `SafeRound`) are useful discriminators.
- Guards are correct and load-bearing: `!__instance.IsMutable` at `RelicTriggeredCheck.cs:49` runs before
  `__instance.Owner` (`:59`), and `RelicModel.Owner`'s getter calls `AssertMutable()`
  (`RelicModel.cs:212-215`) — without the guard a canonical relic flash would throw into the engine. The
  `Flashed` event's own subscribers (`Player.OnRelicFlashed`, registered only when
  `relic.ShouldFlashOnPlayer`, `Player.cs:463-467`) are unaffected by the postfix.
- Bounding: `MaxTargets = 8` (`:43`) with a `break` at `:83`; a null `targets` enumerable is handled
  (`:72-75`). In practice the list is always the one-element `_003C_003Ez__ReadOnlySingleElementList<Creature>`.

### 2d. `turn` → `PlayerCombatState.Phase` setter — PASS

- The property exists in exactly the shape Harmony needs: `PlayerCombatState.cs:44-57` with backing field
  `_phase` at `:25` — `set { if (value != _phase) { _phase = value; this.PlayerTurnPhaseChanged?.Invoke(); } }`.
  A real `set_Phase` accessor is emitted, so `[HarmonyPatch(typeof(PlayerCombatState), nameof(PlayerCombatState.Phase), MethodType.Setter)]`
  (`TurnCheck.cs:28`) resolves. `MethodType.Setter` exists in the shipped Harmony
  (`0Harmony.xml` `F:HarmonyLib.MethodType.Setter`), and `HarmonyPatch(Type, string, MethodType)` is one of
  the documented constructors (`M:HarmonyLib.HarmonyPatch.#ctor(System.Type,System.String,HarmonyLib.MethodType)`).
- `PlayerTurnPhase.Play` is assigned at exactly one place in the engine: `CombatManager.cs:868`, at the end
  of `RunAutoPrePlayPhase` — after `await setupPlayerTurnTask` (`:864`), after
  `Phase = PlayerTurnPhase.AutoPrePlay` (`:865`), after `CheckForEmptyHand` (`:866`) and after
  `Hook.AfterAutoPrePlayPhaseEntered` (`:867`). Every other `PlayerTurnPhase.Play` occurrence in the
  decompile is a comparison (`CombatRoomHandler.cs:71,102,119,158`, `NHandCardHolder.cs:312,335`). So the
  observer's `value != PlayerTurnPhase.Play` filter (`TurnCheck.cs:35`) produces exactly one row per fully
  set-up player turn, and the pile/energy reads at `:43-48` are valid at that point.
- The other `Phase` writes are `SetPhaseForAllPlayers` (`CombatManager.cs:314-322`, called at `:695`, `:725`,
  `:1192`, `:1312`) plus `:1543` (`AutoPostPlay`) and `:1553` (`End`) — none of them writes `Play`, so no
  extra rows.
- Theoretical duplicate-row edge: a postfix on a setter runs on *every* call, including a no-op assignment
  where `value == _phase` (the setter's own `if` suppresses only the event, not the patch). Reaching `Play`
  twice in a row without an intervening phase change does not happen on the paths above, so this is noted
  only as a boundary condition, not a defect.
- `TurnNumber` is incremented in the end-turn path (`CombatManager.cs:1881-1883` → `PlayerCombatState.cs:157-160`)
  before the next turn's `Play` phase, so the recorded `turn` value is the correct new turn number.

### 2e. `session`/shutdown → `NGame._ExitTree` — PASS

- Exists and is patchable: `NGame.cs:749-757` — `public override void _ExitTree() { ModManager.OnModDetected -= OnNewModDetected; ModManager.Dispose(); _joinCallbackHandler?.Dispose(); SteamInitializer.Uninitialize(); SentryService.Shutdown(); }`.
  It is an ordinary `override` of a Godot lifecycle method (the Godot binding table lists it at
  `NGame.cs:1496` and dispatches it at `:1604-1608`), i.e. a normal virtual method — a legal Harmony target.
- `NGame` is the main scene and is instantiated once per process (`SceneHelper.Instantiate<NGame>("game")`
  at `NSceneBootstrapper.cs:76`; `NGame.Instance = this` at `NGame.cs:537`; `Instance = null` only in the
  test-only `Reset()` at `:961-965`). Normal quit paths all reach it: `NGame.Quit()` →
  `GetTree().Quit()` (`NGame.cs:978-1001`), the quit button (`NMainMenu.cs:850-861`), the `WMCloseRequest`
  notification (`NGame.cs:970-976`), and the mod-loading popup (`NConfirmModLoadingPopup.cs:110`). A clean
  shutdown therefore flushes and closes the file, and `Shutdown()` emits a final
  `{"kind":"session","event":"mod_shutdown","rows":N}` row (`SmokeLog.cs:247`).
- Caveats to record: (i) a hard crash or process kill bypasses `_ExitTree`, losing at most the last
  `FlushEveryLines - 1 = 9` batched rows (the `session`/`error` kinds are flushed per row, so the launch
  row and any failure/truncation notice survive); (ii) if the 50000-row cap was reached, `Shutdown`'s own
  row is suppressed by the cap check in `WriteRowLocked` (`SmokeLog.cs:296-306`) — the truncation row has
  already been written, so this is cosmetic; (iii) `_ExitTree` also runs on `NGame.Reset()`, which
  `Shutdown` tolerates via the `_writer == null` early return.

## 3. Thread safety + bounding — PASS

- **Exactly one lock object.** `private static readonly object Gate = new();` (`SmokeLog.cs:66`) with five
  `lock (Gate)` sites: `:124` (publish writer), `:238` (`Shutdown`), `:258` (`Shutdown` failure path),
  `:278` (`Write`), `:360` (`ReportFailure`). No `Monitor.`, `Mutex`, `Semaphore`, `Task.Wait`, `.Result`,
  `.Wait(` or `Thread.Sleep` anywhere in `mod/` (the only textual hits are the doc comment at `:34-35` that
  claims their absence). No `async`/`await` exists in the mod at all. No deadlock is possible: the lock is
  never nested — `Write`'s catch block runs after the `lock` statement's implicit `finally` released it, so
  `ReportFailure` re-acquires rather than nests.
- **`seq` is monotonic and gap-free.** `BuildRow` uses `Interlocked.Increment(ref _seq)`
  (`SmokeLog.cs:317`); `BuildRow` is reachable only from `WriteRowLocked` (`:302`, `:308`) and
  `ReportFailure` (`:364`), each of which is called under `Gate`. `_seq` is a `long`, so no wraparound.
- **Cap is enforced once and writing stops.** `MaxLinesPerSession = 50000` (`:54`). `WriteRowLocked`
  (`:290-309`): when `_linesWritten >= MaxLinesPerSession`, the `!_truncationRowWritten` branch sets the
  flag and writes `{"kind":"error","note":"log truncated"}` exactly once (flushed immediately because
  `error` is an immediate kind), then returns; every later call takes the already-set branch and returns
  without writing. `ReportFailure` additionally guards on `_linesWritten < MaxLinesPerSession` (`:362`), so
  the failure path cannot write past the cap either. The truncation row itself increments `_linesWritten`
  to 50001, which is intended ("one error row").
- **`session` and `error` flush immediately; everything else every 10 rows.** `IsImmediateKind`
  (`:348-352`) is an ordinal comparison against `"session"`/`"error"`; `AppendAndFlush` (`:329-338`) flushes
  when immediate or when `_linesWritten % 10 == 0`. This is the post-build fix described in the worker
  report; the pre-fix behaviour (a buffered-only first `session` row) is genuinely gone from the reviewed
  source, and all three call sites of `AppendAndFlush` (`:302`, `:308`, `:364`) pass the `kind` argument.
- **Ordering guarantees.** `_enabled` is `volatile` (`:73`) and is set to `true` only *after* the writer is
  published under the lock (`:124-130`), so no observer can see "enabled" with a null writer. `Init` is
  idempotent via `Interlocked.Exchange(ref _initDone, 1)` (`:94`). After `Shutdown` sets `_writer = null`
  under the lock (`:255`), later `Write` calls fall into the `_writer == null` early return (`:292-295`).
- Minor, benign: `_sessionPath` is read outside the lock in the two `Note(...)` calls (`:136`, `:261`) — a
  reference read of an immutable string.

## 4. JSON validity — FAIL (one latent defect; everything else correct)

**Defect — `NaN`/`Infinity` are emitted as bare tokens.**
`mod/SmokeLogCode/SmokeLog.cs:482-487`:

```csharp
case TypeCode.Double:
    sb.Append(((double)value).ToString("R", CultureInfo.InvariantCulture));
    return;
case TypeCode.Single:
    sb.Append(((float)value).ToString("R", CultureInfo.InvariantCulture));
    return;
```

There is no `double.IsFinite` / `float.IsFinite` guard, and the value is appended unquoted. For
`double.NaN`, `double.PositiveInfinity` or `double.NegativeInfinity` (and the `float` equivalents) the
round-trip format produces `NaN`, `Infinity`, `-Infinity` — none of which are valid JSON, so a line
containing one cannot be parsed by `json.loads`. The same type codes are classified as numeric by
`IsNumeric` (`:759-761`), so they also reach `ValuesEqual`'s `Convert.ToDecimal` path (`:743-751`), which
throws and is caught, falling back to the serialized comparison — that path is safe, the emission path is
not. `TypeCode.Decimal` (`:479-481`) is unaffected because `decimal` has no non-finite values.

Reachability: none of the five shipped observers can produce a `double`/`float` field (they emit `int`,
`decimal`, `bool`, `string`, enums, `int?`), so a normal smoke run cannot hit this. It is reachable through
the public facade `Api/SmokeApi.cs` (`Mark`, `Assert`, `Event`) whenever a caller passes a `double`/`float`,
which is a documented use case in `DEVELOP.md` ("关键 API（供烟测脚本/其它 mod 调用）"). Suggested fix (not
applied — this review is read-only): test `IsFinite` first and emit `AppendString(sb, "NaN")` / `"Infinity"` /
`"-Infinity"` for the non-finite case.

**Everything else in the writer checks out:**

- Escaping (`AppendString`, `:561-611`) covers `"`, `\`, `\b`, `\f`, `\n`, `\r`, `\t`, and every other
  `c < ' '` as `\uXXXX` with `x4` and `InvariantCulture`. Non-ASCII is emitted verbatim through a UTF-8
  `StreamWriter` created with `encoderShouldEmitUTF8Identifier: false` (`:119-122`); `new UTF8Encoding(false)`
  uses the replacement fallback, so a lone surrogate becomes U+FFFD rather than an invalid byte sequence —
  the source comment at `:603-605` is accurate.
- **Keys are escaped on every path.** `AppendPayload`'s dictionary branch uses `AppendString(sb, entry.Key)`
  (`:410`), the mergeable-object branch uses `AppendString(sb, property.Name)` (`:424`), `AppendValue`'s
  dictionary branch uses `AppendString(sb, entries[i].Key)` (`:502`), and its mergeable-object branch uses
  `AppendString(sb, property.Name)` (`:543`). `TryGetEntries` only *stringifies* a non-string dictionary key
  (`Bounded(entry.Key?.ToString())`, `:691`); escaping still happens at emit time. No raw key path exists.
- Nested dictionaries/objects recurse with `depth + 1` and the `MaxDepth = 6` guard (`:62`, `:402-406`,
  `:441-445`) turns an over-deep value into `null` — valid JSON.
- Collections: `IEnumerable` → `[...]` with `MaxEntriesPerCollection = 64` and a `,"..."` overflow marker
  (`:518-534`). `string` is matched by `TypeCode.String` *before* the `IEnumerable` branch (`:451-453`), so
  strings are never char-iterated. `IDictionary` is tested by `TryGetEntries` before the `IEnumerable`
  branch, so dictionaries become objects rather than arrays of pairs.
- Anonymous types: `IsMergeableObject` (`:633-640`) accepts compiler-generated types whose name contains
  `AnonymousType` plus any type in this assembly; the anonymous types used by all five observers and by
  `SmokeLog`'s own payload DTOs (`AssertPayload`, `SessionStartPayload`, `ShutdownPayload`, `NotePayload`,
  `:771-826`) therefore expand into flat fields. Engine types (Godot nodes, models) are deliberately *not*
  expanded — they fall through to the `ToString()` path.
- `ToString()` fallback: `:558` — `AppendString(sb, Bounded(value.ToString()))`, bounded to 4096 characters
  (`MaxToStringChars`, `:64`, applied in `Bounded`, `:613-621`). Quoted and escaped. Correct.
- Enums are handled *before* `Type.GetTypeCode` (`:447-455`) — the trap the comment describes is real
  (`GetTypeCode` returns the underlying integral code for an enum, which would have emitted an unquoted
  name) and it is correctly avoided. `char` is emitted as a quoted string (`:466-468`).
- Row shape: `BuildRow` (`:311-326`) always emits `{"ts":"...","seq":N,"kind":"..."` and lets
  `AppendPayload` prefix further fields with `,`; a null or over-deep payload contributes nothing, still
  valid JSON. Rows are terminated with a single `\n` (`:332`), no BOM. The seven documented kinds
  (`session|checkpoint|card_played|power_applied|relic_triggered|turn|error`) are all producible.
- `ts` is `DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", InvariantCulture)` (`:314-315`) —
  matches the `DEVELOP.md` format contract.
- **Cosmetic deviation from `DEVELOP.md`:** the doc's example `card_played` row nests turn/energy/hand under
  `"combat"`; the implementation emits them flat (`CardPlayedCheck.cs:65-70`). The documented *fields*
  exist, only the nesting in the illustrative example differs.

## 5. No `C:` writes / no game-install writes — PASS

- Default output directory is `G:\omp works\.tmp\smokelog` (`SmokeLog.cs:51`, `DefaultDir`), used when
  `SMOKELOG_DIR` is unset or whitespace (`:107-108`). `SMOKELOG_DIR` is used verbatim, so a user *could*
  point it at `C:` deliberately — that is explicit configuration, not a code path. The only file system
  operations in the entire mod are `Directory.CreateDirectory(dir)` (`:110`) and
  `new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read)` (`:118`) with
  `path = Path.Combine(dir, sessionId + ".jsonl")` (`:115`). A grep over `mod/SmokeLogCode` for
  `File.|FileStream|StreamWriter|Directory.|Path.|FileAccess|HttpClient|Socket|Process.` returns only
  those lines plus the `StreamWriter? _writer` field. No registry, no network, no child process, no
  `Environment.Exit`.
- `Note()` (`:372-382`) writes to the game's own log via `MegaCrit.Sts2.Core.Logging.Log.Info`
  (`Log.cs:53`), whose printer is console-only (`ConsoleLogPrinter.cs:16-25` uses `GD.Print`/`GD.PrintErr`);
  no file is opened by the mod for it.
- The `.csproj` has **no** deploy target: grep over `mod/` for `<Target|<Copy|Exec |CopyToModsFolderOnBuild|GodotPublish|AfterBuild|PostBuild`
  matches only `<Target Name="CheckDependencyPaths">` (`SmokeLog.csproj:60-64`), which merely raises an
  error when `$(Sts2DataDir)` is missing, and the explanatory comment at `:25-28` ("this csproj never
  deploys"). `Sts2PathDiscovery.props:33` defines `$(ModsPath)` but nothing consumes it. Build output is
  pinned under `G:\omp works\.tmp\smokelog-build\` (`Directory.Build.props:20-23`) and the NuGet caches
  under `G:\omp works\Sts\.nuget\packages` (`NuGet.config:8-9`); `GodotPath` is forced empty
  (`Directory.Build.props:35`) so the upstream `C:/megadot/...` export path is never read.
- The only interaction with a game install is a **read** of `$(Sts2DataDir)/sts2.dll` and `0Harmony.dll`
  as build references with `Private=false` (`SmokeLog.csproj:34-46`), resolved to `E:/Slay the Spire 2`
  (`Sts2PathDiscovery.props:29`). No copy-back exists.
- The runtime output directory `G:\omp works\.tmp\smokelog` does not exist yet, which is consistent with
  the mod never having been launched. `E:\sts2smokeA\mods` contains only `Clawd`, `DirectConnectIP`,
  `STS2-RitsuLib`, `BaseLib` — SmokeLog is not deployed.

## 6. No gameplay content registered; `affects_gameplay: false` — PASS

- Manifest (`mod/SmokeLog.json`): `id/name "SmokeLog"`, `author "omp"`, `version "0.1.0"`,
  `min_game_version "0.111.0"`, `has_pck false`, `has_dll true`, `dependencies []`,
  `affects_gameplay false`. Field names match `ModManifest`'s `JsonPropertyName` set
  (`ModManifest.cs:16-46`).
- No content registration exists anywhere in the mod: grep over `mod/` for
  `ModelDb|RegisterModel|RegisterRelic|RegisterCard|CustomCard|CustomRelic|CustomPotion|Localization|AdditionalFiles|.pck`
  returns only the csproj's `NoWarn` comment (`SmokeLog.csproj:17-20`) and a `CardModel` type reference in
  a doc comment. There is no `AdditionalFiles`/localization item, no `.pck` (`has_pck: false` is accurate),
  and the only `ItemGroup` entries are the `0Harmony`/`sts2` references, the analyzer packages and
  `<None Include="SmokeLog.json">` (`SmokeLog.csproj:47-59`).
- `affects_gameplay: false` is accurate for what the flag governs. `ModManager` uses it only to classify
  mods for multiplayer: `GetGameplayRelevantModNameList` / `GetNonGameplayRelevantModNameList`
  (`ModManager.cs:986-1008`) feed `PeerVersionInfo.gameplayAffectingMods` / `.otherMods`
  (`PeerVersionInfo.cs:57-58`), which drive handshake mismatch reporting (`HandshakeManager.cs:107-134`,
  `ConnectionFailureExtraInfo.cs:22-34`, `NetErrorInfo.cs:283-286`) and the model-ID hash / sort
  (`ContentSorter.cs:73-83`, `ModelIdSerializationCache.cs:88-101`). Since SmokeLog registers no models and
  installs only postfix readers, classifying it as non-gameplay-affecting is correct; the flag is not a
  promise of bit-identical execution (an observer does add latency and the energy-cost hook re-dispatch
  noted in item 1), and the engine does not treat it as one.
- `min_game_version: "0.111.0"` is parseable by `SemanticVersion.TryFromString` (`ModManager.cs:660`) and
  equals the local install's version `v0.111.0` (`E:\sts2smokeA\release_info.json`), so the
  `_gameVersion.CompareTo(version2) >= 0` gate (`ModManager.cs:666`) passes.
- The five observer classes bind to engine methods and are installed through a `Harmony` instance created
  only when the mod is enabled (`MainFile.cs:44`), so with `SMOKELOG_OFF=1` there are literally zero
  patches (`MainFile.cs:37-41` returns before `new Harmony(...)`).

## 7. DEVELOP.md acceptance checklist

`DEVELOP.md` "验收" section, item by item:

| Checklist item | Verdict | Basis |
| --- | --- | --- |
| `dotnet build` 0 错 | **met** | Main session reports 0 errors, 0 warnings; artifact present at `G:\omp works\.tmp\smokelog-build\bin\Release\` (`.dll` 33.5 KB, `.pdb`, `.deps.json`). Not re-run by this review. |
| 部署到 `E:\sts2smokeA\mods\SmokeLog\` 后，游戏启动不崩 | **NOT MET (not attempted)** | `E:\sts2smokeA\mods` contains only `Clawd`, `DirectConnectIP`, `STS2-RitsuLib`, `BaseLib`. Nothing was deployed; the requirement is unsatisfied rather than unverifiable. |
| 启动后 `G:\omp works\.tmp\smokelog\*.jsonl` 出现 `session` 行 | **cannot-verify-statically** | Code path is correct (`MainFile.cs:64` writes `{"event":"mod_init"}` unconditionally after a successful `Init`, and `session` is an immediate-flush kind), but `G:\omp works\.tmp\smokelog` does not exist yet — no file has ever been produced. |
| 打一场战斗后，`card_played` 行数量 == 打出的牌数 | **cannot-verify-statically** | Logic is right (one row per `CombatHistory.CardPlayFinished` call, `CardModel.cs:1961`, once per completed play). Note for the checker: a Replay card produces one row *per play*, so compare against plays, not distinct cards — `play_index`/`play_count` disambiguate. |
| `SMOKELOG_OFF=1` 时无文件写入、无 patch 安装 | **met** | `SmokeLog.Init` returns before `Directory.CreateDirectory`/`FileStream` when `SMOKELOG_OFF` is exactly `"1"` (ordinal) (`SmokeLog.cs:99-104`); `MainFile.Initialize` returns before creating the Harmony instance (`MainFile.cs:37-41`). Verified statically; a launch would confirm the env var is visible to the process. |
| 日志文件可被 `python -c "import json;[json.loads(l) for l in open(p)]"` 逐行解析 | **cannot-verify-statically** | No file exists to parse. Hand analysis (item 4) says every emitted row is valid JSON for the field types the five observers produce; the only invalid-output hole is the `double`/`float` `NaN`/`Infinity` case, unreachable from those observers. |

`DEVELOP.md` hard constraints (硬约束 1-7):

1. 零 gameplay 影响 — **met** (item 1).
2. 有界 (50000 行 + 一行 truncation + 停止) — **met** (item 3).
3. 不阻塞主线程 — **met**: no blocking call exists; writes are buffered with a 10-row flush and immediate
   flush for `session`/`error`.
4. 线程安全（所有写入走一个 lock）— **met** (item 3).
5. 失败可诊断 — **met**: every failure produces a `{"kind":"error"}` row where writable plus a
   `[SmokeLog] ...` line in the game log (`ReportFailure`, `:354-367`; `Note`, `:372-382`).
6. 不写 C: — **met by default** (item 5); `SMOKELOG_DIR` is an explicit user override.
7. 无依赖（仅 sts2.dll + 0Harmony）— **met**: `SmokeLog.deps.json` lists only `SmokeLog.dll` as the
   runtime asset; `sts2` and `0Harmony` are referenced with `Private=false` and are not copied.

`DEVELOP.md` "关键 API" section: `SmokeLog.Mark(string, object?)`, `SmokeLog.Assert(string, object?, object?, string?)`,
`SmokeLog.SessionStart(string, int, string)` all exist as public static methods on the facade
(`Api/SmokeApi.cs:20-90`), plus an extra `Event(string, object?)`. `Mark`/`Assert` produce the
`checkpoint` kind with `pass` present only for `Assert` (`SmokeLog.cs:198-208`), matching the log-format
contract.

`DEVELOP.md` "Harmony 自动钩子" section lists four targets; three were deliberately replaced
(`CardModel.OnPlayWrapper` → `CombatHistory.CardPlayFinished`, `PowerCmd.Apply` → `Creature.InvokePowerModified`,
turn boundary → `PlayerCombatState.Phase` setter) because the documented ones are `async Task` (or, for
`PowerCmd.Apply<T>`, an open generic Harmony cannot bind — `PowerCmd.cs:36`, `:71`, `:105` all return
`Task`/`async Task`). The reasons are recorded in the source doc comments and the worker report. The
checklist does not test hook identity, so this is a documented design deviation, not an acceptance failure —
but it is a deviation from the written contract and should be reflected in `DEVELOP.md` when it is next
touched.

## Defects found

| Severity | Location | Defect |
| --- | --- | --- |
| Medium (latent) | `mod/SmokeLogCode/SmokeLog.cs:482-487` | `double`/`float` values are emitted with `ToString("R")` and no `IsFinite` guard, so `NaN`/`Infinity`/`-Infinity` would be written as bare tokens and make the line unparseable. Not reachable from the five shipped observers; reachable via the public `SmokeApi` facade. Fix: emit those three as quoted strings. |
| Low (documented) | `mod/SmokeLogCode/Checks/PowerAppliedCheck.cs:41-51` | No `amount > 0` filter, so duration tick-downs appear as `power_applied` rows with negative `amount`. Documented in the class doc (`:22-25`) and inherent to the chosen funnel; consumers must filter. |
| Low (documented) | `mod/SmokeLogCode/Checks/RelicTriggeredCheck.cs:39-64` | `relic_triggered` means "the relic flashed"; shop/reward/card-select previews also flash relics (`NMerchantCard.cs:183`, `NCardRewardSelectionScreen.cs:297`, `CardCmd.cs:895`, …), so rows are not proof of a gameplay trigger. Documented in the class doc (`:28-36`). |
| Info | `mod/SmokeLogCode/Checks/CardPlayedCheck.cs:66` | `card.EnergyCost.GetResolved()` re-dispatches the engine's energy-cost hook chain from inside the observer. Read-only in every implementation sampled; flagged for awareness. |
| Info | `mod/SmokeLogCode/SmokeLog.cs:296-306` + `:247` | In a session that hits the 50000-row cap, `Shutdown`'s final `mod_shutdown` row is suppressed by the cap (the truncation row already exists). Cosmetic. |
| Info | `mod/SmokeLogCode/Checks/TurnCheck.cs:31-35` | A postfix on a setter runs even when the assignment is a no-op; only a repeated `Play`-to-`Play` set would duplicate a row, and no engine path does that. |
| Doc | `DEVELOP.md` 日志格式 example | The example `card_played` row nests `turn`/`energy`/`hand` under `"combat"`; the implementation emits them flat. Fields match, nesting does not. |

## Artifact freshness

Every `.cs` under `mod/SmokeLogCode/` and every build file is listed at the same coarse mtime ("2h ago") as
`G:\omp works\.tmp\smokelog-build\bin\Release\SmokeLog.dll` (33.5 KB) and `SmokeLog.pdb`. The directory
listing granularity is too coarse to prove the DLL postdates the post-build flush change that the worker
report describes, so **freshness is not independently established here**; the main session states the
build was verified with 0 errors / 0 warnings. If that build predates the `AppendAndFlush(row, kind)` change
(`SmokeLog.cs:329-338`), the artifact is stale and must be rebuilt before any launch.

## What only a real launch can verify

1. That each of the five `[HarmonyPatch]` classes actually **binds** at runtime (a bind failure is caught
   per class in `MainFile.cs:53-62` and surfaces as a `hook install failed: <Class> -> <Exception>` error
   row, not as a crash). Compilation is not evidence of binding.
2. That `NGame._ExitTree` fires on this build's normal quit path, and that the resulting
   `{"kind":"session","event":"mod_shutdown"}` row appears — i.e. the buffered tail is flushed.
3. That `G:\omp works\.tmp\smokelog\<yyyyMMdd-HHmmss>-<pid>.jsonl` is created on first launch and that the
   first line is the `mod_init` session row *already on disk* (the immediate-flush fix).
4. That `SMOKELOG_DIR` is honoured and `SMOKELOG_OFF=1` really suppresses both the file and the patches
   (statically true; needs an env-var-carrying launch to confirm end to end).
5. Real row quality: how many `card_played` rows a fight produces versus cards played (including Replay
   cards), how much `power_applied` noise the negative tick-downs add, and how many `relic_triggered` rows
   are shop/reward/card-select previews rather than triggers.
6. That `PlayerCombatState.Phase = PlayerTurnPhase.Play` is reached exactly once per player turn on the
   live turn loop (extra turns, multiplayer setup, and any pause path).
7. That a full session's JSONL parses line by line with `json.loads` (the acceptance check), and that no
   line is produced after the 50000-row cap other than the single truncation row.
8. That the observer's added latency is acceptable in practice — in particular the extra energy-cost hook
   dispatch from `CardPlayedCheck`.
