using System;

using HarmonyLib;

using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace SmokeLog.SmokeLogCode.Checks;

/// <summary>
/// Hook: <see cref="CombatHistory.CardPlayFinished"/> - records one "card_played" row per resolved card play.
///
/// Why this target and not CardModel.OnPlayWrapper (ticket deviation, verified against the decompile):
/// <c>CardModel.OnPlayWrapper(PlayerChoiceContext, Creature?, bool, ResourceInfo, bool)</c> is
/// <c>async Task</c>. A Harmony postfix on an async method runs when the compiler-generated stub returns its
/// Task - i.e. at the first suspension point, before the card has resolved - so it cannot express "after a
/// card resolves" and it would also fire once per entry into the method rather than once per finished play.
/// <c>CombatHistory.CardPlayFinished(ICombatState, CardPlay)</c> is the synchronous engine call made by
/// OnPlayWrapper immediately after the card's effects, enchantment and affliction have all resolved
/// (CardModel.cs line ~1961), and it carries the exact <see cref="CardPlay"/> the row needs.
///
/// Observer contract: POSTFIX only. Arguments and return value are never touched; every failure is caught and
/// recorded by the writer, so an exception can never escape into the game's card-play path.
///
/// Guard: canonical/pre-combat models are skipped (they have no owner and no PlayerCombatState), and the row
/// is only emitted for a live combat whose card still belongs to a player in combat.
/// </summary>
[HarmonyPatch(typeof(CombatHistory), nameof(CombatHistory.CardPlayFinished))]
internal static class CardPlayedCheck
{
    private static void Postfix(CardPlay cardPlay)
    {
        try
        {
            if (cardPlay == null)
            {
                return;
            }

            CardModel? card = cardPlay.Card;
            if (card == null || !card.IsMutable)
            {
                // Canonical (non-mutable) models are the pre-combat/display copies: no owner, no combat state.
                return;
            }

            Player? owner = card.Owner;
            PlayerCombatState? ownerCombatState = owner?.PlayerCombatState;
            if (ownerCombatState == null)
            {
                // Canonical/pre-combat cards have no owner and no player combat state.
                return;
            }

            PlayerCombatState combatState = ownerCombatState;

            // Regression suite feed (see Regression/ClawdRegression.cs). Purely observational: the
            // delegating cards are recognised by name so SmokeLog keeps its no-Clawd-dependency rule.
            Regression.ClawdRegression.NotePlayed(card, cardPlay.IsAutoPlay);

            SmokeLog.Event("card_played", new
            {
                card = card.Id.Entry,
                type = card.Type,
                // The engine's own record of what this play cost. NOT card.EnergyCost.GetResolved():
                // that re-dispatches the whole cost-hook chain a second time, after the card has
                // resolved, and hooks gated on turn/pile state (Void Form, Brilliant Scarf) can then
                // answer differently than they did at play time.
                cost = cardPlay.Resources.EnergyValue,
                energy_spent = cardPlay.Resources.EnergySpent,
                target = cardPlay.Target?.LogName,
                turn = combatState.TurnNumber,
                energy = combatState.Energy,
                hand = combatState.Hand.Cards.Count,
                play_index = cardPlay.PlayIndex,
                play_count = cardPlay.PlayCount,
                auto_play = cardPlay.IsAutoPlay,
                round = SafeRound(card),
            });
        }
        catch (Exception e)
        {
            SmokeLog.Error("card_played observer failed: " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>Combat round number, or null outside a live combat. Never throws.</summary>
    private static int? SafeRound(CardModel card)
    {
        try
        {
            ICombatState? state = card.CombatState;
            return state?.RoundNumber;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
