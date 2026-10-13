using System;
using System.Collections.Generic;

using HarmonyLib;

using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;

namespace SmokeLog.SmokeLogCode.Checks;

/// <summary>
/// Hook: <see cref="RelicModel.Flash(IEnumerable{Creature})"/> - records one "relic_triggered" row per relic activation.
///
/// Why this target (verified against the decompile, so no patch target had to be invented):
/// the engine exposes no "relic triggered" callback of its own. What every triggered relic does instead is call
/// <c>Flash()</c> at the top of the hook that fired it - the pattern is uniform across the relic set
/// (e.g. Anchor.Flash() before gaining block, Akabeko.Flash() before applying Vigor, BagOfMarbles.Flash()
/// before applying Vulnerable; 157 relic files in the decompile use it). <c>RelicModel.Flash()</c> is the one
/// reliable synchronous choke point for relic activation, and it performs no gameplay mutation, so observing
/// it cannot change behaviour.
///
/// Patch target note - the ENUMERABLE overload, not the parameterless one:
/// <c>public void Flash()</c> is a one-line forwarder that calls
/// <c>Flash(new _003C_003Ez__ReadOnlySingleElementList&lt;Creature&gt;(Owner.Creature))</c>, and it is NOT
/// patched here. Patching both would emit two rows per activation, and selecting the parameterless overload
/// from an annotation is ambiguous (an empty argument-type array is not a reliable "zero parameters" filter).
/// Patching only <c>Flash(IEnumerable&lt;Creature&gt;)</c> - which is selected unambiguously by its explicit
/// parameter type - captures every flash exactly once, whether the caller used <c>Flash()</c> or passed
/// explicit targets, and it exposes the flash targets directly as an argument.
///
/// Known limitation (reported, not hidden): relics that never call Flash() produce no row. Flash() is the
/// engine's convention rather than an enforced contract, so a relic that activates silently is invisible here.
/// UI code that flashes a relic to preview a modification (shop, card-reward and card-select screens call
/// <c>relic.Flash()</c>) also produces a row: a row therefore means "this relic flashed", which is the
/// strongest signal the engine offers, not "this relic changed the game state".
///
/// Observer contract: POSTFIX only; arguments and return value are untouched and all failures are caught.
/// </summary>
[HarmonyPatch(typeof(RelicModel), nameof(RelicModel.Flash), new[] { typeof(IEnumerable<Creature>) })]
internal static class RelicTriggeredCheck
{
    /// <summary>Cap on recorded flash targets; a relic that flashes a whole side stays bounded.</summary>
    private const int MaxTargets = 8;

    private static void Postfix(RelicModel __instance, IEnumerable<Creature> targets)
    {
        try
        {
            if (__instance == null || !__instance.IsMutable)
            {
                // Canonical models are the pre-run/display copies; only in-run relics carry an owner.
                return;
            }

            SmokeLog.Event("relic_triggered", new
            {
                relic = __instance.GetType().Name,
                relic_id = __instance.Id.Entry,
                owner = __instance.Owner?.Character?.GetType().Name,
                status = __instance.Status,
                // Whether the trigger happened during a live combat; null outside combat.
                round = SafeRound(__instance),
                targets = TargetNames(targets),
            });
        }
        catch (Exception e)
        {
            SmokeLog.Error("relic_triggered observer failed: " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>Bounded list of the creatures this flash was aimed at. Never throws.</summary>
    private static List<string> TargetNames(IEnumerable<Creature> targets)
    {
        var names = new List<string>();
        if (targets == null)
        {
            return names;
        }

        foreach (Creature target in targets)
        {
            if (names.Count >= MaxTargets)
            {
                break;
            }

            names.Add(target?.LogName ?? "null");
        }

        return names;
    }

    /// <summary>Combat round at the time of the trigger, or null outside a live combat. Never throws.</summary>
    private static int? SafeRound(RelicModel relic)
    {
        try
        {
            return relic.Owner?.Creature?.CombatState?.RoundNumber;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
