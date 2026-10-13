using System;

using HarmonyLib;

using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Hooks;

namespace SmokeLog.SmokeLogCode.Regression;

/// <summary>
/// Watches the end of a combat for the delegate-chain regression: a delegation that was queued and
/// still holds the queue when the fight is over is the failure mode the check exists for (the
/// A-version drain used to be missing entirely, so delegated cards never resolved). Without this
/// observer a stuck delegation would produce no verdict at all, which reads the same as
/// "not exercised".
///
/// The pending count is read from the same reflection probe the per-turn observer uses, so no Clawd
/// type is referenced at compile time.
/// </summary>
[HarmonyPatch(typeof(Hook), nameof(Hook.AfterCombatEnd))]
internal static class CombatEndHook
{
    private static void Postfix(ICombatState? combatState)
    {
        try
        {
            int pending = Checks.ClawdStateCheck.PendingAgents(combatState);
            ClawdRegression.NoteCombatEnded(pending);
        }
        catch (Exception e)
        {
            SmokeLog.Error("CombatEndHook failed: " + e.Message);
        }
    }
}
