using CUE4Parse.FileProvider;
using FortnitePorting.Models;

namespace FortnitePorting.Services;

/// <summary>
/// A changelist that exists, or could be computed, but not right now — in practice because the process
/// ran out of memory. Distinct from "never recorded", which is reported as null.
/// </summary>
public sealed class ChangelistUnavailableException(string message, TimeSpan retryAfter) : Exception(message)
{
    /// <summary>How long the caller should wait before asking again.</summary>
    public TimeSpan RetryAfter { get; } = retryAfter;
}

public sealed partial class BuildDiffService
{
    // ------------------------------------------------------------ serving changelists page by page
    //
    // A changelist is read one page per request, and one of them is up to 200,000 entries (70+ MB of
    // JSON). Loading it again for every page cost hundreds of MB each time, and when that ran out of
    // memory the record was taken for missing and both builds were compared from scratch, on every page.
    // So one changelist is kept while it is being paged through, and a failure is remembered for a while
    // instead of being repeated by the next page.

    /// <summary>How long a failed load or comparison is answered from memory before it is tried again.</summary>
    private static readonly TimeSpan ChangelistRetryDelay = TimeSpan.FromMinutes(2);

    /// <summary>How long a changelist nobody reads stays in memory.</summary>
    private static readonly TimeSpan ChangelistIdleTime = TimeSpan.FromMinutes(5);

    private sealed class KeptChangelist(string key, BuildDiff diff)
    {
        public string Key { get; } = key;
        public BuildDiff Diff { get; } = diff;
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
    }

    // Held while loading and comparing as well, so that concurrent pages wait for one result instead of
    // each producing their own copy.
    private readonly object _changelistLock = new();
    private readonly Dictionary<string, (DateTime RetryUtc, string Reason)> _changelistFailures =
        new(StringComparer.OrdinalIgnoreCase);
    private KeptChangelist? _recordedChangelist;
    private KeptChangelist? _forcedChangelist;
    private readonly Timer _changelistSweep;

    /// <summary>The revision makes a changelist that was recorded again, or deleted, miss the kept copy.</summary>
    private string RecordedKey(string fromBuild, string toBuild) => $"{fromBuild}|{toBuild}|{_store.DiffRevision}";

    /// <summary>
    /// Returns a recorded (or composed) changelist, loading it once for all of its pages. Null when the
    /// two builds are not connected by any record.
    /// </summary>
    /// <exception cref="ChangelistUnavailableException">The record exists but could not be read just now.</exception>
    public BuildDiff? GetRecordedChangelist(string fromBuild, string toBuild)
    {
        lock (_changelistLock)
        {
            var key = RecordedKey(fromBuild, toBuild);
            if (TryUse(_recordedChangelist, key, out var kept))
            {
                return kept;
            }

            var diff = RunOnce(key, $"The recorded changelist {fromBuild} -> {toBuild} could not be read",
                () => GetOrComposeDiff(fromBuild, toBuild));
            if (diff != null)
            {
                _recordedChangelist = new KeptChangelist(key, diff);
            }

            return diff;
        }
    }

    /// <summary>
    /// Compares two mounted builds and records the result, once for all of its pages. A forced comparison
    /// keeps the containers only one build can open; it is known to be distorted, so it is never recorded
    /// where a later caller would take it for a sound one.
    /// </summary>
    /// <exception cref="ChangelistUnavailableException">The comparison failed, now or moments ago.</exception>
    public BuildDiff CompareMounted(IFileProvider from, IFileProvider to, string fromBuild, string toBuild, bool force)
    {
        lock (_changelistLock)
        {
            // The mounted file counts are part of the key: a newly opened container changes the answer.
            var key = $"{fromBuild}|{toBuild}|{from.Files.Count}|{to.Files.Count}|{(force ? "forced" : "mounted")}";
            if (TryUse(force ? _forcedChangelist : null, key, out var kept) ||
                TryUse(force ? null : _recordedChangelist, RecordedKey(fromBuild, toBuild), out kept))
            {
                return kept;
            }

            var diff = RunOnce(key, $"Comparing {fromBuild} with {toBuild} failed",
                () => Compute(from, to, fromBuild, toBuild,
                    excludeArchives: force ? null : AsymmetricContainers(from, to)))!;

            if (force)
            {
                _forcedChangelist = new KeptChangelist(key, diff);
                return diff;
            }

            try
            {
                _store.SaveDiff(diff);
            }
            catch (Exception ex)
            {
                // The caller still gets the result, and the kept copy serves the other pages.
                Console.WriteLine($"Could not record the changelist {fromBuild} -> {toBuild}: {ex.Message}");
            }

            _recordedChangelist = new KeptChangelist(RecordedKey(fromBuild, toBuild), diff);
            return diff;
        }
    }

    private static bool TryUse(KeptChangelist? candidate, string key, out BuildDiff diff)
    {
        if (candidate == null || !string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase))
        {
            diff = null!;
            return false;
        }

        candidate.LastUsedUtc = DateTime.UtcNow;
        diff = candidate.Diff;
        return true;
    }

    /// <summary>Runs <paramref name="produce"/> unless the same thing failed moments ago.</summary>
    private BuildDiff? RunOnce(string key, string failure, Func<BuildDiff?> produce)
    {
        var now = DateTime.UtcNow;
        if (_changelistFailures.TryGetValue(key, out var failed))
        {
            if (failed.RetryUtc > now)
            {
                throw new ChangelistUnavailableException(failed.Reason, failed.RetryUtc - now);
            }

            _changelistFailures.Remove(key);
        }

        try
        {
            return produce();
        }
        catch (Exception ex)
        {
            // The message can name server paths, so it goes to the log and not to the caller.
            Console.WriteLine($"✗ {failure}: {ex.GetType().Name}: {ex.Message} " +
                              $"Not trying again for {ChangelistRetryDelay.TotalMinutes:F0} min.");
            var reason = failure + (ex is OutOfMemoryException ? ": the server is short of memory." : ".");
            _changelistFailures[key] = (DateTime.UtcNow + ChangelistRetryDelay, reason);
            throw new ChangelistUnavailableException(reason, ChangelistRetryDelay);
        }
    }

    /// <summary>Lets go of changelists nobody is paging through any more, and of expired failures.</summary>
    private void SweepChangelists()
    {
        // Busy means a load or a comparison is running; the next tick is soon enough.
        if (!Monitor.TryEnter(_changelistLock))
        {
            return;
        }

        try
        {
            var now = DateTime.UtcNow;
            if (now - _recordedChangelist?.LastUsedUtc > ChangelistIdleTime) _recordedChangelist = null;
            if (now - _forcedChangelist?.LastUsedUtc > ChangelistIdleTime) _forcedChangelist = null;
            foreach (var key in _changelistFailures.Where(f => f.Value.RetryUtc <= now).Select(f => f.Key).ToList())
            {
                _changelistFailures.Remove(key);
            }
        }
        finally
        {
            Monitor.Exit(_changelistLock);
        }
    }
}
