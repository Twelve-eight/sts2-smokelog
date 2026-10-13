using System;

using HarmonyLib;

using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;

namespace SmokeLog.SmokeLogCode.Checks;

/// <summary>
/// Hook: the <see cref="PlayerCombatState.Phase"/> setter - records one "turn" row when the player's turn
/// becomes playable.
///
/// Why this target (ticket deviation, verified against the decompile):
/// <c>CombatManager.SetupPlayerTurn(CombatTurnState, Player, HookPlayerChoiceContext)</c> and
/// <c>Hook.AfterPlayerTurnStart(ICombatState, PlayerChoiceContext, Player)</c> are both <c>async Task</c>, so a
/// postfix on either fires at the stub's first suspension point rather than at turn start. The synchronous
/// boundary that means "the player may now play cards" is the phase transition in
/// <c>CombatManager.RunAutoPrePlayPhase</c>: after <c>SetupPlayerTurn</c> has completed (energy reset, hand
/// drawn, AfterPlayerTurnStart fired) the engine sets <c>Phase = PlayerTurnPhase.Play</c>. A postfix on the
/// setter therefore observes a fully set-up turn, and the pile/energy reads below are already valid.
///
/// The row is emitted only for the transition INTO <see cref="PlayerTurnPhase.Play"/>, so extra turns and
/// multi-player setups produce one row per player turn start and nothing for the other phase transitions.
///
/// Observer contract: POSTFIX only; the setter's behaviour is untouched and all failures are caught.
/// </summary>
[HarmonyPatch(typeof(PlayerCombatState), nameof(PlayerCombatState.Phase), MethodType.Setter)]
internal static class TurnCheck
{
    private static void Postfix(PlayerCombatState __instance, PlayerTurnPhase value)
    {
        try
        {
            if (__instance == null || value != PlayerTurnPhase.Play)
            {
                return;
            }

            SmokeLog.Event("turn", new
            {
                @event = "player_turn_start",
                turn = __instance.TurnNumber,
                energy = __instance.Energy,
                hand = __instance.Hand.Cards.Count,
                draw = __instance.DrawPile.Cards.Count,
                discard = __instance.DiscardPile.Cards.Count,
                exhaust = __instance.ExhaustPile.Cards.Count,
            });
        }
        catch (Exception e)
        {
            SmokeLog.Error("turn observer failed: " + e.GetType().Name + ": " + e.Message);
        }
    }
}
