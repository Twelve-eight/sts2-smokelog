using System;

using Godot;

using HarmonyLib;

using MegaCrit.Sts2.Core.Modding;

namespace SmokeLog.SmokeLogCode;

/// <summary>
/// Mod entry point for SmokeLog (DEVELOP.md "架构").
///
/// Diagnostic-only observer: installs postfix-only Harmony hooks that read engine state and append one
/// compact JSON row per event to a per-session JSONL file. It mutates no gameplay state, registers no run
/// content (no cards/relics/potions/events/characters) and has no in-game UI. The environment variables
/// SMOKELOG_DIR / SMOKELOG_OFF are the only configuration.
///
/// Install order:
///   1. SmokeLog.Init() opens the session file (or leaves the mod off when SMOKELOG_OFF=1).
///   2. When disabled, no Harmony instance is created at all: zero patches, zero overhead, no file.
///   3. Each observer class is installed in its own try/catch, so one unbindable engine member cannot take
///      down the other observations; every failure is recorded, never silently skipped.
///   4. A "session" row marks the install point, and an NGame._ExitTree postfix flushes/closes the file.
/// </summary>
[ModInitializer(nameof(Initialize))]
public partial class MainFile : Node
{
    public const string ModId = "SmokeLog";
    public const string ModVersion = "0.1.0"; // keep in sync with SmokeLog.json

    public static void Initialize()
    {
        try
        {
            SmokeLog.Init();

            if (!SmokeLog.Enabled)
            {
                SmokeLog.Note("disabled; no patches installed and no file written");
                return;
            }

            var harmony = new Harmony(ModId);

            // Independent install: a member missing from the current game build must not disable the rest.
            foreach (var patchType in new[]
                     {
                         typeof(Checks.CardPlayedCheck),
                         typeof(Checks.PowerAppliedCheck),
                         typeof(Checks.RelicTriggeredCheck),
                         typeof(Checks.TurnCheck),
                         typeof(Checks.ClawdStateCheck),
                         typeof(Regression.ShellScreenHook),
                         typeof(Regression.CombatEndHook),
                         typeof(Checks.GameExitCheck),
                     })
            {
                try
                {
                    harmony.CreateClassProcessor(patchType).Patch();
                }
                catch (Exception e)
                {
                    SmokeLog.Error("hook install failed: " + patchType.Name + " -> " + e.GetType().Name + ": " + e.Message);
                }
            }

            Regression.ClawdRegression.Install();

            SmokeLog.Event("session", new { @event = "mod_init", mod = ModId, version = ModVersion });
            SmokeLog.Note($"hooks installed; session file {SmokeLog.SessionPath}");
        }
        catch (Exception e)
        {
            // A throw here would make ModManager mark the mod failed and hide the reason; record it instead.
            SmokeLog.Note("initializer failed: " + e.GetType().Name + ": " + e.Message);
        }
    }
}
