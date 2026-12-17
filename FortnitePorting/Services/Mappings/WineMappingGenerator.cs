using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using CUE4Parse.FileProvider;

namespace FortnitePorting.Services.Mappings;

/// <summary>
/// Makes the .usmap of a build here, on Linux, from the UEFN DLLs of the same release: UEFNStaticMappingsGenerator.exe
/// runs under wine (it loads the DLLs; the game itself is never started). It runs in the background, beside whatever
/// mapping was downloaded, and once it has written <c>mappings/FortniteGame_X_Y_zs.usmap</c> the provider is switched
/// to it — a stored mapping named after the build wins over the third-party ones (<see cref="MappingService"/>).
/// <para>
/// Only the files the generator loads are downloaded (UEFN and game Binaries/Win64 DLLs) into bin/&lt;version&gt;/,
/// removed again once the mapping is written. Settings: MAPPINGS_GENERATOR_DIR (default /opt/mapgen) holds the exe
/// and the wine prefix (prefix/); MAPPINGS_GENERATOR=false turns it off; WINE overrides the wine binary.
/// </para>
/// <para>
/// From the same DLLs a second mapping is made that keeps the editor-only properties (<c>--include-editor-only</c>),
/// saved as <c>mappings/editor/&lt;build&gt;_zs.usmap</c>. UEFN optional segments (<c>.o.uasset</c>) are saved with
/// those properties, so their unversioned property indices only line up with it; the game's packages need the
/// mapping without them. It lives in a subfolder so it is never picked or listed as the game mapping
/// (<see cref="MappingService"/>, <see cref="MappingStore"/> look at mappings/ itself only), and it is loaded into
/// <c>EditorMappingsContainer</c> beside the game mapping (<see cref="EditorMappings"/>).
/// MAPPINGS_GENERATOR_EDITOR=false stops making it.
/// </para>
/// </summary>
public static class WineMappingGenerator
{
    private const string ExeName = "UEFNStaticMappingsGenerator.exe";
    // Keyed by the full build name: the live build and the previous one are often the same release (44.00).
    private static readonly ConcurrentDictionary<string, Task> Running = new(StringComparer.OrdinalIgnoreCase);
    // One generation at a time: each downloads ~2 GB of DLLs and runs wine, and the host has no swap.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    // Builds whose editor mapping could not be made (e.g. their DLLs are gone from the CDN), and until when not
    // to try again: every mount and mapping reload asks for it.
    private static readonly ConcurrentDictionary<string, DateTime> EditorFailedUntil = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan EditorRetryAfter = TimeSpan.FromHours(6);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private static string WorkDir => Environment.GetEnvironmentVariable("MAPPINGS_GENERATOR_DIR") is { Length: > 0 } d ? d : "/opt/mapgen";

    public static bool Enabled =>
        !OperatingSystem.IsWindows()
        && !string.Equals(Environment.GetEnvironmentVariable("MAPPINGS_GENERATOR"), "false", StringComparison.OrdinalIgnoreCase)
        && File.Exists(Path.Combine(WorkDir, ExeName));

    /// <summary>The file a generated mapping of <paramref name="gameBuild"/> is saved as, or null: the game
    /// build's name, e.g. <c>++Fortnite+Release-44.00-CL-61084164-Windows_zs.usmap</c>.</summary>
    public static string? OwnMappingPath(string rootDir, string gameBuild)
        => MappingService.FullBuildName(gameBuild) is { } name ? Path.Combine(rootDir, "mappings", name + "_zs.usmap") : null;

