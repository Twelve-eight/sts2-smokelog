using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;

using MegaCrit.Sts2.Core.Logging;

namespace SmokeLog.SmokeLogCode;

/// <summary>
/// JSONL session writer for the SmokeLog diagnostic mod.
///
/// Purpose: a smoke test (or a human) triggers a checkpoint in-game; this writer appends one compact JSON
/// object per line so a script can decide whether a game-version mechanic behaved as expected. Nothing here
/// touches gameplay state: every entry point is read-only with respect to the game and exception-proof.
///
/// Format contract (DEVELOP.md "日志格式"): every row carries
///   ts   - ISO8601 UTC with millisecond precision, "yyyy-MM-ddTHH:mm:ss.fffZ"
///   seq  - monotonically increasing long, unique within the process (detects reordering/loss)
///   kind - session | checkpoint | card_played | power_applied | relic_triggered | turn | error
/// plus kind-specific fields. JSON is built by hand (no JSON library: sts2.dll exposes none publicly).
///
/// Config (environment variables, read once in <see cref="Init"/>):
///   SMOKELOG_DIR - output directory. Defaults to <c>OS.GetUserDataDir()/smokelog</c>
///                  (falls back to <c>AppContext.BaseDirectory/smokelog</c> outside Godot).
///   SMOKELOG_OFF - exactly "1" (ordinal) disables everything: no patches installed, no file created.
///                  Unset or any other value keeps the mod enabled.
///
/// Bounded: at most <see cref="MaxLinesPerSession"/> normal rows per session. On reaching the cap one
/// {"kind":"error","note":"log truncated"} row is written and writing stops, so a runaway session cannot
/// fill the disk.
///
/// Threading: one lock (Gate) guards the writer, the sequence counter and the line counter, so rows from
/// different threads never interleave and seq never regresses. No Task.Wait / blocking calls run on the
/// game thread: writes are buffered and flushed every <see cref="FlushEveryLines"/> lines, except the
/// low-volume "session" and "error" kinds, which are flushed on every row so a reader that polls the file
/// right after launch already sees the session row (see <see cref="IsImmediateKind"/>).
///
/// Failure policy: never throws into the game. Any internal failure is reported to the game log as
/// "[SmokeLog] ..." and (when the file is still writable) as a {"kind":"error"} row.
///
/// Payload rule: a payload object is merged field-by-field only when it is a dictionary, a compiler-generated
/// anonymous type, or a type declared in this assembly. Any other object is rendered through its ToString()
/// (bounded), so reflection can never walk an engine/Godot object graph from inside a patch.
/// </summary>
internal static class SmokeLog
{
    internal const string DirEnvVar = "SMOKELOG_DIR";
    internal const string OffEnvVar = "SMOKELOG_OFF";

    internal static string ResolveDefaultDir()
    {
        try
        {
            string userData = Godot.OS.GetUserDataDir();
            if (!string.IsNullOrWhiteSpace(userData))
            {
                return Path.Combine(userData, "smokelog");
            }
        }
        catch
        {
            // Offline host / probe processes have no Godot runtime; fall back locally.
        }
        return Path.Combine(AppContext.BaseDirectory, "smokelog");
    }

    /// <summary>Per-session row cap; on reaching it a single "log truncated" row is written and writing stops.</summary>
    internal const int MaxLinesPerSession = 50000;

    /// <summary>
    /// Flush cadence for the batched kinds. The last &lt;10 rows of a burst can be lost on a hard crash; that
    /// is the accepted trade. "session" and "error" rows are exempt and always flushed (see IsImmediateKind).
    /// </summary>
    internal const int FlushEveryLines = 10;

    private const int MaxDepth = 6;
    private const int MaxEntriesPerCollection = 64;
    private const int MaxToStringChars = 4096;

    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertyCache = new();

    private static StreamWriter? _writer;
    private static string? _sessionPath;
    private static long _seq;
    private static int _linesWritten;
    private static bool _truncationRowWritten;
    private static int _initDone;
    private static volatile bool _enabled;

    /// <summary>
    /// True when the mod is configured on AND the session file was opened successfully. <see cref="Init"/>
    /// must run first; before that (or after a failed init) this is false and every writer is a no-op.
    /// </summary>
    internal static bool Enabled => _enabled;

    /// <summary>Absolute path of the current session file, or null when nothing was opened.</summary>
    internal static string? SessionPath => _sessionPath;

