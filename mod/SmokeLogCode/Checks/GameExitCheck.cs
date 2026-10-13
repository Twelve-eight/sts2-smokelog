using System;

using HarmonyLib;

using MegaCrit.Sts2.Core.Nodes;

namespace SmokeLog.SmokeLogCode.Checks;

/// <summary>
/// Hook: <see cref="NGame._ExitTree"/> - flushes and closes the session file on shutdown.
///
/// This is the "called on quit if hookable" half of the SmokeLog.Shutdown contract: <c>NGame._ExitTree</c> is the
/// engine's synchronous teardown point (it unsubscribes ModManager and shuts the platform services down), so it
/// is the last reliable place to flush the buffered rows before the process exits.
///
/// Observer contract: POSTFIX only; shutdown is idempotent and never throws, so it cannot disturb the engine's
/// own teardown sequence.
/// </summary>
[HarmonyPatch(typeof(NGame), "_ExitTree")]
internal static class GameExitCheck
{
    private static void Postfix()
    {
        try
        {
            SmokeLog.Shutdown();
        }
        catch (Exception e)
        {
            SmokeLog.Note("exit hook failed: " + e.GetType().Name + ": " + e.Message);
        }
    }
}
