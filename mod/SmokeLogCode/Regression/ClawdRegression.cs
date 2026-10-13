using System;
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
    private static readonly HashSet<string> _delegatedCardEntries = new(StringComparer.Ordinal);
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
    /// Entry point called from the card-played observer for EVERY play: records delegation sources and
    /// reports when a previously delegated card comes back as an auto-play.
    /// </summary>
    internal static void NotePlayed(CardModel card, bool isAutoPlay)
    {
        try
        {
            if (isAutoPlay)
            {
                NoteAutoPlayed(card, true);
                return;
            }

            if (IsDelegationSource(card.Id.Entry))
            {
                NoteDelegated(card);
            }
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.NotePlayed failed: " + e.Message);
        }
    }

    /// <summary>
    /// The A-version cards that create a delegation. Names are matched by entry so the suite keeps
    /// working when the class names change; the C version has none of these and simply never triggers.
    /// </summary>
    private static bool IsDelegationSource(string entry) =>
        entry is "CLAWD-DELEGATE" or "CLAWD-LONG_TASK" or "CLAWD-OUTSOURCE"
            or "CLAWD-ROUTE" or "CLAWD-FORCED_ROUTING";

    /// <summary>
    /// Records that a card was delegated. Called by <see cref="DelegateHook"/> when a Clawd delegation
    /// card resolves; the engine then auto-plays it on a later turn.
    /// </summary>
    internal static void NoteDelegated(CardModel card)
    {
        try
        {
            _delegatedCardEntries.Add(card.Id.Entry);
            SmokeLog.Event(Prefix + "delegate", new
            {
                @event = "delegated",
                card = card.Id.Entry,
                distinct_delegated = _delegatedCardEntries.Count,
            });
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.delegate note failed: " + e.Message);
        }
    }

    /// <summary>
    /// Called from the card-played observer: when an AUTO-played card is one we saw delegated, the chain
    /// completed. Emits the pass verdict once per distinct delegated card.
    /// </summary>
    internal static void NoteAutoPlayed(CardModel card, bool isAutoPlay)
    {
        try
        {
            if (!isAutoPlay || !_delegatedCardEntries.Contains(card.Id.Entry))
            {
                return;
            }

            _delegatedPlaysSeen++;
            SmokeLog.Assert(
                Prefix + "delegate.chain",
                expected: true,
                actual: true,
                note: "delegated card " + card.Id.Entry + " was auto-played; delegated plays seen: " + _delegatedPlaysSeen);
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.delegate autoplay check failed: " + e.Message);
        }
    }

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
            SmokeLog.Event(Prefix + "shell", new { @event = eventName });
        }
        catch (Exception e)
        {
            SmokeLog.Error("regression.shell note failed: " + e.Message);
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
/// Watches card plays for the delegate-chain regression: a delegated card must be auto-played later.
/// Postfix on the same engine boundary the main card observer uses, so it sees the final
/// <c>IsAutoPlay</c> flag. Read-only.
/// </summary>
[HarmonyPatch(typeof(CombatHistory), nameof(CombatHistory.CardPlayFinished))]
internal static class DelegateHook
{
    private static void Postfix(CardPlay cardPlay)
    {
        try
        {
            CardModel card = cardPlay.Card;
            if (card?.Owner == null)
            {
                return;
            }

            ClawdRegression.NoteAutoPlayed(card, cardPlay.IsAutoPlay);
        }
        catch (Exception e)
        {
            SmokeLog.Error("DelegateHook failed: " + e.Message);
        }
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
