using System;

namespace SmokeLog.SmokeLogCode.Api;

/// <summary>
/// Public facade for SmokeLog, for smoke-test scripts, in-game console use and other mods
/// (DEVELOP.md "关键 API（供烟测脚本/其它 mod 调用）").
///
/// The wrappers exist so external callers never have to reach into the internal writer: every entry point is
/// exception-proof and a no-op when the mod is disabled, so a caller can invoke them unconditionally.
///
/// This is observation only. Nothing here mutates gameplay or registers content.
/// </summary>
public static class SmokeApi
{
    /// <summary>True when the mod is enabled and the session file is open.</summary>
    public static bool Enabled => SmokeLog.Enabled;

    /// <summary>Absolute path of the current session file, or null when the mod is off.</summary>
    public static string? SessionPath => SmokeLog.SessionPath;

    /// <summary>
    /// Manual checkpoint: {"kind":"checkpoint","id":id,...data fields}. Pass an anonymous type or dictionary
    /// to get flat fields; any other value is recorded under "data".
    /// </summary>
    public static void Mark(string id, object? data = null)
    {
        try
        {
            SmokeLog.Mark(id, data);
        }
        catch (Exception e)
        {
            // The facade must never throw into a caller's gameplay path.
            SmokeLog.Note("SmokeApi.Mark failed: " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>
    /// Declarative assertion: records expected vs actual and computes "pass" (numeric comparison for two
    /// numbers, ordinal comparison of the serialized values otherwise).
    /// </summary>
    public static void Assert(string id, object? expected, object? actual, string? note = null)
    {
        try
        {
            SmokeLog.Assert(id, expected, actual, note);
        }
        catch (Exception e)
        {
            SmokeLog.Note("SmokeApi.Assert failed: " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>Session row carrying run context: {"kind":"session","event":"session_start",...}.</summary>
    public static void SessionStart(string character, int act, string room)
    {
        try
        {
            SmokeLog.SessionStart(character, act, room);
        }
        catch (Exception e)
        {
            SmokeLog.Note("SmokeApi.SessionStart failed: " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>Generic row writer for a custom kind.</summary>
    public static void Event(string kind, object? payload)
    {
        try
        {
            SmokeLog.Event(kind, payload);
        }
        catch (Exception e)
        {
            SmokeLog.Note("SmokeApi.Event failed: " + e.GetType().Name + ": " + e.Message);
        }
    }
}
