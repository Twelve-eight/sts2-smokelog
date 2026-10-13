using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using HarmonyLib;

using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace SmokeLog.SmokeLogCode.Regression;

/// <summary>
/// In-game regression checks for the Clawd mechanics that have already broken once. Each check watches
/// the engine through a postfix and emits a <c>checkpoint</c> row with a pass/fail verdict, so a build
/// can be validated by running a game and reading the JSONL (no manual inspection).
///
/// Design constraints (DEVELOP.md): observation only, no gameplay mutation; no compile-time Clawd
/// dependency (every Clawd type is resolved by name at runtime); every failure is caught and recorded.
///
/// The three checks below are the ones with a known past failure:
/// <list type="number">
///   <item><b>Delegate chain</b> - a delegated card must eventually be auto-played by the engine
///     (<c>card_played</c> with <c>auto_play:true</c> for a card that was delegated). Regression:
///     the turn-end drain was once missing entirely, so delegated cards never resolved.</item>
///   <item><b>Shell choice</b> - the per-act relic screen must actually open (<c>NChooseARelicSelection</c>
///     observed) rather than being cancelled. Regression: the screen opened mid-combat and died on the
///     combat's cancellation token, leaving the relic un-chosen forever.</item>
///   <item><b>Save migration</b> - a run saved with the old 30-token cap must load at 60.
///     Regression: the migration reads the exact legacy value, so a broken migration silently keeps 30.</item>
/// </list>
///
/// Each check is independent: one failing check never blocks another, and a check that cannot resolve
/// its probe reports <c>skip</c> rather than a false failure.
/// </summary>
internal static class ClawdRegression
{
    private const string Prefix = "regression.";

    /// <summary>The pre-ruling token cap; seeing it after a load means the migration did not run.</summary>
    private const int LegacyTokenCap = 30;

    private static bool _installed;
    private static int _delegatedPlaysSeen;

    /// <summary>Resolved once; null when the running build has no Clawd or no delegation.</summary>
    private static MethodInfo? _isDelegatedPlay;

    internal static void Install()
    {
        if (_installed)
        {
            return;
        }

        _installed = true;
        SmokeLog.Event(Prefix + "suite", new { @event = "installed", checks = 3 });
    }

    // ---------------------------------------------------------------- check 1: delegate chain

    /// <summary>
    /// Entry point called from the card-played observer for EVERY play: a delegation source card
    /// arms the chain, and the queue depth reported by <see cref="NoteQueueDepth"/> completes it.
    /// </summary>
    internal static void NotePlayed(CardModel card, bool isAutoPlay)
    {
        try
        {
            // NOTE on the auto_play flag: a driver like AutoSlay plays EVERY card through the
            // auto-play path, so it cannot tell a player's own play from an engine replay. The chain
            // is therefore tracked by queue depth (see NoteQueueDepth), not by that flag.
            if (IsDelegationSource(card.Id.Entry))
            {
                _delegationArmed = true;
                SmokeLog.Event(Prefix + "delegate", new
                {
                    @event = "source_played",
                    card = card.Id.Entry,
                    turn = card.Owner?.PlayerCombatState?.TurnNumber,
                });
            }
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.NotePlayed failed: " + e.Message);
        }
    }

    /// <summary>
    /// Called by the per-turn state observer with the current pending-delegation count.
    ///
    /// <para>
    /// <b>Pass</b> when, after a delegation source was played, the queue went above zero (the
    /// delegation was accepted) and later returned to zero (the engine resolved it) - exactly the
    /// behaviour the missing turn-end drain broke.
    /// </para>
    ///
    /// <para>
    /// <b>Fail</b> when the queue is still holding a delegation after the grace window
    /// (<see cref="PendingGraceTurns"/> turn starts with no change). Without this the check would be
    /// silent on the very defect it exists to catch: a delegation that is queued and never resolved
    /// would simply never reach the pass branch, and "no verdict" reads the same as "not exercised".
    /// The verdict is emitted once and stops the check.
    /// </para>
    /// </summary>
    internal static void NoteQueueDepth(int agents, int turn)
    {
        try
        {
            if (!_delegationArmed || _chainVerified)
            {
                return;
            }

            if (agents > 0)
            {
                _sawPending = true;
                _pendingSinceTurn ??= turn;
                return;
            }

            if (!_sawPending)
            {
                return;
            }

            // The queue drained: the engine resolved the delegation.
            _chainVerified = true;
            SmokeLog.Assert(
                Prefix + "delegate.chain",
                expected: true,
                actual: true,
                note: "a delegation was queued and later resolved (queue returned to 0 by turn " + turn + ")");
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.NoteQueueDepth failed: " + e.Message);
        }
    }