    /// <summary>Whether the mapping with the editor-only properties is made too (MAPPINGS_GENERATOR_EDITOR, default on).</summary>
    public static bool EditorEnabled =>
        !string.Equals(Environment.GetEnvironmentVariable("MAPPINGS_GENERATOR_EDITOR"), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>The file the mapping of <paramref name="gameBuild"/> with the editor-only properties is saved as, or
    /// null: <c>mappings/editor/&lt;build&gt;_zs.usmap</c>.</summary>
    public static string? EditorMappingPath(string rootDir, string gameBuild)
        => MappingService.FullBuildName(gameBuild) is { } name ? Path.Combine(rootDir, "mappings", "editor", name + "_zs.usmap") : null;

    /// <summary>The name generated mappings had before (<c>FortniteGame_44_00_zs.usmap</c>), so one made
    /// under it is not made again.</summary>
    private static string? LegacyMappingPath(string rootDir, string gameBuild)
        => MappingService.ShortBuildName(gameBuild) is { } name ? Path.Combine(rootDir, "mappings", name + "_zs.usmap") : null;

    private static bool GameMappingExists(string rootDir, string gameBuild, string target)
        => File.Exists(target) || LegacyMappingPath(rootDir, gameBuild) is { } legacy && File.Exists(legacy);

    /// <summary>Starts generating the mappings of <paramref name="gameBuild"/> (the game's, and the one with the
    /// editor-only properties) that do not exist yet, unless they are being made. Generations run one at a time.</summary>
    public static void EnsureAsync(IFileProvider provider, string rootDir, string? gameBuild)
    {
        if (string.IsNullOrWhiteSpace(gameBuild) || !Enabled) return;
        if (string.IsNullOrEmpty(rootDir)) rootDir = AppPaths.ProjectRoot;
        var target = OwnMappingPath(rootDir, gameBuild);
        if (target == null) return;
        var editorTarget = EditorEnabled ? EditorMappingPath(rootDir, gameBuild) : null;
        var needGame = !GameMappingExists(rootDir, gameBuild, target);
        var needEditor = editorTarget != null && !File.Exists(editorTarget)
                         && !(EditorFailedUntil.TryGetValue(gameBuild, out var until) && until > DateTime.UtcNow);
        if (!needGame && !needEditor) return;
        var key = MappingService.FullBuildName(gameBuild) ?? gameBuild;

        Running.GetOrAdd(key, _ => Task.Run(async () =>
        {
            await Gate.WaitAsync();
            try
            {
                // Checked again: another build's turn may have taken a while, and its mapping may be made by now.
                var game = GameMappingExists(rootDir, gameBuild, target) ? null : target;
                var editor = editorTarget != null && !File.Exists(editorTarget) ? editorTarget : null;
                if (game != null || editor != null)
                    await GenerateAsync(provider, rootDir, gameBuild, game, editor);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[mapgen] {gameBuild}: {ex.Message}");
                // Only an editor mapping was wanted: wait before downloading the DLLs again.
                if (!needGame && editorTarget != null) EditorFailedUntil[gameBuild] = DateTime.UtcNow + EditorRetryAfter;
                // A missing game mapping is tried again by itself. Nothing else asks for it again before the next
                // restart or build, so without this a single timeout left the build on the previous mapping.
                if (needGame) ScheduleRetry(provider, rootDir, gameBuild, key);
            }
            finally
            {
                Gate.Release();
                Running.TryRemove(key, out Task? _);
            }
        }));
    }

    private static readonly ConcurrentDictionary<string, int> Retries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a mapping is being generated (or waits for its turn).</summary>
    public static bool IsBusy => !Running.IsEmpty;

    /// <summary>
    /// Asks for <paramref name="gameBuild"/>'s mapping again after MAPGEN_RETRY_MINUTES (default 3), at most
    /// MAPGEN_RETRIES times (default 10), unless the provider has moved to another build meanwhile.
    /// </summary>
    private static void ScheduleRetry(IFileProvider provider, string rootDir, string gameBuild, string key)
    {
        var max = int.TryParse(Environment.GetEnvironmentVariable("MAPGEN_RETRIES"), out var r) && r >= 0 ? r : 10;
        var minutes = int.TryParse(Environment.GetEnvironmentVariable("MAPGEN_RETRY_MINUTES"), out var m) && m > 0 ? m : 3;
        var attempt = Retries.AddOrUpdate(key, 1, (_, n) => n + 1);
        if (attempt > max)
        {
            Console.WriteLine($"[mapgen] {gameBuild}: giving up after {max} retries (restart, or a new build, tries again)");
            return;
        }
        Console.WriteLine($"[mapgen] {gameBuild}: retrying in {minutes} min ({attempt}/{max})");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(minutes));
            EnsureAsync(provider, rootDir, gameBuild);
        });
    }

    /// <summary>Downloads the DLLs of <paramref name="gameBuild"/> and writes the mappings asked for (either may be
    /// null), then reloads the mappings of <paramref name="provider"/> (when given).</summary>
    private static async Task GenerateAsync(IFileProvider? provider, string rootDir, string gameBuild, string? target, string? editorTarget)
    {
        void Log(string m) => Console.WriteLine($"[mapgen] {m}");
        var watch = Stopwatch.StartNew();
        Log($"Generating the {(target != null && editorTarget != null ? "game and editor mappings" : target != null ? "mapping" : "editor mapping")} " +
            $"of {gameBuild} from the UEFN DLLs (wine)...");

        // Right after a game update Epic can still serve the previous release's UEFN for a moment: wait for this
        // update's (shared with the AES extraction) instead of giving up on the first answer.
        await UefnAesExtractor.WaitForUefnAsync(rootDir, gameBuild, Log);
        var uefn = await UefnAesExtractor.GetManifestForGameAsync(rootDir, Http, gameBuild, Log, allowNewer: true)
                   ?? throw new InvalidOperationException("no UEFN manifest of this release (Epic serves a newer one; put the right one in uefn_manifests/)");

        // Only an older UEFN of this release: its DLLs would give the previous build's mapping again. Epic usually
        // ships UEFN with the game update, sometimes minutes later, so wait for it (MAPGEN_UEFN_WAIT_MINUTES,
        // default 20) and fall back to the older one only if none comes.
        if (UefnAesExtractor.VersionOf(uefn.Build) == UefnAesExtractor.VersionOf(gameBuild) && !UefnAesExtractor.Covers(uefn.Build, gameBuild))
        {
            var waitMinutes = int.TryParse(Environment.GetEnvironmentVariable("MAPGEN_UEFN_WAIT_MINUTES"), out var m) && m >= 0 ? m : 20;
            Log($"UEFN {uefn.Build} is older than {gameBuild}; waiting up to {waitMinutes} min for the UEFN of this update...");
            var waited = Stopwatch.StartNew();
            while (waited.Elapsed < TimeSpan.FromMinutes(waitMinutes))
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                try
                {
                    var again = await UefnAesExtractor.GetManifestForGameAsync(rootDir, Http, gameBuild, _ => { }, allowNewer: true);
                    if (again != null && UefnAesExtractor.Covers(again.Value.Build, gameBuild))
                    {
                        uefn = again.Value;
                        Log($"UEFN {uefn.Build} is out after {waited.Elapsed.TotalMinutes:F1} min");
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Log($"Checking the live UEFN failed: {ex.Message}");
                }
            }
            if (!UefnAesExtractor.Covers(uefn.Build, gameBuild))
                Log($"No newer UEFN after {waitMinutes} min; generating from {uefn.Build}");
        }
        var gameManifest = new BuildHistoryStore(rootDir).GetManifestPath(gameBuild);

        // Only what the generator loads: the UEFN Binaries/Win64 DLLs and .version, plus the game's own
        // Binaries/Win64 DLLs that UEFN lacks (shared runtime: CRT, TBB, ...). The Common DLL the AES extraction
        // already downloaded is copied rather than fetched again.
        // One folder per build: two builds of a release (44.00) must not share it.
        var binRoot = Path.Combine(WorkDir, "bin", string.Concat((MappingService.FullBuildName(gameBuild) ?? gameBuild)
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_')).Trim('_'));
        const string Win64 = "FortniteGame/Binaries/Win64/";
        static bool InWin64(string p) => p.StartsWith(Win64, StringComparison.OrdinalIgnoreCase) && p.IndexOf('/', Win64.Length) < 0;
        var download = Stopwatch.StartNew();
        // The Common DLL goes through the same download as the AES extraction (one download, whoever is first).
        const string Common = "UnrealEditorFortnite-Common-Win64-Shipping.dll";
        // Named by the UEFN build itself, so the same stored manifest is picked (not another one of the release).
        var commonTask = UefnAesExtractor.DownloadAsync(rootDir, Http, Common, Log, false, default, uefn.Build);
        var (studioFiles, studioBytes) = await UefnAesExtractor.RestoreFilesAsync(await File.ReadAllBytesAsync(uefn.Path), binRoot,
            p => InWin64(p) && !p.EndsWith("/" + Common, StringComparison.OrdinalIgnoreCase)
                 && (p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".version", StringComparison.OrdinalIgnoreCase)),
            null, Log);
        var common = await commonTask;
        if (common.Build != uefn.Build) throw new InvalidOperationException($"Common DLL is from {common.Build}, not {uefn.Build}");
        var commonLink = Path.Combine(binRoot, Win64, Common);
        File.Delete(commonLink);
        File.CreateSymbolicLink(commonLink, common.LocalPath); // no 700 MB copy
        studioFiles.Add(Win64 + Common);
        if (common.Downloaded) studioBytes += new FileInfo(common.LocalPath).Length;
        long gameBytes = 0;
        var gameFiles = new List<string>();
        if (gameManifest != null && File.Exists(gameManifest))
        {
            var studioSet = new HashSet<string>(studioFiles, StringComparer.OrdinalIgnoreCase);
            (gameFiles, gameBytes) = await UefnAesExtractor.RestoreFilesAsync(await File.ReadAllBytesAsync(gameManifest), binRoot,
                p => InWin64(p) && p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !studioSet.Contains(p), null, Log);
        }
        var downloadSeconds = download.Elapsed.TotalSeconds;
        Log($"Files ready in {downloadSeconds:F1}s: {studioFiles.Count} UEFN + {gameFiles.Count} game file(s), " +
            $"{(studioBytes + gameBytes) / 1048576.0:F0} MB downloaded");

        var win64Dir = Path.Combine(binRoot, Win64);
        try
        {
            if (target != null)
            {
                var seconds = await RunGeneratorAsync(win64Dir, target, editorOnly: false);
                Log($"✓ {Path.GetFileName(target)}: download {downloadSeconds:F1}s, generation {seconds:F1}s, " +
                    $"total {watch.Elapsed.TotalSeconds:F1}s (UEFN {uefn.Build}); switching to it");
                UpdateTiming.Mark("mapping", gameBuild, $"download {downloadSeconds:F1}s, generation {seconds:F1}s");
            }
            if (editorTarget != null)
            {
                try
                {
                    var seconds = await RunGeneratorAsync(win64Dir, editorTarget, editorOnly: true);
                    Log($"✓ editor/{Path.GetFileName(editorTarget)} (with the editor-only properties): generation {seconds:F1}s, " +
                        $"total {watch.Elapsed.TotalSeconds:F1}s (UEFN {uefn.Build})");
                    UpdateTiming.Mark("editor-mapping", gameBuild, $"generation {seconds:F1}s");
                }
                catch (Exception ex) when (target != null)
                {
                    // The game mapping is made: still switch to it. The editor one is tried again later.
                    Log($"{gameBuild}: the editor mapping failed: {ex.Message}");
                    EditorFailedUntil[gameBuild] = DateTime.UtcNow + EditorRetryAfter;
                }
            }
        }
        finally
        {
            try { Directory.Delete(binRoot, true); } catch { }
        }
        if (provider != null) FileProviderFactory.ReloadMappings(provider, rootDir, gameBuild);
        UpdateTiming.Summarize("mapping", gameBuild);
    }

    /// <summary>Runs the generator on the DLLs in <paramref name="win64Dir"/> and saves the mapping as
    /// <paramref name="target"/>; with <paramref name="editorOnly"/> it keeps the editor-only properties.
    /// Returns the seconds the generator ran.</summary>
    private static async Task<double> RunGeneratorAsync(string win64Dir, string target, bool editorOnly)
    {
        var output = Path.Combine(WorkDir, "out", (editorOnly ? "editor_" : "") + Path.GetFileName(target));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.Delete(output);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("WINE") is { Length: > 0 } w ? w : "wine")
        {
            WorkingDirectory = WorkDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        var args = new List<string>
        {
            Path.Combine(WorkDir, ExeName), "--dir", WinePath(win64Dir), "--compression", "zstd",
            "--no-infer", "--no-wait", "--out", WinePath(output)
        };
        if (editorOnly) args.Add("--include-editor-only");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["WINEPREFIX"] = Path.Combine(WorkDir, "prefix");
        start.Environment["WINEDEBUG"] = "-all";
        start.Environment["HOME"] = WorkDir;

        var log = new StringBuilder();
        var generate = Stopwatch.StartNew();
        using (var process = new Process { StartInfo = start })
        {
            process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(90));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException("the generator ran for more than 90 minutes");
            }

            string text;
            lock (log) text = log.ToString();
            await File.WriteAllTextAsync(Path.Combine(WorkDir, editorOnly ? "last-run-editor.log" : "last-run.log"), text);
            if (process.ExitCode != 0 || !File.Exists(output))
            {
                var tail = string.Join(" | ", text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("[download]")).TakeLast(3));
                throw new InvalidOperationException($"the generator failed (exit {process.ExitCode}): {tail}");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(output, target + ".tmp", true);
        File.Move(target + ".tmp", target, true);
        return generate.Elapsed.TotalSeconds;
    }

    private static string WinePath(string unixPath) => "Z:" + Path.GetFullPath(unixPath).Replace('/', '\\');
}
