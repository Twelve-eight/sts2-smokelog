using System;
using System.Collections;
using System.Reflection;

using HarmonyLib;

using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;

namespace SmokeLog.SmokeLogCode.Checks;

/// <summary>
/// Hook: the same <see cref="PlayerCombatState.Phase"/> setter as <see cref="TurnCheck"/>, emitting one
/// "clawd_state" row per player turn start with whatever Clawd state the installed build exposes.
///
/// Why reflection: SmokeLog has NO compile-time dependency on Clawd (DEVELOP.md: "无依赖：仅 sts2.dll +
/// 0Harmony"). The three Clawd versions are separate branches with different type names, so a typed
/// reference would tie this mod to one branch. Every probe below is by name and returns null when the
/// type/member is absent, so the same build works on A, B, C and on a game without Clawd at all.
///
/// What it reads (all optional; missing pieces are simply omitted from the row):
/// <list type="bullet">
///   <item>tokens / tokensMax - <c>Clawd.ClawdCode.Core.ClawdTokens.Get(Player)</c> and <c>.Max(Player)</c>
///     (A and B both expose these; B's value comes from its BToken pipeline).</item>
///   <item>context / contextCap - <c>ClawdCombatCore.Core.Ctx(player)</c> is not public, so the row reads
///     the HUD-visible counter instead: <c>ClawdCombatCore.Counter(player, key)</c> is also private, so
///     only the public <c>ClawdTokens</c> surface is used. Context is therefore NOT reported (flagged
///     in the report rather than guessed).</item>
///   <item>memory - <c>Clawd.ClawdCode.Core.ClawdMemory.Get(Player)</c> (A/B only).</item>
///   <item>agents / agentsCap - <c>ClawdAgents.Count(Player)</c> and <c>.Cap(Player)</c> (A/B only).</item>
///   <item>anomalies - <c>ClawdAnomalies.Get(Player)</c> (A/B only).</item>
///   <item>cFullLoad - C version: <c>Clawd.ClawdCode.C.Core.CFullLoad.Active(card)</c> needs a card, so the
///     row reports the raw hand size instead and the analyser applies the >= 7 threshold itself.</item>
/// </list>
///
/// Observer contract: POSTFIX only; nothing is mutated; every failure is caught and recorded as an
/// "error" row at most once per session (a per-turn error would flood the file).
/// </summary>
[HarmonyPatch(typeof(PlayerCombatState), nameof(PlayerCombatState.Phase), MethodType.Setter)]
internal static class ClawdStateCheck
{
    private static bool _probeFailedReported;
    private static bool _migrationChecked;