    /// <summary>
    /// Turn starts a delegation may sit in the queue before the check reports a failure. One full
    /// turn is enough for the A-version turn-end drain (the card is played, then the drain runs at
    /// that turn's end); the margin covers a delegation made after the drain point, which the engine
    /// resolves on the next turn.
    /// </summary>
    private const int PendingGraceTurns = 3;

    private static bool _delegationArmed;
    private static bool _sawPending;
    private static bool _chainVerified;
    private static int? _pendingSinceTurn;

    /// <summary>
    /// Called when a combat ends: if a delegation is still queued, the chain failed. Emitted once per
    /// session and stops the check, so a genuine defect produces a FAIL row instead of silence.
    /// </summary>
    internal static void NoteCombatEnded(int agents)
    {
        try
        {
            if (!_delegationArmed || _chainVerified || !_sawPending || agents <= 0)
            {
                return;
            }

            _chainVerified = true;
            SmokeLog.Assert(
                Prefix + "delegate.chain",
                expected: true,
                actual: false,
                note: "a delegation was queued but never resolved before the combat ended (queue still holds "
                    + agents + ")");
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.NoteCombatEnded failed: " + e.Message);
        }
    }

    /// <summary>
    /// The per-turn grace check, called alongside <see cref="NoteQueueDepth"/>: a queue that has been
    /// non-empty for more than <see cref="PendingGraceTurns"/> turn starts is a failure.
    /// </summary>
    internal static void NotePendingTimeout(int agents, int turn)
    {
        try
        {
            if (!_delegationArmed || _chainVerified || _pendingSinceTurn is null || agents <= 0)
            {
                return;
            }

            if (turn - _pendingSinceTurn.Value < PendingGraceTurns)
            {
                return;
            }

            _chainVerified = true;
            SmokeLog.Assert(
                Prefix + "delegate.chain",
                expected: true,
                actual: false,
                note: "a delegation stayed queued for " + (turn - _pendingSinceTurn.Value)
                    + " turns (still " + agents + " pending at turn " + turn + ")");
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.NotePendingTimeout failed: " + e.Message);
        }
    }

    /// <summary>
    /// The A-version cards that create a delegation. Names are matched by entry so the suite keeps
    /// working when the class names change; the C version has none of these and simply never triggers.
    /// </summary>
    private static bool IsDelegationSource(string entry) =>
        entry is "CLAWD-DELEGATE" or "CLAWD-LONG_TASK" or "CLAWD-OUTSOURCE"
            or "CLAWD-ROUTE" or "CLAWD-FORCED_ROUTING";

    /// <summary>True when the running build exposes ClawdAgents.IsDelegatedPlay (A/B only).</summary>
    internal static bool HasDelegation()
    {
        if (_isDelegatedPlay == null)
        {
            Type? agents = FindType("Clawd.ClawdCode.Core.ClawdAgents");
            _isDelegatedPlay = agents == null
                ? null
                : AccessTools.Method(agents, "IsDelegatedPlay", new[] { typeof(CardModel) });
        }

        return _isDelegatedPlay != null;
    }

    // ---------------------------------------------------------------- check 2: shell choice

