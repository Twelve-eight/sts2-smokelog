using System;

using HarmonyLib;

using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;

namespace SmokeLog.SmokeLogCode.Checks;

/// <summary>
/// Hook: <see cref="Creature.InvokePowerModified"/> - records one "power_applied" row per power amount change.
///
/// Why this target and not PowerCmd.Apply (ticket deviation, verified against the decompile):
/// both <c>PowerCmd.Apply&lt;T&gt;(PlayerChoiceContext, Creature, decimal, Creature?, CardModel?, bool)</c> and
/// the non-generic <c>PowerCmd.Apply(PlayerChoiceContext, PowerModel, Creature, decimal, Creature?, CardModel?, bool)</c>
/// are <c>async Task</c>, so a Harmony postfix on them runs when the compiler-generated stub hands back its Task
/// (the first suspension point), not after the power landed. The synchronous inner path that every real amount
/// change funnels through is <c>PowerModel.SetAmount</c> -> <c>Creature.InvokePowerModified(PowerModel, int, bool)</c>,
/// which is reached from <c>PowerModel.ApplyInternal</c> (new application) and from
/// <c>PowerCmd.ModifyAmount</c> (stacking). It carries the power, the signed change and the target creature.
///
/// Known limitation (reported, not hidden): a duration tick-down such as Vulnerable/Weak decrementing at end of
/// turn travels through the same funnel, so it also produces a row - with a negative amount. A smoke test that
/// wants applications only should filter on <c>amount &gt; 0</c>. The engine exposes no per-call signal here that
/// would separate the two without patching an async method.
///
/// Observer contract: POSTFIX only. Arguments and return value are never touched; all failures are caught.
/// </summary>
[HarmonyPatch(typeof(Creature), nameof(Creature.InvokePowerModified))]
internal static class PowerAppliedCheck
{
    private static void Postfix(Creature __instance, PowerModel power, int change)
    {
        try
        {
            if (power == null)
            {
                return;
            }

            SmokeLog.Event("power_applied", new
            {
                // Type name is the cross-version-stable identifier (see DEVELOP.md: model IDs differ between
                // builds); the model entry is recorded alongside for exact matching inside one version.
                power = power.GetType().Name,
                power_id = power.Id.Entry,
                amount = (decimal)change,
                amount_total = power.Amount,
                target = __instance?.LogName,
                applier = power.Applier?.LogName,
            });
        }
        catch (Exception e)
        {
            SmokeLog.Error("power_applied observer failed: " + e.GetType().Name + ": " + e.Message);
        }
    }
}