    /// <summary>The current act index (1-based), or 0 when it cannot be read.</summary>
    private static int CurrentActIndex()
    {
        try
        {
            Type? manager = FindType("MegaCrit.Sts2.Core.Runs.RunManager");
            PropertyInfo? instance = manager?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            object? mgr = instance?.GetValue(null);
            MethodInfo? getState = mgr == null ? null : AccessTools.Method(mgr.GetType(), "DebugOnlyGetState");
            object? run = getState?.Invoke(mgr, null);
            if (run == null)
            {
                return 0;
            }

            object? value = AccessTools.Property(run.GetType(), "CurrentActIndex")?.GetValue(run);
            return value is int act ? act + 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Cached Clawd entry points, resolved once on first use. Null when Clawd is absent.</summary>
    private static Type? _tokensType;
    private static Type? _memoryType;
    private static Type? _agentsType;
    private static Type? _anomaliesType;
    private static MethodInfo? _tokensGet;
    private static MethodInfo? _tokensMax;
    private static MethodInfo? _memoryGet;
    private static MethodInfo? _agentsCount;
    private static MethodInfo? _agentsCap;
    private static MethodInfo? _anomaliesGet;
    private static bool _resolved;

    private static void Postfix(PlayerCombatState __instance, PlayerTurnPhase value)
    {
        try
        {
            if (__instance == null || value != PlayerTurnPhase.Play)
            {
                return;
            }

            Player? player = PlayerOf(__instance);
            if (player == null)
            {
                return;
            }

            Resolve();
            if (_tokensType == null && _memoryType == null && _agentsType == null && _anomaliesType == null)
            {
                return; // No Clawd build installed: stay silent rather than emit empty rows.
            }

            // Regression: the save migration must have raised a legacy 30 cap to 60. Checked once per
            // session on the first observed turn (the value is stable across a run).
            if (!_migrationChecked)
            {
                _migrationChecked = true;
                Regression.ClawdRegression.CheckTokenCap(player);
            }

            // Regression: the delegate chain is verified from the pending count (a delegation that
            // was queued must later resolve); see Regression/ClawdRegression.cs.
            int pendingAgents = CallInt(_agentsCount, player) ?? 0;
            Regression.ClawdRegression.NoteQueueDepth(pendingAgents, __instance.TurnNumber);
            Regression.ClawdRegression.NotePendingTimeout(pendingAgents, __instance.TurnNumber);
            // Shell-offer check: reports a dropped offer once the act index has moved past the act the
            // offer was armed for (see the method's doc for why the armed value is the trigger).
            Regression.ClawdRegression.NoteActAdvanced(CurrentActIndex());

            SmokeLog.Event("clawd_state", new
            {
                @event = "turn_start",
                // Which Clawd build produced these numbers. The same probe means different things per
                // version: A's token cap is the ruled 60, B's 30 is its own budget default, and C's
                // 30 is dead code left in the file (C has no token system at all).
                version = DetectVersion(),
                turn = __instance.TurnNumber,
                tokens = CallInt(_tokensGet, player),
                tokens_max = CallInt(_tokensMax, player),
                memory = CallInt(_memoryGet, player),
                agents = CallInt(_agentsCount, player),
                agents_cap = CallInt(_agentsCap, player),
                anomalies = CallInt(_anomaliesGet, player),
                hand = __instance.Hand.Cards.Count,
                energy = __instance.Energy,
                hp = player.Creature?.CurrentHp,
                hp_max = player.Creature?.MaxHp,
            });
        }
        catch (Exception e)
        {
            if (!_probeFailedReported)
            {
                _probeFailedReported = true;
                SmokeLog.Error("clawd_state observer failed (reported once): " + e.GetType().Name + ": " + e.Message);
            }
        }
    }

    /// <summary>
    /// The pending-delegation count for the combat's local player, or 0 when Clawd is absent, the
    /// state is unreadable, or the probe fails. Public so the combat-end regression observer can ask
    /// the same question without a second copy of the reflection setup.
    /// </summary>
    internal static int PendingAgents(ICombatState? combatState)
    {
        try
        {
            if (combatState is not PlayerCombatState playerState)
            {
                return 0;
            }

            Player? player = PlayerOf(playerState);
            if (player == null)
            {
                return 0;
            }

            Resolve();
            return CallInt(_agentsCount, player) ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Reads the owning player off a combat state. <c>PlayerCombatState</c> has no public Player property in
    /// the decompile, so the private backing field is read by reflection; when that fails the row is skipped
    /// rather than emitted with wrong data.
    /// </summary>
    private static Player? PlayerOf(PlayerCombatState combatState)
    {
        try
        {
            FieldInfo? field = AccessTools.Field(typeof(PlayerCombatState), "_player")
                                ?? AccessTools.Field(typeof(PlayerCombatState), "Player");
            return field?.GetValue(combatState) as Player;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Resolves the Clawd entry points once. Absent members stay null and are omitted from rows.</summary>
    private static void Resolve()
    {
        if (_resolved)
        {
            return;
        }

        _resolved = true;
        _tokensType = FindType("Clawd.ClawdCode.Core.ClawdTokens");
        _memoryType = FindType("Clawd.ClawdCode.Core.ClawdMemory");
        _agentsType = FindType("Clawd.ClawdCode.Core.ClawdAgents");
        _anomaliesType = FindType("Clawd.ClawdCode.Core.ClawdAnomalies");

        _tokensGet = PublicStatic(_tokensType, "Get", typeof(Player));
        _tokensMax = PublicStatic(_tokensType, "Max", typeof(Player));
        _memoryGet = PublicStatic(_memoryType, "Get", typeof(Player));
        _agentsCount = PublicStatic(_agentsType, "Count", typeof(Player));
        _agentsCap = PublicStatic(_agentsType, "Cap", typeof(Player));
        _anomaliesGet = PublicStatic(_anomaliesType, "Get", typeof(Player));
    }

    /// <summary>
    /// Which Clawd mechanics are active: "a" (neither toggle set), "b", "c", "bc" (should not happen),
    /// or "none" when no Clawd build is loaded. Read from the version toggles by name so the mod keeps
    /// its no-compile-time-dependency rule.
    /// </summary>
    private static string DetectVersion()
    {
        bool b = ToggleEnabled("Clawd.ClawdCode.B.BVersion");
        bool c = ToggleEnabled("Clawd.ClawdCode.C.CVersion");
        if (b && c)
        {
            return "bc";
        }

        if (b)
        {
            return "b";
        }

        if (c)
        {
            return "c";
        }

        return FindType("Clawd.ClawdCode.Core.ClawdTokens") != null ? "a" : "none";
    }

    private static bool ToggleEnabled(string typeName)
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
                // Some dynamic assemblies throw on GetType; skip them.
            }
        }

        return null;
    }

    private static MethodInfo? PublicStatic(Type? type, string name, params Type[] args)
    {
        if (type == null)
        {
            return null;
        }

        try
        {
            return type.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, args, null);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Invokes an int-returning probe; returns null when the member is absent or throws.</summary>
    private static int? CallInt(MethodInfo? method, Player player)
    {
        if (method == null)
        {
            return null;
        }

        try
        {
            object? result = method.Invoke(null, new object[] { player });
            return result == null ? null : Convert.ToInt32(result);
        }
        catch
        {
            return null;
        }
    }
}