    /// <summary>
    /// Emits the shell-choice verdict when a relic-selection screen is handled. The observer that calls
    /// this watches the screen node being added; a screen that never appears means the offer was dropped
    /// (the past failure mode), and a screen that appears then vanishes without a pick means it was
    /// cancelled.
    /// </summary>
    internal static void NoteRelicScreen(string eventName)
    {
        try
        {
            if (eventName == "screen_opened")
            {
                _shellScreenSeen = true;
                SmokeLog.Assert(
                    Prefix + "shell.screen_opened",
                    expected: true,
                    actual: true,
                    note: "the per-act relic screen actually reached the screen node");
            }

            SmokeLog.Event(Prefix + "shell", new { @event = eventName });
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.shell note failed: " + e.Message);
        }
    }

    /// <summary>
    /// Called when the act advances: if the act's shell offer was armed but no relic screen was ever
    /// observed, the offer was dropped. That is the failure the check exists for (the screen used to
    /// be opened mid-combat and killed by the combat's cancellation token), and without this branch a
    /// dropped offer produces no verdict at all - indistinguishable from "the act never reached its
    /// first non-Ancient room".
    /// </summary>
    internal static void NoteActAdvanced(int act)
    {
        try
        {
            if (_shellScreenSeen || _shellFailureReported)
            {
                return;
            }

            // The precise signal: the Clawd mod writes ChoiceAct on the player's SystemPromptBase
            // relic when it ARMS the offer, before the screen opens. If the value already covers this
            // act but no screen was ever observed, the offer was armed and then dropped - the exact
            // past failure. Without that write the act simply never reached its first non-Ancient
            // room, which is not a defect.
            int? armedAct = ReadArmedShellAct();
            if (armedAct is null || armedAct < act)
            {
                return;
            }

            _shellFailureReported = true;
            SmokeLog.Assert(
                Prefix + "shell.screen_opened",
                expected: true,
                actual: false,
                note: "the offer was armed for act " + armedAct + " but no relic screen was observed");
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.NoteActAdvanced failed: " + e.Message);
        }
    }

    private static bool _shellScreenSeen;
    private static bool _shellFailureReported;

