using System.Text.Json;

namespace FortnitePorting.Services;

/// <summary>
/// Times the steps of a build switch, from the poll that saw the new build to the main AES key being served and
/// the mapping being made, so an update shows where its time went. Every step logs one "[timing]" line with the
/// seconds since the detection; when the AES keys are first served and when the mapping is made, a summary line
/// is logged and appended to data/update_timings.jsonl.
/// <para>
/// The new build is detected by the old process, which then exits; the new process carries on the same record
/// (data/update_timing.json). A step is recorded once, for the detected build only and within
/// <see cref="Window"/> of the detection, so a later manual restart or an older build being mounted adds nothing.
/// </para>
/// </summary>
public static class UpdateTiming
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(2);
    private static readonly object Lock = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static Record? _record;
    private static bool _loaded;

    private sealed class Record
    {
        public string Build { get; set; } = "";
        public string? PreviousBuild { get; set; }
        public DateTime DetectedAt { get; set; }
        /// <summary>The last poll that still saw the previous build: the update came out between it and DetectedAt.</summary>
        public DateTime? LastOldCheckAt { get; set; }
        public List<Step> Steps { get; set; } = new();
        public List<string> Summaries { get; set; } = new();
    }

    private sealed class Step
    {
        public string Name { get; set; } = "";
        public DateTime At { get; set; }
        public double Seconds { get; set; }
        public string? Detail { get; set; }
    }

    private static string RecordPath => Path.Combine(AppPaths.ProjectRoot, "update_timing.json");
    private static string HistoryPath => Path.Combine(AppPaths.ProjectRoot, "update_timings.jsonl");

    /// <summary>The poll saw a new build: starts a new record (the old process, right before it restarts).</summary>
    public static void Detected(string? previousBuild, string build, DateTime? lastOldCheckAt)
    {
        try
        {
            lock (Lock)
            {
                var now = DateTime.UtcNow;
                _record = new Record { Build = build, PreviousBuild = previousBuild, DetectedAt = now, LastOldCheckAt = lastOldCheckAt };
                _loaded = true;
                _record.Steps.Add(new Step { Name = "detected", At = now });
                Save();
                Console.WriteLine($"[timing] {Short(build)}: new build detected at {now:HH:mm:ss} UTC" +
                                  (lastOldCheckAt is { } old ? $" (the previous poll at {old:HH:mm:ss} still saw {Short(previousBuild)})" : ""));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[timing] could not start the record: {ex.Message}");
        }
    }

    /// <summary>
    /// Records a step of the switch to <paramref name="build"/> (null: whatever build is being switched to), once.
    /// Cheap when there is nothing to record, so it can sit on a request path.
    /// </summary>
    public static void Mark(string name, string? build = null, string? detail = null)
    {
        try
        {
            lock (Lock)
            {
                if (!Active(build) || _record!.Steps.Any(s => s.Name == name)) return;
                var now = DateTime.UtcNow;
                var seconds = (now - _record.DetectedAt).TotalSeconds;
                _record.Steps.Add(new Step { Name = name, At = now, Seconds = Math.Round(seconds, 1), Detail = detail });
                Save();
                Console.WriteLine($"[timing] {Short(_record.Build)}: {name} +{seconds:F1}s ({now:HH:mm:ss} UTC)" +
                                  (string.IsNullOrEmpty(detail) ? "" : $" - {detail}"));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[timing] {name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Logs every step so far on one line and appends the record to data/update_timings.jsonl, once per
    /// <paramref name="reason"/> ("aes", "mapping").
    /// </summary>
    public static void Summarize(string reason, string? build = null)
    {
        try
        {
            lock (Lock)
            {
                if (!Active(build) || _record!.Summaries.Contains(reason)) return;
                _record.Summaries.Add(reason);
                Save();
                var steps = string.Join(" → ", _record.Steps.Select(s => s.Name == "detected" ? $"detected {s.At:HH:mm:ss}" : $"{s.Name} +{s.Seconds:F1}s"));
                Console.WriteLine($"[timing] {Short(_record.Build)} summary ({reason}): {steps}");
                File.AppendAllText(HistoryPath, JsonSerializer.Serialize(new
                {
                    reason,
                    build = _record.Build,
                    previousBuild = _record.PreviousBuild,
                    detectedAt = _record.DetectedAt,
                    lastOldCheckAt = _record.LastOldCheckAt,
                    steps = _record.Steps
                }) + "\n");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[timing] summary: {ex.Message}");
        }
    }

    /// <summary>Whether a step of <paramref name="build"/> belongs to the current record (lock held).</summary>
    private static bool Active(string? build)
    {
        if (!_loaded)
        {
            _loaded = true;
            try
            {
                if (File.Exists(RecordPath)) _record = JsonSerializer.Deserialize<Record>(File.ReadAllText(RecordPath));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[timing] could not read {RecordPath}: {ex.Message}");
            }
        }
        if (_record == null || DateTime.UtcNow - _record.DetectedAt > Window) return false;
        return build == null || SameBuild(build, _record.Build);
    }

    private static bool SameBuild(string a, string b)
        => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
           || UefnAesExtractor.ChangelistOf(a) is > 0 and var cl && cl == UefnAesExtractor.ChangelistOf(b)
              && UefnAesExtractor.VersionOf(a) == UefnAesExtractor.VersionOf(b);

    private static void Save()
    {
        var tmp = RecordPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_record, Json));
        File.Move(tmp, RecordPath, true);
    }

    /// <summary>"44.10-CL-61568780" from "++Fortnite+Release-44.10-CL-61568780-Windows".</summary>
    private static string Short(string? build)
    {
        var m = System.Text.RegularExpressions.Regex.Match(build ?? "", @"Release-(\d+\.\d+-CL-\d+)");
        return m.Success ? m.Groups[1].Value : build ?? "?";
    }
}
