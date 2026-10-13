# SmokeLog — deep code review (second pass)

Scope: fresh review of `sts2-smokelog` at commit `197c9ef`, deliberately covering the blind spots of the
first review (`docs/dev-reports/smokelog-REVIEW.md`, 6 PASS / 1 FAIL). The first review's single FAIL
(non-finite floats emitted as bare `NaN`/`Infinity` tokens) is **fixed in this revision** — `AppendFloating`
+ `IsFinite` are present — so it is not re-reported as open; the numeric path is instead audited below from
the angle the first review did not take (`ValuesEqual` / `Convert.ToDecimal`, focus area 4).

Method: source reading of the mod plus cross-checking against the decompiled engine at
`G:\omp works\.tmp\mpcs-sts2\src`, and against the **real run artifacts** in `G:\omp works\.tmp\smokelog\`
(6 distinct sessions + 1 duplicate archive; 3 of the 6 carry a `mod_shutdown` row). Where a claim is derived
rather than observed it is marked `[INFERENCE]`.

Reviewed revision — commit alignment:

| Artifact | Value | Consistent? |
|---|---|---|
| `.git/logs/HEAD` tip | `197c9ef5de48075bbeb6df4f9ebd2fb35550ad05` (`fix: emit non-finite floats as JSON strings`) | — |
| `.git/refs/heads/master`, `.git/COMMIT_EDITMSG` | same message | yes |
| Review target named by the ticket | `197c9ef` | yes |
| Built DLL `G:\omp works\.tmp\smokelog-build\bin\Release\SmokeLog.dll` | no sourcelink commit string embedded (no `Commit`/hash match) | not independently confirmable |
| Deployed `E:\sts2smokeA\mods\SmokeLog\SmokeLog.dll` | present; no `.pck` alongside | yes |

The build output and the deployed copy could not be tied to a commit hash by inspection (the DLL carries no
source-link commit metadata). `[INFERENCE]` Given the repo has exactly two commits and the second is the
NaN fix whose code (`AppendFloating`) **is** present in the reviewed source, the reviewed source is the tip;
the runtime evidence in `.tmp\smokelog\` was produced by *some* build of this mod and is used below only for
behavioural claims that the source also supports.

---

## Findings

### BLOCKER — none

No blocker found. Every path that runs during the unattended smoke run is wrapped, bounded, and (for the
five observers) covered by runtime evidence: 6 distinct sessions, **zero** `"kind":"error"` rows in any of
them, and 3 clean shutdowns that wrote a `mod_shutdown` row with a `rows` count matching the preceding
`seq` exactly. The other 3 sessions ended without the marker (2 killed before any event row, 1 killed after
160 rows) — which is the documented hard-kill trade-off, not a failure; see focus area 7.

### MAJOR — none confirmed

Two candidate majors were investigated to completion and both resolve to non-issues; they are recorded in
the "verified safe" section rather than as findings, with the reasoning, because a reviewer who assumes
otherwise would reach the wrong conclusion:

1. **`_ExitTree` postfix cannot deadlock the shutdown.** `GameExitCheck.Postfix` takes `SmokeLog`'s single
   `Gate` lock (`SmokeLog.cs:238`) for the duration of one `Flush()` + `Dispose()` on a local `FileStream`
   opened with `FileShare.Read` (`SmokeLog.cs:118`). No engine code runs inside that lock — the only engine
   call in the whole path is `Log.Info` in `Note`, which runs *outside* the lock
   (`SmokeLog.cs:254`). The postfix runs after `NGame._ExitTree`'s body (`ModManager.Dispose()`,
   `SteamInitializer.Uninitialize()`, `SentryService.Shutdown()` — `NGame.cs:749-756`), so nothing in the
   engine's teardown can be waiting on this lock. Confirmed empirically: `mod_shutdown` rows exist at
   `20261013-161657-17512.jsonl:794`, `20261013-163703-19352.jsonl:569`,
   `20261013-171303-19912.jsonl:945`.
2. **The single lock cannot be re-entered across postfixes in a way that deadlocks.** `lock` in C# is
   `Monitor`-based and reentrant on the same thread, and the code holds `Gate` only across pure
   serialization + `StreamWriter` calls — never across a call that could re-enter an observer. Verified by
   reading every observer body: none of them calls anything that dispatches an engine hook (details under
   focus area 2 below).

### MINOR

#### M1 — `card_played.cost` is a *re-evaluated* cost, not the cost that was actually spent

`Checks/CardPlayedCheck.cs:64` logs `cost = card.EnergyCost.GetResolved()`.
(Line 64 is inside the anonymous-type initializer passed to `SmokeLog.Event`; the `try` opens at `:36`.)
`CardEnergyCost.GetResolved()` (`CardEnergyCost.cs:155-162`) for a non-X card returns
`Math.Max(0, GetWithModifiers(CostModifiers.All))`, and `GetWithModifiers` (`CardEnergyCost.cs:94-124`) with
the `Global` flag re-dispatches `Hook.ModifyEnergyCostInCombat` — i.e. it runs the whole relic/power cost
hook chain **a second time**, after the card has already resolved. The engine's own record of what was spent
is `CardPlay.Resources` (`ResourceInfo.EnergyValue` / `EnergySpent`, `ResourceInfo.cs:8-25`), which the
observer receives for free as `cardPlay.Resources` and does not use.

Concrete failure scenario: a run where the cost differs between "when the card was priced" and "when the
observer re-prices it". The clearest case in-tree is X-cost: `GetResolved()` returns `CapturedXValue`
(`CardEnergyCost.cs:157-159`) which **is** the spent value, so X-cost is fine; but for a normal card the
second dispatch can see a different hook state than the first. Two live examples from the decompile:
`BrilliantScarf.TryModifyEnergyCostInCombatLate` (`BrilliantScarf.cs:57-60` → `ShouldModifyCost`,
`:113-115`) is gated on `CombatManager.Instance.IsInProgress`, and `VoidFormPower`'s late hook
(`VoidFormPower.cs:81-84` → `ShouldSkip`, `:127-152`) is gated on `card.Pile?.Type` being `Hand`/`Play` and
on `cardsPlayedThisTurn >= Amount` — both of which read *current* state, and by the time
`CardPlayFinished` fires the card has left the hand and the play has been counted. Reachable in the
unattended run: yes — any run holding Void Form or Brilliant Scarf, i.e. any long run, and the observed runs
already carry 4+ relics by mid-run (`20261013-161657-17512.jsonl:113-114` shows `NativeShell` + `BoomingConch`
flashing in one turn, and `:358-360` shows three relics in one turn).

Impact: a smoke assertion of the form `cost == N` can fail (or pass) for a reason that has nothing to do
with what the player paid. It is a diagnostic-quality defect in a *diagnostic* mod, hence minor, not major —
the row is still written and the process is unaffected. Note also that the second dispatch is **read-only**
in every implementation present in this build. A repo-wide grep for `TryModifyEnergyCostInCombat` over the
decompile finds 11 concrete overrides plus 2 test fixtures plus the 2 base virtuals
(`AbstractModel.cs:2034` early / `:2049` late, both returning `false`):

| Phase | Implementations |
|---|---|
| early | `BorrowedTimePower:21`, `CuriousPower:12`, `SpikedGauntlets:27`, `TangledPower:59` |
| late | `BrilliantScarf:57`, `CorruptionPower:17`, `FreeAttackPower:14`, `FreePowerPower:14`, `FreeSkillPower:14`, `VeilpiercerPower:18`, `VoidFormPower:81` |
| fixtures | `MockModifyEnergyCostPower:15`, `MockFreeCardsPower:13` |

I read all of them: each is a pure predicate that assigns `modifiedCost` and returns. So this is a
reporting-accuracy issue, not a gameplay-mutation issue. `[INFERENCE]` The `Mocks` fixtures are test-support
types and are not loaded in a normal run.

Suggested fix (one line): log `cardPlay.Resources.EnergyValue` (and optionally `EnergySpent`) instead of, or
alongside, `GetResolved()`.

#### M2 — `turn` rows carry no run/combat identity, so "one row per turn" is not verifiable downstream

`TurnCheck.Postfix` (`Checks/TurnCheck.cs:31-55`) emits `{event, turn, energy, hand, draw, discard, exhaust}`
with `turn = __instance.TurnNumber`. `PlayerCombatState.TurnNumber` is per-combat and resets to 1
(`PlayerCombatState.cs:37` `= 1`; `IncrementTurnNumber` at `:157-160`), and the row carries no combat id,
no `round`, and no player id. The observed log shows exactly this: `turn` goes 1,2,3 → 1,2,3 → 1,2 across
room boundaries (`20261013-163703-19352.jsonl:4,16,29,34,42,56,63,77,84,100,...`). A smoke script that asserts
"turn numbers are 1..N per fight" or "no duplicate turn rows" cannot do so from the row alone; it must infer
boundaries from the interleaved `relic_triggered`/`power_applied` rows.

Reachable in the unattended run: yes — the entire run is a sequence of combats, so every session shows it.

Impact: analysis friction, not incorrect data. The rows themselves are correct and correctly de-duplicated
(see the verified-safe item on the phase setter).

#### M3 — `relic_triggered` fires for UI-only flashes, so it cannot be read as "this relic triggered"

`Checks/RelicTriggeredCheck.cs:46-68` observes `RelicModel.Flash(IEnumerable<Creature>)`. Nine
`RelicModel.Flash` call sites exist in the engine, and **eight of them are UI affordances rather than
gameplay triggers**: `CardCmd.cs:895` (card-preview relic flash), `NCardRewardSelectionScreen.cs:297`,
`NCombatPileCardSelectScreen.cs:247`, `NSimpleCardSelectScreen.cs:232`, `NSimpleCardsViewScreen.cs:158`,
`NMerchantCard.cs:183`, `NCardTransformVfx.cs:142`, `NCardTransformShineVfx.cs:294` — all "this relic
modified the card" *previews*, reached from `DoRelicFlash`-style timers (`NMerchantCard.cs:177-186`) and
selection screens. Only `NTreasureRoomRelicCollection.cs:380` (SilverCrucible) is a gameplay path, alongside
the ~157 relic-model `Flash()` calls inside hooks.
(A tenth `\.Flash(` match, `NPlayerHand.cs:1351`, is `NHandCardHolder.Flash()` — `NHandCardHolder.cs:670` —
a different method on a UI holder, not `RelicModel.Flash`; it is listed here only to record that it was
checked and excluded.)

The file's own doc comment states this limitation honestly (`RelicTriggeredCheck.cs:33-36`), so this is a
documented limitation rather than a defect. Recording it as a finding because it *is* the difference between
"the smoke run saw a relic trigger" and "the smoke run saw a relic previewed in a shop", and the row shape
cannot distinguish them: `status` and `round` are identical in both cases.

Reachable in the unattended run: yes, and the evidence is in the log — `20261013-161657-17512.jsonl:324`
and `:390` record `MealTicket` with `"round":null`, which matches `MealTicket.AfterRoomEntered`
(`MealTicket.cs:22-28`, flashes on entering a `MerchantRoom`, i.e. out of combat). That row is genuine. The
risk is the *shop-preview* rows, which in this data set would look the same.

### NIT

#### N1 — `GetReadableProperties` applies `MaxEntriesPerCollection` to properties, not to entries

`SmokeLog.cs:667-686` breaks out of the property loop when `result.Count >= MaxEntriesPerCollection` (64).
The intent of the constant is "bounded collection", and reusing it as "bounded property count" is fine and
conservative; noting it only because the two limits are conceptually different and a future reader may
assume the property cap is independently justified. No behavioural impact: `IsMergeableObject`
(`SmokeLog.cs:659-664`) restricts reflection to this assembly's types and compiler-generated anonymous
types, and the largest DTO in the assembly (`AssertPayload`, `:798-813`) has five properties.

#### N2 — `AssertPayload.note` and `expected`/`actual` are untyped, so `Assert` can log a huge object

`SmokeLog.cs:196-210` passes caller-supplied `expected`/`actual` straight into `AppendValue`
(`:439-559`), which is bounded by `MaxDepth` (6), `MaxEntriesPerCollection` (64) and `MaxToStringChars`
(4096) per string, but **not** by a total row size. A caller passing a 64-element collection of 64-element
collections at depth 6 produces a large row. Reachable only through the public `SmokeApi` facade
(`Api/SmokeApi.cs`), which the unattended run does not call — the five observers pass only scalars and
small anonymous types. `[INFERENCE]` Worst case is still bounded by the product of the three limits, so
this cannot be an unbounded blow-up; noting for completeness.

#### N3 — `IsImmediateKind` flushes `error` rows on every write, which is a synchronous disk write inside a postfix

`SmokeLog.cs:348-352` + `:330-339`: `session` and `error` rows call `_writer.Flush()` unconditionally (`:336-339`). The
five observers' catch blocks call `SmokeLog.Error(...)` (`CardPlayedCheck.cs:77`, `PowerAppliedCheck.cs:55`,
`RelicTriggeredCheck.cs:68`, `TurnCheck.cs:53`), so a *systematically* failing observer would perform one
synchronous flush per event, on the game thread, inside the patched method. The design intent is explicit and
correct for the two intended low-volume kinds (`:341-347`), and the observed data set contains **zero**
`"kind":"error"` rows across all six sessions, so this is theoretical. Noting it because the failure mode
is self-amplifying: the thing that flushes eagerly is the thing that fires when something else is already
wrong.

---

## Focus-area walkthrough

### 1. Bounded memory / long-run behaviour / leaked handles / per-frame paths

- **Row cap is enforced on every write path.** `WriteRowLocked` (`SmokeLog.cs:290-308`) returns early once
  `_linesWritten >= MaxLinesPerSession` (50000), writing exactly one `{"kind":"error","note":"log truncated"}`
  row first (guarded by `_truncationRowWritten`, `:73`). `ReportFailure` (`:354-374`) independently checks
  `_linesWritten < MaxLinesPerSession` before writing its own row, so a failure storm cannot bypass the cap.
  Both counters live under `Gate`.
- **No per-row `StringBuilder` retention.** `BuildRow` (`:311-327`) allocates `new StringBuilder(192)` per
  row and returns a `string`; the builder is garbage after the call. Nothing caches a builder. The only
  static caches are `PropertyCache` (`ConcurrentDictionary<Type, PropertyInfo[]>`, `:67`) and it is bounded
  by the number of distinct payload types — for the five observers that is the anonymous types generated at
  their five call sites plus the four DTOs, i.e. a double-digit constant for the life of the process.
  `[INFERENCE]` Anonymous types are per-assembly singletons, so repeated calls reuse the same `Type` key.
- **No leaked file handle.** `Init` (`:90-136`) opens exactly one `FileStream`/`StreamWriter` pair per
  process (guarded by `Interlocked.Exchange(ref _initDone, 1)`, `:93-96`). `Shutdown` (`:234-266`) flushes
  and disposes it and nulls `_writer`. `_initDone` is never reset, so a second `Init` cannot open a second
  handle. On a failure inside `Shutdown` the catch block re-takes `Gate` and nulls `_writer` (`:258-261`),
  which leaks the handle but only on an already-failing shutdown. `[INFERENCE]` Not reachable in the observed
  runs: all three sessions that exited through the hook produced a clean `mod_shutdown` row; the other three
  sessions were hard-killed (see focus area 7), which never reaches this code at all.
- **No per-frame path into any observer — verified, and this is the strongest structural result of the
  review.** I searched the engine for the three callback families the observers hook and cross-referenced
  against every `_Process` override:
  - `CombatHistory.CardPlayFinished` has exactly **one** caller: `CardModel.cs:1961`, inside `OnPlayWrapper`'s
    per-play loop, after the card's effects, enchantment and affliction have resolved. Not frame-driven.
  - `Creature.InvokePowerModified` has exactly **one** caller: `PowerModel.SetAmount` (`PowerModel.cs:551`),
    itself called from `PowerCmd.ModifyAmount` (`PowerCmd.cs:241`) and `ApplyInternal` (`:570`). Not
    frame-driven.
  - `PlayerCombatState.Phase` has **five** assignment sites, all in `CombatManager`
    (`:320` in `SetPhaseForAllPlayers`, `:865`/`:868` in `RunAutoPrePlayPhase`, `:1543`/`:1553` in the turn
    loop). Not frame-driven.
  - `RelicModel.Flash` has the nine call sites listed under M3; **none** of the containing files overrides
    `_Process` or `_PhysicsProcess` — I grepped `CardCmd.cs`, `NMerchantCard.cs`,
    `NCardTransformVfx.cs`, `NCardTransformShineVfx.cs`, `NCardRewardSelectionScreen.cs`,
    `NCombatPileCardSelectScreen.cs`, `NSimpleCardSelectScreen.cs`, `NSimpleCardsViewScreen.cs`,
    `NTreasureRoomRelicCollection.cs` (plus `NPlayerHand.cs`, for the tenth `\.Flash(` hit that turned out to
    be `NHandCardHolder.Flash`) for `_Process|_PhysicsProcess` and got **zero matches** in all ten. The
    engine's 93 `_Process` hits (e.g. `NEnergyCounter.cs:244`, `NTargetingArrow.cs:198`, `NRun.cs:199`) are
    UI animation/net-polling nodes and none of them reaches a Flash.
  So: **no observer can be driven at frame rate.** The only per-frame *allocation* consequence would be
  `NEnergyCounter._Process` reading `_player.PlayerCombatState.Energy` (`NEnergyCounter.cs:246`) — a plain
  field read, no allocation, and it does not touch the mod.
- **`GameExitCheck._ExitTree` cannot block shutdown.** Analysed above under "MAJOR — none confirmed" item 1.
  One extra detail worth stating: the postfix calls `SmokeLog.Shutdown()`, which takes `Gate` and does one
  `Flush` + `Dispose`. A `Dispose` on a `FileStream` with a full OS buffer is a bounded synchronous write
  (the file is opened `FileMode.Create`, `FileAccess.Write`, `FileShare.Read`, `:118`). There is no
  `Task.Wait`, `.Result`, `Thread.Sleep` or `Mutex` anywhere in the mod — grepped, zero matches outside the
  single `lock`.
- **Post-shutdown writes are safe.** After `Shutdown` nulls `_writer`, `WriteRowLocked`'s `if (_writer == null)
  return;` (`:292-295`) makes every later observer call a no-op. So a postfix firing during teardown after
  `_ExitTree` (possible if some node's `_ExitTree` runs later) cannot throw and cannot resurrect the file.

### 2. Reentrancy

- **`lock` is reentrant, and the code does not depend on it either way.** `Gate` is held across
  `BuildRow` (pure) + `StreamWriter.Write` + conditional `Flush` (`:290-339`). No engine method is called
  while it is held. The two places that call into the engine — `Note` → `Log.Info` (`:377-387`) and
  `Describe` (`:389-392`) — are called from `ReportFailure` **after** its `lock` block exits
  (`:354-374`), and from `Shutdown` **after** its `lock` block exits (`:244-266`). So even though C# `lock`
  would tolerate a same-thread re-entry, the code is written so that no re-entry is needed.
- **Can `InvokePowerModified` fire from inside `CardPlayFinished`'s call tree?** This is the specific
  scenario in the brief, and the answer from the decompile is **no, not within the postfix**. The postfix
  (`CardPlayedCheck.cs:36-79`) reads only: `cardPlay.Card`, `card.IsMutable`, `card.Owner`,
  `owner.PlayerCombatState`, `card.Id.Entry`, `card.Type`, `card.EnergyCost.GetResolved()`,
  `cardPlay.Target?.LogName`, `combatState.TurnNumber`, `combatState.Energy`, `combatState.Hand.Cards.Count`,
  `cardPlay.PlayIndex`, `cardPlay.PlayCount`, `cardPlay.IsAutoPlay`, `card.SafeRound()`.
  The one member on that list with a *non-trivial* call tree is `GetResolved()` (see M1). It re-dispatches
  `Hook.ModifyEnergyCostInCombat` (`CardEnergyCost.cs:119`), which iterates
  `IterateCombatHookListeners` (`Hook.cs:1589-1597`), which calls each model's
  `TryModifyEnergyCostInCombat(Late)`. I read **all 13 implementations** in the decompile
  (table under M1): every one is a pure predicate that assigns `modifiedCost` and returns. None calls
  `PowerCmd`, `CreatureCmd`, `SetAmount`, or anything else that could re-enter `InvokePowerModified`.
  Therefore the lock is never held across a hook dispatch that could fire the power observer, and even if it
  were, the power observer (`PowerAppliedCheck.Postfix`, `:36-58`) is a leaf that only reads.
  `[INFERENCE]` A *third-party* mod could in principle add a cost hook with side effects; SmokeLog is
  deliberately dependency-free (`SmokeLog.csproj` references only `0Harmony` + `sts2`) but runs in the same
  process as BaseLib and Clawd. In the observed runs no error row appeared, and Clawd's own cost hooks are
  documented as pure queries in its review docs.
- **`CardPlayedCheck` cannot recursively trigger itself.** `History.CardPlayFinished` is called at
  `CardModel.cs:1961`; the postfix does not play cards, so no nesting. The engine's own recursion guard for
  the *hook* path is separate (`IterateCombatHookListeners` yields nothing while
  `IsOverOrEnding && !IsStarting`, `Hook.cs:55-58`).
- **`MergeData`/`AppendPayload` share `TryGetEntries` safely.** Both take the out-list and copy entries into
  their own container; `TryGetEntries` allocates a fresh list per call (`:709`), so there is no shared mutable
  state across the two entry points.

### 3. `TryGetEntries` / `IsMergeableObject` reflection surface

- **Godot object graphs cannot be walked.** `IsMergeableObject` (`:659-664`) requires
  `type.Assembly == typeof(SmokeLog).Assembly` **or** `[CompilerGenerated]` + `"AnonymousType"` in the name.
  `Node`, `GodotObject`, `CardModel`, `PowerModel` or any other engine type fails both tests and falls
  through to `AppendString(sb, Bounded(value.ToString()))` (`:558`). `AbstractModel` overrides `ToString` to
  `$"{Id} ({RuntimeHelpers.GetHashCode(this)})"` (`AbstractModel.cs:2462-2465`) — a cheap, non-recursive
  string, so the fallback is safe for the engine's own models too.
  One caveat, stated for completeness: `TryGetEntries` accepts **any** `IDictionary` from **any** assembly
  (`:711-728`). A caller who passes an engine dictionary would have its *entries* walked — but only to one
  level, because each value then goes through `AppendValue` → the same `IsMergeableObject` gate. The five
  observers pass anonymous types, not dictionaries.
- **Indexers are excluded.** `GetReadableProperties` (`:667-686`) filters on `property.CanRead &&
  property.GetIndexParameters().Length == 0 && property.GetMethod != null` (`:674`). So `Item[...]`-style
  indexers are never invoked. This is the exact failure mode named in the brief and it is closed.
- **Throwing property getters cannot escape.** `ReadProperty` (`:689-704`) wraps `property.GetValue`
  (`:693`) in try/catch and returns the literal string `"<getter failed: {TypeName}: {Message}>"`. That string
  then goes through `AppendString` as a normal value. All three call sites use it (`MergeData` `:182`,
  `AppendPayload` `:427`, `AppendValue` `:551`).
- **`MaxDepth` is applied on every recursive path.** The guard is the *first* statement of both recursive
  entry points: `AppendPayload` (`:402` `if (payload == null || depth > MaxDepth) return;`) and `AppendValue`
  (`:441` `if (value == null || depth > MaxDepth) { sb.Append("null"); return; }`). Every recursive descent
  increments: `:414` (payload entries), `:427` (payload properties), `:436` (payload fallback), `:505`
  (dictionary entries), `:529` (sequence items), `:551` (object properties). There is no path that recurses
  without `depth + 1`. A self-referencing object therefore terminates: at depth 7 `AppendValue` emits `null`
  and stops.
- **`MaxEntriesPerCollection` is applied on every collection path.** Dictionary: `:715-718` and `:730-733`
  both `break` at the cap. Sequence: `:518-522` breaks and appends `,"..."`. Properties: `:679-682`. Note
  the *semantics* of the sequence guard: it stops *after* emitting 64 items, so a 1e9-element lazy
  `IEnumerable` is only iterated 65 times — important, because `foreach` over an infinite generator would
  otherwise hang the game thread inside a postfix. `[INFERENCE]` A pathological `IEnumerable` whose
  `MoveNext` blocks forever is not defended against, but no engine type reachable from the five observers is
  such a sequence (they pass scalars, strings, and one bounded `List<string>` from
  `RelicTriggeredCheck.TargetNames`, `:73-92`).
- **The observers' own collections are pre-bounded.** `RelicTriggeredCheck.TargetNames` caps at `MaxTargets`
  = 8 (`:43`, `:83-86`) and null-checks `targets` (`:76-79`) and each element (`:88`
  `target?.LogName ?? "null"`). So even the one observer that iterates an engine-provided sequence
  (`IEnumerable<Creature>` from `Flash`) is bounded *before* the writer's own cap applies.

### 4. `ValuesEqual` / `Convert.ToDecimal`

`ValuesEqual` (`SmokeLog.cs:746-770`):

- Both null → `true`; exactly one null → `false` (`:748-751`). Correct.
- If both operands are numeric per `IsNumeric` (`:773-793` — all integral codes plus `Decimal`, `Double`,
  `Single`), it tries `Convert.ToDecimal(expected) == Convert.ToDecimal(actual)` inside a try/catch
  (`:757-766`).
- **`double.NaN`**: `Convert.ToDecimal(double.NaN)` throws `OverflowException`. Caught by the bare
  `catch (Exception)` at `:764`, execution falls through to the serialized comparison at `:768-770`. There,
  both sides are rendered by `AppendValue`, and `NaN` renders as the **quoted string** `"NaN"`
  (`AppendFloating`, `:565-574`). So `Assert(id, double.NaN, double.NaN)` → both sides `"NaN"` →
  ordinal equal → **`pass: true`**. Correct verdict, reached by the fallback path.
- **`double.PositiveInfinity`**: same throw, same fallback, both sides render as `"Infinity"` → `pass: true`.
  Correct.
- **Very large values**: e.g. `double.MaxValue` (≈1.8e308) throws in `Convert.ToDecimal` (decimal's range is
  ≈±7.9e28) → fallback → both sides render via `"R"` format (`:568`) → equal strings → `pass: true`.
  Correct. Same for `ulong.MaxValue` vs. a slightly different `ulong`: `Convert.ToDecimal` succeeds for
  both (ulong fits in decimal), so the numeric path is used and the comparison is exact. Correct.
- **Mixed numeric types, e.g. `int 1` vs. `double 1.0`**: `IsNumeric` is true for both, `Convert.ToDecimal`
  succeeds for both, `1m == 1.0m` → `pass: true`. This is the *intended* behaviour (the doc comment on
  `Assert`, `:190-195`, says "numerically for two numbers"). Correct.
- **Mixed numeric types where decimal conversion loses nothing but formatting differs**: e.g. `float 0.1f`
  vs. `double 0.1`. `Convert.ToDecimal((float)0.1f)` = `0.100000001490116119384765625m`;
  `Convert.ToDecimal(0.1d)` = `0.1m`. Not equal → numeric path returns `false` **without** falling through
  (the `return` is inside the `try`, `:760-761`). So `Assert(id, 0.1f, 0.1d)` reports `pass: false`. This is
  arguably the *right* answer for a bit-exact diagnostic (the two values genuinely differ), but it is a
  sharp edge worth knowing: a smoke script comparing a `float` from the game to a Python-parsed `double`
  literal will see `false`. `[INFERENCE]` The serialized fallback would also have said `false` here
  (`"0.1"` vs `"0.1"` for float vs double with `"R"`... actually both render as `0.1`, so the fallback would
  have said `true` — i.e. **the numeric path is stricter than the fallback**, and which one runs depends on
  whether `Convert.ToDecimal` throws). This asymmetry is the only genuinely surprising thing in the whole
  comparison routine. Not reachable from the five observers (they never call `Assert`); reachable from
  `SmokeApi.Assert` by a smoke script.

**Verdict on focus area 4: the throw is caught, and the verdict remains correct for every NaN/Infinity/large
case tested by reasoning.** The one asymmetry (float-vs-double near-equal decimals taking the numeric path
and reporting `false` where the fallback would report `true`) is a nit, listed as N2-adjacent behaviour
rather than a finding, because it produces a *more* conservative answer, not a wrong one.

### 5. The five observers — field null-safety and try/catch coverage

**Every observer body is inside a try/catch, and the catch is the outermost statement.** Verified line by
line:

| Observer | Patch target | try | catch | Catch action |
|---|---|---|---|---|
| `CardPlayedCheck` | `CombatHistory.CardPlayFinished(ICombatState, CardPlay)` | `:36` | `:75` | `SmokeLog.Error("card_played observer failed: ...")` `:77` |
| `PowerAppliedCheck` | `Creature.InvokePowerModified(PowerModel, int, bool)` | `:34` | `:53` | `SmokeLog.Error(...)` `:55` |
| `RelicTriggeredCheck` | `RelicModel.Flash(IEnumerable<Creature>)` | `:47` | `:66` | `SmokeLog.Error(...)` `:68` |
| `TurnCheck` | `PlayerCombatState.Phase` setter | `:33` | `:51` | `SmokeLog.Error(...)` `:53` |
| `GameExitCheck` | `NGame._ExitTree` | `:24` | `:28` | `SmokeLog.Note(...)` `:30` |

In every case the *first* statement inside the `try` is a guard, and the `SmokeLog.Event(...)` call — the
only thing that can throw a serialization exception — is inside the same `try`. `SmokeLog.Event` itself
cannot throw (`Write` → try/catch → `ReportFailure`, `:269-285`), so the observers have belt and braces.
**No exception can escape a postfix**, which is the property that matters: a throw escaping a Harmony
postfix replaces the patched method's return value and can corrupt the engine's control flow.

Null-safety of every field read, against the decompile:

- `CardPlayedCheck`:
  - `cardPlay == null` → guarded (`:38-41`). Note `CardPlay` is a class with `required` init properties
    (`CardPlay.cs:16-59`), so `Card`/`Player` are non-null by construction once constructed; the guard is
    defensive.
  - `cardPlay.Card == null` → guarded (`:43-48`), together with `!card.IsMutable` (canonical models).
  - `card.Owner` → `Player` is declared non-nullable (`CardModel.cs:334`) and its getter calls
    `AssertMutable()` (`CardModel.cs:340`) which throws `CanonicalModelException` on a canonical card — but
    the `IsMutable` guard at `:43` runs first, so that throw is unreachable.
  - `owner?.PlayerCombatState` → **correctly null-guarded** (`:50-56`). This is the field the brief flagged:
    `Player.PlayerCombatState` **is** nullable (`Player.cs:114` `public PlayerCombatState? PlayerCombatState
    { get; private set; }`). It is assigned only in `ResetCombatState()` (`Player.cs:797-800`,
    `PlayerCombatState = new PlayerCombatState(this)`), so it is null for any player that has not yet entered
    a combat; `AfterCombatEnd` (`Player.cs:836-842`) reads it as `PlayerCombatState?.AfterCombatEnd()`,
    confirming the engine itself treats it as nullable. The observer handles this with
    `owner?.PlayerCombatState` + `if (ownerCombatState == null) return;`. **Closed.**
  - `card.EnergyCost` → lazily created, never null (`CardModel.cs:379-390`).
  - `cardPlay.Target?.LogName` → `Target` is `Creature?` (`CardPlay.cs:29`); `LogName`
    (`Creature.cs:150-163`) dereferences `Monster`/`Player` only after `IsMonster`/`IsPlayer` checks, so it
    is safe on any live creature.
  - `combatState.Hand` / `.DrawPile` / `.DiscardPile` / `.ExhaustPile` → non-null auto-properties
    (`PlayerCombatState.cs:60-68`). `.Cards` → non-null `IReadOnlyList<CardModel>` (`CardPile.cs:20`).
  - `card.SafeRound(card)` (`:83-93`) wraps `card.CombatState` (nullable, `CardModel.cs:1018`) in its own
    try/catch and `?.`-chains. **Closed.**
  - `cardPlay.Resources` is **not read** — see M1.
- `PowerAppliedCheck`:
  - `power == null` → guarded (`:36-39`), even though the parameter is declared non-nullable
    (`Creature.cs:627`).
  - `power.GetType().Name` → safe. `power.Id.Entry` → `ModelId.Entry` is a non-null `string`
    (`ModelId.cs:12`). `power.Amount` → `int`, backed by `_amount` (`PowerModel.cs:187-197`).
  - `__instance?.LogName` → `__instance` is `Creature`; `?.` is defensive but `LogName` is safe.
  - `power.Applier?.LogName` → `Applier` **is** nullable (`PowerModel.cs:289`) and is `?.`-chained.
    **Closed.** (Observed `"applier":null` rows confirm this path: `20261013-163703-19352.jsonl:7`.)
  - Note `amount = (decimal)change` — an `int`-to-`decimal` widening, no precision loss.
- `RelicTriggeredCheck`:
  - `__instance == null || !__instance.IsMutable` → guarded (`:49-53`). The `IsMutable` check is essential:
    `RelicModel.Owner`'s getter calls `AssertMutable()` (`RelicModel.cs:212-216`) and its doc comment says
    Owner "will technically be null on a canonical relic model". Since the guard runs first,
    `__instance.Owner?.Character` (`:61`) is safe; the `?.` covers the residual case.
    (`RelicModel.cs:330-334`).
  - `targets` → null-checked inside `TargetNames` (`:75-79`), each element `?.`-checked (`:87`).
  - `SafeRound` (`:96-104`) → try/catch + full `?.` chain through `relic.Owner?.Creature?.CombatState?.RoundNumber`.
    **Closed.** (Observed `"round":null` rows confirm: `:324`, `:390`.)
- `TurnCheck`:
  - `__instance == null || value != PlayerTurnPhase.Play` → guarded (`:35-38`). The phase check is what
    makes the row "turn started" rather than "phase changed".
  - All piles → non-null auto-properties. `.TurnNumber`/`.Energy` → `int`. **No nullable dereference in
    the whole body.** The engine's own callers of this setter null-check `PlayerCombatState`
    (`CombatManager.cs:316-321`), so `__instance` is non-null whenever the setter runs.
- `GameExitCheck`: body is a single call inside try/catch; `SmokeLog.Shutdown` is itself
  try/catch-all (`:234-266`) and idempotent (nulls `_writer`, second call returns at `:241-244`).

**Patch-target resolution** — verified each annotation binds to a real, unambiguous member:

- `CombatHistory.CardPlayFinished` — exactly one overload (`CombatHistory.cs:43`), signature
  `(ICombatState, CardPlay)`. The postfix declares only `CardPlay` and lets Harmony bind by name; Harmony
  matches by name and type, so this resolves. `[INFERENCE]` A `Postfix` whose parameter list is a subset of
  the target's is standard Harmony and is what the first review's PASS covered.
- `Creature.InvokePowerModified` — exactly one overload (`Creature.cs:627`), 3 parameters. The postfix
  declares `(Creature __instance, PowerModel power, int change)` — subset, fine.
- `RelicModel.Flash` — **two** overloads (`RelicModel.cs:458` `Flash()` and `:463`
  `Flash(IEnumerable<Creature>)`). The annotation disambiguates with an explicit
  `new[] { typeof(IEnumerable<Creature>) }`. This is correct and necessary: patching both would double-log,
  and the parameterless overload is a one-line forwarder (`:460` calls the enumerable one), so patching
  only the enumerable overload captures every flash exactly once. The file documents this reasoning
  (`RelicTriggeredCheck.cs:21-27`). **Verified correct.**
- `PlayerCombatState.Phase` — `MethodType.Setter` on a property with a non-trivial setter
  (`PlayerCombatState.cs:44-58`). Correct.
- `NGame._ExitTree` — `public override void _ExitTree()` (`NGame.cs:749`). Correct.

**Phase-setter de-duplication (the "duplicate turn rows" candidate from the first pass):** the setter itself
is change-guarded — `if (value != _phase) { _phase = value; ... }` (`PlayerCombatState.cs:52-56`) — so
Harmony's postfix only runs when the phase actually changes. Combined with the observer's own
`value != PlayerTurnPhase.Play` filter, a `turn` row requires a genuine transition into `Play`. There are
only five assignment sites and only one of them assigns `Play` (`CombatManager.cs:868`). **No duplicate
`turn` rows per turn.** Confirmed in the log: `turn` rows are strictly monotonic within a combat
(`20261013-163703-19352.jsonl:4,16,29,34,42,56,63,...`).

### 6. Manifest / csproj correctness

- **`has_pck: false` is honest and matches the build.** `ModManager.cs:818-838` only attempts
  `ProjectSettings.LoadResourcePack` when `mod.manifest.hasPck` is true, and logs an error if the declared
  `.pck` is missing. With `has_pck: false` the engine never looks for `SmokeLog.pck` — so the absence of a
  `.pck` is correct, not a failure. `SmokeLog.csproj` has **no** Godot export / publish / pack target: the
  `Target`s are `CheckDependencyPaths` (a path assertion only, `:63-69`) plus the SDK's defaults, and the
  only `ItemGroup`s are `Reference`s to `0Harmony.dll`/`sts2.dll` (`Private=false`), the
  `Krafs.Publicizer` package, `Alchyr.Sts2.ModAnalyzers`, and `<None Include>` metadata. The
  `GodotPath` property is deliberately empty with a comment saying "SmokeLog declares has_pck=false, so no
  .pck export is expected at all" (`Directory.Build.props`). Confirmed on disk: the Release output is
  `SmokeLog.dll` + `SmokeLog.pdb` + `SmokeLog.deps.json` — **no `.pck`** — and the deployed directory
  `E:\sts2smokeA\mods\SmokeLog\` contains exactly `SmokeLog.json` + `SmokeLog.dll`, matching the sibling
  layout (other mods that *do* ship a pck, e.g. `Clawd` and `BaseLib`, have one alongside).
- **`has_dll: true` is honest** — the DLL is present and loaded (`ModManager.cs:799-810`).
- **`affects_gameplay: false` is honest.** `ModManager` splits loaded mods on this flag
  (`ModManager.cs:991-993` vs `:1005-1007`). The mod: installs only postfix observers
  (`MainFile.cs:52-71`), mutates no state (all five observers are read-only — verified above), registers no
  content (`MainFile.cs` has no model/pool registration; `DEVELOP.md:96-100` states "不做网络/上传", and the
  csproj comment notes it ships no localization tables because it registers no models), and has no UI. The
  one *write* it performs is to its own log file outside the game directory.
- **`min_game_version: "0.111.0"` matches the local install** — the first review established this against
  `E:\sts2smokeA\release_info.json`; re-verified only that the field is still `"0.111.0"`
  (`SmokeLog.json:7`) and parseable by the `SemanticVersion` gate. Not re-litigated.
- **Version string duplication is documented.** `MainFile.ModVersion = "0.1.0"` (`MainFile.cs:29`) carries
  a "keep in sync with SmokeLog.json" comment and the observed `mod_init` row agrees with the manifest
  (`20261013-163703-19352.jsonl:1` shows `"version":"0.1.0"`). Not a finding.
- **Deployment boundary holds.** `Directory.Build.props` pins `BaseOutputPath`/`OutputPath`/
  `BaseIntermediateOutputPath`/`IntermediateOutputPath` under `G:\omp works\.tmp\smokelog-build\`, and the
  csproj has no `CopyToModsFolderOnBuild`/`GodotPublish`/deploy target. Confirmed: the build wrote to
  `.tmp\smokelog-build\bin\Release\`, and the deployed copies under `E:\sts2smokeA\` /
  `E:\sts2smokeB\` were placed by an explicit step. **No path in the csproj or props writes to `C:`** —
  grepped, zero `C:\` literals; the default output dir is `G:\omp works\.tmp\smokelog`
  (`SmokeLog.cs:51`) and `SMOKELOG_DIR` can override it, per `DEVELOP.md:53-57`.

### 7. Anything else that could bite in a 3-hour unattended run

- **The 50 000-row cap gives roughly 2× headroom over the observed peak sustained rate — and reaching it
  silently drops the shutdown marker.** Measured from the run artifacts: `20261013-161657-17512.jsonl`
  wrote 793 rows over 376 s (08:16:57.041 → 08:23:13.901) ≈ 2.1 rows/s; `20261013-163703-19352.jsonl`
  568 rows over 255 s ≈ 2.2 rows/s; `20261013-171303-19912.jsonl` 944 rows over ≈450 s ≈ 2.1 rows/s. At
  ~2.2 rows/s a 3-hour run lands near **24 000 rows**, i.e. under the cap with about 2.1× headroom — so
  truncation is *unlikely* at the observed rate but well within reach if a run is denser (a longer run, a
  deck that auto-plays more, or `SMOKELOG_DIR` left on a machine that also runs a second session).
  The consequence is the part worth knowing: `Shutdown` writes its `mod_shutdown` row through
  `WriteRowLocked` (`SmokeLog.cs:248`), which returns early when `_linesWritten >= MaxLinesPerSession`
  (`:297-304`) — so **once the cap is hit, the shutdown row is never written**, and the final row of the
  session is `{"kind":"error","note":"log truncated"}`. The `rows` count is lost with it. This is designed
  behaviour for the *normal* rows (DEVELOP.md hard constraint 2, `DEVELOP.md:79`, says exactly
  "超限后写一行 error 并停止写入"), but the shutdown marker is arguably not a "normal row": a smoke script
  that asserts "the log ends with `mod_shutdown`" fails on a truncated session for a reason unrelated to
  what it was testing. Cheapest fix: let `Shutdown` bypass the cap for its single row.
- **`FileShare.Read` means the log is tail-able while the game runs** (`SmokeLog.cs:118`), which is what a
  smoke script needs. `AutoFlush = false` (`:121`) means a reader can be up to 9 rows behind on the batched
  kinds; `session`/`error` are always flushed (`:348-352`). Documented and intentional (`:56-60`); the
  two single-row session files in the table below are direct evidence that the design works.
- **Half the observed sessions never reached a clean shutdown, and the two `mod_init`-only files show the
  flush-cadence trade-off working exactly as designed.** Session inventory from `G:\omp works\.tmp\smokelog\`
  (6 distinct sessions; `C-run-archive.jsonl` is a duplicate of `...-161657-17512.jsonl` — its first four
  lines and its final `mod_shutdown` row (`rows:793`) match that file exactly — so it is not counted as an
  independent session):

  | Session file | Rows | `mod_shutdown`? |
  |---|---|---|
  | `20261013-161055-19568.jsonl` | 1 (`mod_init` only) | no |
  | `20261013-161503-6616.jsonl` | 1 (`mod_init` only) | no |
  | `20261013-161657-17512.jsonl` | 793 | yes (`rows:793`) |
  | `20261013-162521-3748.jsonl` | 160 | no |
  | `20261013-163703-19352.jsonl` | 568 | yes (`rows:568`) |
  | `20261013-171303-19912.jsonl` | 944 | yes (`rows:944`) |

  **3 of 6 sessions (50%) carry the marker.** The two single-row files are the proof that `IsImmediateKind`
  does what its doc comment claims (`SmokeLog.cs:341-347`): the game was launched and killed before 10 batched
  rows accumulated, so under pure every-10-rows batching the file would have been **empty** — but the
  `session` row survived because it is flushed unconditionally. `20261013-162521-3748.jsonl` (160 rows, last
  at seq 160, a multiple of `FlushEveryLines` = 10) is a hard kill at a clean flush boundary, so **no rows
  were lost from the persisted prefix**; its last row is a `turn` row at seq 160 with no shutdown marker
  following.
  Practical consequence for the unattended run: the presence of a `mod_shutdown` row is a reliable "this
  session exited through `_ExitTree`" signal, but **its absence is not evidence of a mod failure** — it is
  the expected outcome of a kill, a crash, or a force-quit. A smoke script must not treat the marker as
  guaranteed: at the observed rate, half the sessions did not produce one, including a 160-row session with
  substantial gameplay.
- **`SMOKELOG_OFF=1` is checked with ordinal `"1"`** (`:100`) and short-circuits before any Harmony
  instance is created (`MainFile.cs:38-42`). So the disabled path installs zero patches and opens zero files,
  matching `DEVELOP.md:92`. Verified by reading; not exercised in this data set.
- **Session filename collisions**: `yyyyMMdd-HHmmss` + `ProcessId` (`:109-113`). Two processes started in the
  same second would collide, but `FileMode.Create` truncates rather than appends, so the worst case is losing
  the earlier session — and the pid suffix makes it practically impossible. Nit-level; not listed.
- **`DateTime.Now` for the filename vs `DateTime.UtcNow` for `ts`** (`:109` vs `:317`): the filename is
  local time and the row timestamps are UTC. The observed filenames are local (16:10, 16:37, 17:13) while
  the `ts` fields are 08:xx–09:xx UTC — consistent with UTC+8. Harmless, but a script that parses the
  timestamp out of the *filename* and compares it to the in-row `ts` will see an 8-hour skew. Nit.
- **Chinese text in rows is emitted verbatim** (`AppendString`, `:632`) and the `StreamWriter` is
  UTF-8 without BOM (`:119`). Observed rows contain `"target":"克劳德"` and parse correctly. `DEVELOP.md:96`
  allows Chinese in `note`; targets/names carry it too, which is fine for UTF-8 JSON.
- **No `.pck`, no `mod_configs` write, no `C:` write, no network** — all confirmed by grep over `mod/` and
  the csproj.

---

## Verified safe — and why

1. **No per-frame code path reaches any observer.** `CardPlayFinished` has one caller
   (`CardModel.cs:1961`), `InvokePowerModified` has one caller (`PowerModel.cs:551`), `Phase` has five
   assignment sites (all in `CombatManager`), and none of the nine `RelicModel.Flash` call sites lives in a
   file that overrides `_Process`/`_PhysicsProcess` (grepped all nine containing files for both — zero
   matches).
2. **`NGame._ExitTree` cannot deadlock or block the shutdown.** The postfix runs after the engine's teardown
   body; the lock it takes is held only across one `Flush`+`Dispose` of a locally-owned stream; no engine
   call happens inside the lock; `Shutdown` is idempotent and never throws. Empirically confirmed by three
   `mod_shutdown` rows in the observed logs.
3. **No deadlock from lock reentrancy.** C# `lock` is `Monitor`-based and reentrant on the same thread, and
   in any case the mod never calls engine code while holding `Gate` — `Note`/`Describe` are invoked after
   the lock scope ends (`ReportFailure:354-374`, `Shutdown:244-266`).
4. **`InvokePowerModified` cannot fire from inside `CardPlayFinished`'s postfix call tree.** The only
   non-trivial member the postfix reads is `GetResolved()`, whose re-dispatch of
   `Hook.ModifyEnergyCostInCombat` reaches 13 implementations, all of which are pure predicates that never
   call `PowerCmd`/`SetAmount`.
5. **Reflection cannot walk a Godot object graph.** `IsMergeableObject` requires the type to be in this
   assembly or to be a compiler-generated anonymous type; everything else goes through `ToString()`, and
   `AbstractModel.ToString()` is a non-recursive one-liner.
6. **Indexers are skipped and throwing getters are caught.** `GetReadableProperties` filters
   `GetIndexParameters().Length == 0`; `ReadProperty` wraps `GetValue` in try/catch and substitutes a
   string.
7. **`MaxDepth` and `MaxEntriesPerCollection` are applied on every recursive path.** Both recursive entry
   points guard on the first statement, and every one of the six recursive descent sites passes `depth + 1`;
   both collection loops break at the cap, and the sequence loop breaks *before* consuming more than 65
   elements.
8. **`ValuesEqual` survives `NaN`, `Infinity` and out-of-decimal-range values.** `Convert.ToDecimal` throws,
   the bare `catch (Exception)` swallows it, and the serialized fallback (which quotes non-finite floats,
   the fixed first-review defect) yields the correct `pass` verdict.
9. **Every observer field read is null-safe and every observer body is inside a try/catch.** Verified field
   by field against the decompile, including the two nullable members the brief flagged
   (`Player.PlayerCombatState`, `CardModel.CombatState`) and `PowerModel.Applier`.
10. **No exception can escape a Harmony postfix.** All five postfixes wrap their entire body, and the writer
    they call is itself exception-proof.
11. **The `turn` row is emitted exactly once per genuine transition into `PlayerTurnPhase.Play`.** The phase
    setter is change-guarded (`PlayerCombatState.cs:52-56`) and the observer filters on the target value.
12. **`has_pck: false` is honest.** The csproj builds only a DLL (no export/publish/pack target), the Release
    output contains no `.pck`, the deployed directory contains no `.pck`, and the engine only looks for a
    `.pck` when the manifest asks for one.
13. **`affects_gameplay: false` is honest.** Postfix-only observers, no state mutation, no content
    registration, no UI, no networking.
14. **The writer is bounded in every dimension.** Row cap (50000) with a one-shot truncation notice, per-value
    depth cap (6), per-collection cap (64), per-string cap (4096), and a bounded property cache.
15. **Only one file handle exists per process and it is closed on shutdown.** `_initDone` prevents a second
    `Init`; `Shutdown` disposes and nulls.
16. **Writes after shutdown are no-ops, not throws.** `WriteRowLocked` returns on `_writer == null`.
17. **The five patch targets all resolve, and the ambiguous one is disambiguated correctly.** `RelicModel.Flash`
    is selected by explicit parameter type to avoid double-logging through the parameterless forwarder.
18. **No path writes to `C:` or into a game install.** Output is pinned to `G:\omp works\.tmp\` by the
    csproj/props; the default log dir is `G:\omp works\.tmp\smokelog`.
19. **`SMOKELOG_OFF=1` installs zero patches and creates zero files.** The early return precedes
    `new Harmony(...)`.
20. **The observed runtime data is consistent with all of the above.** 6 distinct sessions (+1 duplicate
    archive); **zero** `"kind":"error"` rows in any file; `seq` strictly increasing and gap-free within each
    session; every line valid JSON; 3 sessions wrote a `mod_shutdown` row whose `rows` count matches the
    preceding `seq` exactly; the other 3 ended without the marker at exactly the points a hard kill would
    produce (2 before any event row, 1 at a `FlushEveryLines` boundary).

---

## Summary

| Severity | Count | Items |
|---|---|---|
| Blocker | 0 | — |
| Major | 0 | — |
| Minor | 3 | M1 re-evaluated cost, M2 turn rows lack combat identity, M3 UI-only relic flashes |
| Nit | 3 | N1 property cap vs. collection cap, N2 unbounded `Assert` row size, N3 eager flush of `error` rows |
| Operational note | 2 | (a) 50 000-row cap suppresses the `mod_shutdown` row on a truncated session; (b) only half the observed sessions produced a shutdown marker at all |

The mod is in good shape for the unattended 3-hour run. The strongest results of this pass are the negative
ones: there is no per-frame path into any observer, the shutdown hook cannot deadlock, the reflection surface
cannot walk an engine object graph, and the comparison routine survives every numeric edge the brief named.
The three minors are reporting-accuracy issues in a diagnostic tool — they make the log *less useful*, never
the game less stable — and the two operational notes are designed behaviours whose consequences are worth
knowing before a long run: a smoke script must not require a `mod_shutdown` marker (half the observed
sessions lacked one), and it must not require one past 50 000 rows.