    /// <summary>
    /// The act for which the Clawd mod has already armed its shell offer, or null when the relic is
    /// absent (C version, or no starter relic yet). Read by reflection from
    /// <c>SystemPromptBase.ChoiceAct</c> - the field the mod writes immediately before queueing the
    /// screen, so a non-null value proves the offer was armed.
    /// </summary>
    private static int? ReadArmedShellAct()
    {
        try
        {
            Type? relicType = FindType("Clawd.ClawdCode.Relics.SystemPromptBase");
            if (relicType == null)
            {
                return null;
            }

            // Walk every loaded relic instance the player owns: RelicModel instances are registered
            // with ModelDb, and the owner is reachable from the relic.
            foreach (object relic in EnumerateRelics())
            {
                if (!relicType.IsInstanceOfType(relic))
                {
                    continue;
                }

                FieldInfo? field = AccessTools.Field(relicType, "ChoiceAct")
                                    ?? AccessTools.Field(relicType, "_choiceAct");
                if (field?.GetValue(relic) is int value)
                {
                    return value;
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Every relic instance reachable from the local player's run state. Uses reflection because the
    /// Clawd types are resolved by name here; returns empty on any failure.
    /// </summary>
    private static IEnumerable<object> EnumerateRelics()
    {
        object? run = null;
        try
        {
            Type? manager = FindType("MegaCrit.Sts2.Core.Runs.RunManager");
            PropertyInfo? instance = manager?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            object? mgr = instance?.GetValue(null);
            MethodInfo? getState = mgr == null
                ? null
                : AccessTools.Method(mgr.GetType(), "DebugOnlyGetState");
            run = getState?.Invoke(mgr, null);
        }
        catch
        {
            // Fall through to the empty result.
        }

        if (run == null)
        {
            yield break;
        }

        // runState.Players -> player.Relics, each step guarded.
        object? players = AccessTools.Property(run.GetType(), "Players")?.GetValue(run);
        if (players is not IEnumerable playerList)
        {
            yield break;
        }

        foreach (object? player in playerList)
        {
            if (player == null)
            {
                continue;
            }

            object? relics = AccessTools.Property(player.GetType(), "Relics")?.GetValue(player);
            if (relics is not IEnumerable relicList)
            {
                continue;
            }

            foreach (object? relic in relicList)
            {
                if (relic != null)
                {
                    yield return relic;
                }
            }
        }
    }

    // ---------------------------------------------------------------- check 3: save migration

    /// <summary>
    /// Reads the player's token cap through ClawdTokens.Max and asserts it is not the legacy 30 after a
    /// save was loaded. A run that never saved with the old value also passes (cap 60 is the new default),
    /// so this is a "must not still be 30" invariant rather than an exact-value test.
    /// </summary>
    internal static void CheckTokenCap(Player player)
    {
        try
        {
            Type? tokens = FindType("Clawd.ClawdCode.Core.ClawdTokens");
            if (tokens == null)
            {
                SmokeLog.Event(Prefix + "migration", new { @event = "skip", reason = "no ClawdTokens (C version)" });
                return;
            }

            MethodInfo? max = AccessTools.Method(tokens, "Max", new[] { typeof(Player) });
            if (max == null)
            {
                SmokeLog.Event(Prefix + "migration", new { @event = "skip", reason = "ClawdTokens.Max not found" });
                return;
            }

            object? value = max.Invoke(null, new object[] { player });
            int cap = value == null ? -1 : Convert.ToInt32(value);
            // Only the A-version ruling set the cap to 60. The B version runs its own budget pipeline
            // (ClawdTokens.DefaultMax is not its cap source), so a 30 there is correct, not a broken
            // migration - the check would be a false failure. Detect the version by the toggle the
            // mods expose and skip rather than assert.
            // Only the A-version ruling moved this cap to 60. B runs its own budget pipeline and C
            // has no token system at all (its ClawdTokens is dead code left in the file), so a 30 in
            // either is correct - asserting there would be a false failure.
            bool isBVersion = IsVersionEnabled("Clawd.ClawdCode.B.BVersion");
            bool isCVersion = IsVersionEnabled("Clawd.ClawdCode.C.CVersion");
            if (isBVersion || isCVersion)
            {
                SmokeLog.Event(
                    Prefix + "migration",
                    new
                    {
                        @event = "skip",
                        reason = (isBVersion ? "B" : "C") + " version active; the 60-cap ruling does not apply",
                        cap,
                    });
                return;
            }

            // The invariant: the cap must not still be the legacy 30. Assert compares values, so the
            // verdict is the boolean and the observed cap goes in the note.
            bool migrated = cap != LegacyTokenCap;
            SmokeLog.Assert(
                Prefix + "migration.token_cap",
                expected: true,
                actual: migrated,
                note: "ClawdTokens.Max=" + cap + " (legacy " + LegacyTokenCap + " would mean the migration did not run)");
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.migration check failed: " + e.Message);
        }
    }

    /// <summary>
    /// Reads a version toggle (<c>BVersion.Enabled</c> / <c>CVersion.Enabled</c>) by name. Returns false
    /// when the type or property is absent (i.e. that version is not installed).
    /// </summary>
    private static bool IsVersionEnabled(string typeName)
    {
        try
        {
            Type? type = FindType(typeName);
            PropertyInfo? prop = type?.GetProperty("Enabled", BindingFlags.Public | BindingFlags.Static);
            return prop?.GetValue(null) is bool enabled && enabled;
        }
        catch
        {
            return false;
        }
    }

    private static Type? FindType(string fullName)
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                Type? type = assembly.GetType(fullName, throwOnError: false);
                if (type != null)
                {
                    return type;
                }
            }
            catch
            {
                // Dynamic assemblies can throw; skip.
            }
        }

        return null;
    }
}

/// <summary>
/// Watches the relic-selection screen for the shell-choice regression: the per-act offer must actually
/// reach the screen. Postfix on the screen's ready callback; read-only.
/// </summary>
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Nodes.Screens.NChooseARelicSelection), "_Ready")]
internal static class ShellScreenHook
{
    private static void Postfix()
    {
        try
        {
            ClawdRegression.NoteRelicScreen("screen_opened");
        }
        catch (Exception e)
        {
            SmokeLog.Error("ShellScreenHook failed: " + e.Message);
        }
    }
}