    /// <summary>
    /// Reads the environment, creates the output directory and opens the session file. Idempotent; safe to
    /// call from any thread. Never throws.
    /// </summary>
    internal static void Init()
    {
        try
        {
            if (Interlocked.Exchange(ref _initDone, 1) != 0)
            {
                return;
            }

            string? off = Environment.GetEnvironmentVariable(OffEnvVar);
            if (string.Equals(off, "1", StringComparison.Ordinal))
            {
                _enabled = false;
                Note($"disabled ({OffEnvVar}=1); no patches installed, no file written");
                return;
            }

            string? configured = Environment.GetEnvironmentVariable(DirEnvVar);
            string dir = string.IsNullOrWhiteSpace(configured) ? ResolveDefaultDir() : configured!;

            Directory.CreateDirectory(dir);

            string sessionId = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                + "-"
                + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
            string path = Path.Combine(dir, sessionId + ".jsonl");

            // FileShare.Read lets an external tail/CI reader follow the file while the game is running.
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = false,
            };

            lock (Gate)
            {
                _writer = writer;
                _sessionPath = path;
            }

            _enabled = true;
            Note($"session file opened: {path} (dir from {(string.IsNullOrWhiteSpace(configured) ? "default" : DirEnvVar)})");
        }
        catch (Exception e)
        {
            _enabled = false;
            Note($"init failed, mod stays off: {Describe(e)}");
        }
    }

    /// <summary>
    /// Manual checkpoint: {"kind":"checkpoint","id":id,...data fields}. <paramref name="data"/> may be null,
    /// a scalar, a dictionary, or a plain data object (anonymous type / this assembly's types).
    /// </summary>
    internal static void Mark(string id, object? data = null)
    {
        try
        {
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = id };
            if (data != null)
            {
                MergeData(fields, data);
            }

            Write("checkpoint", fields);
        }
        catch (Exception e)
        {
            ReportFailure("mark", e);
        }
    }

    /// <summary>
    /// Folds <paramref name="data"/> into the row fields: mergeable objects and dictionaries contribute their
    /// own fields (so callers can pass an anonymous type and get flat JSON), anything else becomes "data".
    /// </summary>
    private static void MergeData(Dictionary<string, object?> fields, object data)
    {
        if (TryGetEntries(data, out List<KeyValuePair<string, object?>> entries))
        {
            foreach (KeyValuePair<string, object?> entry in entries)
            {
                fields[entry.Key] = entry.Value;
            }

            return;
        }

        if (IsMergeableObject(data))
        {
            foreach (PropertyInfo property in GetReadableProperties(data.GetType()))
            {
                fields[property.Name] = ReadProperty(data, property);
            }

            return;
        }

        fields["data"] = data;
    }

    /// <summary>
    /// Declarative assertion: {"kind":"checkpoint","id":id,"pass":bool,"expected":..,"actual":..,"note":..}.
    /// pass is computed here: numerically for two numbers, otherwise by comparing the serialized values
    /// ordinally. Callers therefore never have to decide the comparison themselves.
    /// </summary>
    internal static void Assert(string id, object? expected, object? actual, string? note = null)
    {
        try
        {
            bool pass = ValuesEqual(expected, actual);
            Write("checkpoint", new AssertPayload(id, pass, expected, actual, note));
        }
        catch (Exception e)
        {
            ReportFailure("assert", e);
        }
    }

    /// <summary>
    /// Session row for run context. DEVELOP.md exposes this to smoke scripts / other mods; the mod itself
    /// does not auto-call it because run context is not available at mod-init time.
    /// </summary>
    internal static void SessionStart(string character, int act, string room)
    {
        Write("session", new SessionStartPayload(character, act, room));
    }

    /// <summary>Generic row writer: {"kind":kind, ...payload fields}.</summary>
    internal static void Event(string kind, object? payload)
    {
        Write(kind, payload);
    }

    /// <summary>Diagnostic failure row: {"kind":"error","note":note}.</summary>
    internal static void Error(string note)
    {
        Write("error", new NotePayload(note));
    }

    /// <summary>
    /// Flushes and closes the session file. Idempotent; called from the NGame exit hook when hookable.
    /// Never throws.
    /// </summary>
    internal static void Shutdown()
    {
        try
        {
            lock (Gate)
            {
                // Local copy: locals keep their null-state across the WriteRowLocked call below, while the
                // field's state may be reset by it. The lock guarantees no other thread can swap _writer.
                StreamWriter? writer = _writer;
                if (writer == null)
                {
                    return;
                }

                WriteRowLocked("session", new ShutdownPayload(_linesWritten));
                writer.Flush();
                writer.Dispose();
                _writer = null;
            }

            Note($"session closed: {_sessionPath} (rows written: {_linesWritten.ToString(CultureInfo.InvariantCulture)})");
        }
        catch (Exception e)
        {
            lock (Gate)
            {
                _writer = null;
            }

            Note($"shutdown failed: {Describe(e)}");
        }
    }

    // ---------------------------------------------------------------- row plumbing

    private static void Write(string kind, object? payload)
    {
        try
        {
            if (!_enabled)
            {
                return;
            }

            lock (Gate)
            {
                WriteRowLocked(kind, payload);
            }
        }
        catch (Exception e)
        {
            ReportFailure(kind, e);
        }
    }

    /// <summary>Caller must hold <see cref="Gate"/>.</summary>
    private static void WriteRowLocked(string kind, object? payload)
    {
        if (_writer == null)
        {
            return;
        }

        if (_linesWritten >= MaxLinesPerSession)
        {
            if (!_truncationRowWritten)
            {
                _truncationRowWritten = true;
                AppendAndFlush(BuildRow("error", new NotePayload("log truncated")), "error");
            }

            return;
        }

        AppendAndFlush(BuildRow(kind, payload), kind);
    }

    private static string BuildRow(string kind, object? payload)
    {
        var sb = new StringBuilder(192);
        sb.Append("{\"ts\":\"");
        sb.Append(DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        sb.Append("\",\"seq\":");
        sb.Append(Interlocked.Increment(ref _seq).ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"kind\":");
        AppendString(sb, kind);
        AppendPayload(sb, payload, "data", 0);
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// Caller must hold <see cref="Gate"/>. <paramref name="kind"/> drives the flush policy: session and error
    /// rows bypass the batching (see <see cref="IsImmediateKind"/>), everything else is batched.
    /// </summary>
    private static void AppendAndFlush(string row, string kind)
    {
        _writer!.Write(row);
        _writer.Write('\n');
        _linesWritten++;

        if (IsImmediateKind(kind) || _linesWritten % FlushEveryLines == 0)
        {
            _writer.Flush();
        }
    }

    /// <summary>
    /// True for the two low-volume kinds that must reach the disk immediately. A smoke script polls the file
    /// right after launch and expects the "session" row to be there already, but mod init produces exactly one
    /// row - under pure every-<see cref="FlushEveryLines"/>-lines batching the file would still be empty and the
    /// acceptance check would fail. "error" is flushed for the same reason: a truncation notice or a failure
    /// report must survive a hard kill. The high-volume kinds stay batched.
    /// </summary>
    private static bool IsImmediateKind(string kind)
    {
        return string.Equals(kind, "session", StringComparison.Ordinal)
            || string.Equals(kind, "error", StringComparison.Ordinal);
    }

    private static void ReportFailure(string context, Exception e)
    {
        string message = $"{context} failed: {Describe(e)}";

        try
        {
            lock (Gate)
            {
                if (_writer != null && _linesWritten < MaxLinesPerSession)
                {
                    AppendAndFlush(BuildRow("error", new NotePayload(message)), "error");
                }
            }
        }
        catch
        {
            // The failure report itself must never escape; the game log line below is the last resort.
        }

        Note(message);
    }

    /// <summary>Writes one "[SmokeLog] ..." line to the game log. Never throws; used by MainFile too.</summary>
    internal static void Note(string message)
    {
        try
        {
            Log.Info("[SmokeLog] " + message);
        }
        catch
        {
            // The game log is best-effort; a diagnostic mod must never surface an exception.
        }
    }

    private static string Describe(Exception e)
    {
        return e.GetType().Name + ": " + e.Message;
    }

    // ---------------------------------------------------------------- value serialization

    /// <summary>
    /// Merges a payload into the current row. Dictionaries, anonymous types and this assembly's types are
    /// merged field-by-field; any other value is written as one "<paramref name="fallbackKey"/>" field.
    /// </summary>
    private static void AppendPayload(StringBuilder sb, object? payload, string fallbackKey, int depth)
    {
        if (payload == null || depth > MaxDepth)
        {
            return;
        }

        if (TryGetEntries(payload, out List<KeyValuePair<string, object?>> entries))
        {
            foreach (KeyValuePair<string, object?> entry in entries)
            {
                sb.Append(',');
                AppendString(sb, entry.Key);
                sb.Append(':');
                AppendValue(sb, entry.Value, depth + 1);
            }

            return;
        }

        if (IsMergeableObject(payload))
        {
            foreach (PropertyInfo property in GetReadableProperties(payload.GetType()))
            {
                sb.Append(',');
                AppendString(sb, property.Name);
                sb.Append(':');
                AppendValue(sb, ReadProperty(payload, property), depth + 1);
            }

            return;
        }

        sb.Append(',');
        AppendString(sb, fallbackKey);
        sb.Append(':');
        AppendValue(sb, payload, depth + 1);
    }

    private static void AppendValue(StringBuilder sb, object? value, int depth)
    {
        if (value == null || depth > MaxDepth)
        {
            sb.Append("null");
            return;
        }

        Type type = value.GetType();

        // Enums must be checked BEFORE Type.GetTypeCode: that returns the UNDERLYING integral type code for an
        // enum, so the numeric branches below would emit the enum's name through Convert.ToString - unquoted,
        // which is invalid JSON. Recording the name as a string keeps the row parseable and readable.
        if (type.IsEnum)
        {
            AppendString(sb, value.ToString());
            return;
        }

        switch (Type.GetTypeCode(type))
        {
            case TypeCode.String:
                AppendString(sb, (string)value);
                return;
            case TypeCode.Boolean:
                sb.Append((bool)value ? "true" : "false");
                return;
            case TypeCode.Char:
                AppendString(sb, ((char)value).ToString());
                return;
            case TypeCode.Byte:
            case TypeCode.SByte:
            case TypeCode.Int16:
            case TypeCode.UInt16:
            case TypeCode.Int32:
            case TypeCode.UInt32:
            case TypeCode.Int64:
            case TypeCode.UInt64:
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            case TypeCode.Decimal:
                sb.Append(((decimal)value).ToString(CultureInfo.InvariantCulture));
                return;
            case TypeCode.Double:
                AppendFloating(sb, (double)value);
                return;
            case TypeCode.Single:
                AppendFloating(sb, (float)value);
                return;
            case TypeCode.DateTime:
                AppendString(sb, ((DateTime)value).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                return;
        }

        if (TryGetEntries(value, out List<KeyValuePair<string, object?>> entries))
        {
            sb.Append('{');
            for (int i = 0; i < entries.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                AppendString(sb, entries[i].Key);
                sb.Append(':');
                AppendValue(sb, entries[i].Value, depth + 1);
            }

            sb.Append('}');
            return;
        }

        if (value is IEnumerable sequence)
        {
            sb.Append('[');
            int index = 0;
            foreach (object? item in sequence)
            {
                if (index >= MaxEntriesPerCollection)
                {
                    sb.Append(",\"...\"");
                    break;
                }

                if (index > 0)
                {
                    sb.Append(',');
                }

                AppendValue(sb, item, depth + 1);
                index++;
            }

            sb.Append(']');
            return;
        }

        if (IsMergeableObject(value))
        {
            sb.Append('{');
            bool first = true;
            foreach (PropertyInfo property in GetReadableProperties(type))
            {
                if (!first)
                {
                    sb.Append(',');
                }

                first = false;
                AppendString(sb, property.Name);
                sb.Append(':');
                AppendValue(sb, ReadProperty(value, property), depth + 1);
            }

            sb.Append('}');
            return;
        }

        AppendString(sb, Bounded(value.ToString()));
    }

    /// <summary>
    /// Emits a floating-point value as valid JSON. <c>NaN</c> / <c>Infinity</c> have no JSON literal, so
    /// they are emitted as quoted strings instead of the bare tokens that would make the line unparseable.
    /// </summary>
    private static void AppendFloating(StringBuilder sb, double value)
    {
        if (double.IsFinite(value))
        {
            sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
            return;
        }

        AppendString(sb, double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity");
    }

    private static void AppendFloating(StringBuilder sb, float value)
    {
        if (float.IsFinite(value))
        {
            sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
            return;
        }

        AppendString(sb, float.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity");
    }

    private static void AppendString(StringBuilder sb, string? value)
    {
        if (value == null)
        {
            sb.Append("null");
            return;
        }

        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (c < ' ')
                    {
                        sb.Append("\\u");
                        sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        // Non-ASCII (including Chinese and emoji) is emitted verbatim; the StreamWriter's
                        // UTF-8 encoder substitutes its replacement character for any lone surrogate, so the
                        // line stays valid JSON even for a malformed engine string.
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
    }

    private static string Bounded(string? text)
    {
        if (text == null)
        {
            return string.Empty;
        }

        return text.Length <= MaxToStringChars ? text : text.Substring(0, MaxToStringChars) + "...(truncated)";
    }

    // ---------------------------------------------------------------- reflection helpers

    /// <summary>
    /// True when a payload object may be expanded by reflection. Restricted to compiler-generated anonymous
    /// types and types declared in this assembly so that a stray engine/Godot object passed by a caller is
    /// rendered through ToString() instead of having its whole object graph walked from inside a patch.
    /// </summary>
    private static bool IsMergeableObject(object value)
    {
        Type type = value.GetType();
        return type.Assembly == typeof(SmokeLog).Assembly
            || (type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false)
                && type.Name.Contains("AnonymousType", StringComparison.Ordinal));
    }

    private static PropertyInfo[] GetReadableProperties(Type type)
    {
        return PropertyCache.GetOrAdd(type, static t =>
        {
            var result = new List<PropertyInfo>();
            foreach (PropertyInfo property in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.CanRead && property.GetIndexParameters().Length == 0 && property.GetMethod != null)
                {
                    result.Add(property);
                }

                if (result.Count >= MaxEntriesPerCollection)
                {
                    break;
                }
            }

            return result.ToArray();
        });
    }

    private static object? ReadProperty(object instance, PropertyInfo property)
    {
        try
        {
            return property.GetValue(instance);
        }
        catch (Exception e)
        {
            return "<getter failed: " + Describe(e) + ">";
        }
    }

    /// <summary>
    /// Extracts string-keyed entries from a dictionary. Dictionaries are always safe to expand (no
    /// reflection over the value's members), so they are accepted from any assembly.
    /// The out parameter is always non-null (empty when the value is not a dictionary), so callers never
    /// have to null-check it.
    /// </summary>
    private static bool TryGetEntries(object value, out List<KeyValuePair<string, object?>> entries)
    {
        entries = new List<KeyValuePair<string, object?>>();

        if (value is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                if (entries.Count >= MaxEntriesPerCollection)
                {
                    break;
                }

                entries.Add(new KeyValuePair<string, object?>(Bounded(entry.Key?.ToString()), entry.Value));
            }

            return true;
        }

        if (value is IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            foreach (KeyValuePair<string, object?> pair in pairs)
            {
                if (entries.Count >= MaxEntriesPerCollection)
                {
                    break;
                }

                entries.Add(pair);
            }

            return true;
        }

        return false;
    }

    // ---------------------------------------------------------------- comparison

    private static bool ValuesEqual(object? expected, object? actual)
    {
        if (expected == null || actual == null)
        {
            return expected == null && actual == null;
        }

        if (IsNumeric(expected) && IsNumeric(actual))
        {
            try
            {
                return Convert.ToDecimal(expected, CultureInfo.InvariantCulture)
                    == Convert.ToDecimal(actual, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                // Fall through to the serialized comparison below (e.g. a value too large for decimal).
            }
        }

        var sbExpected = new StringBuilder();
        AppendValue(sbExpected, expected, 0);
        var sbActual = new StringBuilder();
        AppendValue(sbActual, actual, 0);
        return string.Equals(sbExpected.ToString(), sbActual.ToString(), StringComparison.Ordinal);
    }

    private static bool IsNumeric(object value)
    {
        switch (Type.GetTypeCode(value.GetType()))
        {
            case TypeCode.Byte:
            case TypeCode.SByte:
            case TypeCode.Int16:
            case TypeCode.UInt16:
            case TypeCode.Int32:
            case TypeCode.UInt32:
            case TypeCode.Int64:
            case TypeCode.UInt64:
            case TypeCode.Decimal:
            case TypeCode.Double:
            case TypeCode.Single:
                return true;
            default:
                return false;
        }
    }

    // ---------------------------------------------------------------- small payload DTOs
    // Declared in this assembly, so the payload rule above expands them field-by-field.

    private sealed class AssertPayload
    {
        internal AssertPayload(string id, bool pass, object? expected, object? actual, string? note)
        {
            this.id = id;
            this.pass = pass;
            this.expected = expected;
            this.actual = actual;
            this.note = note;
        }

        public string id { get; }
        public bool pass { get; }
        public object? expected { get; }
        public object? actual { get; }
        public string? note { get; }
    }

    private sealed class SessionStartPayload
    {
        internal SessionStartPayload(string character, int act, string room)
        {
            this.@event = "session_start";
            this.character = character;
            this.act = act;
            this.room = room;
        }

        public string @event { get; }
        public string character { get; }
        public int act { get; }
        public string room { get; }
    }

    private sealed class ShutdownPayload
    {
        internal ShutdownPayload(int rowsWritten)
        {
            this.@event = "mod_shutdown";
            this.rows = rowsWritten;
        }

        public string @event { get; }
        public int rows { get; }
    }

    private sealed class NotePayload
    {
        internal NotePayload(string note)
        {
            this.note = note;
        }

        public string note { get; }
    }
}
