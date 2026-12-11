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
/// </summary>
public static class WineMappingGenerator
{
    private const string ExeName = "UEFNStaticMappingsGenerator.exe";
    private static readonly ConcurrentDictionary<string, Task> Running = new(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>The name generated mappings had before (<c>FortniteGame_44_00_zs.usmap</c>), so one made
    /// under it is not made again.</summary>
    private static string? LegacyMappingPath(string rootDir, string gameBuild)
        => MappingService.ShortBuildName(gameBuild) is { } name ? Path.Combine(rootDir, "mappings", name + "_zs.usmap") : null;

    /// <summary>Starts generating the mapping of <paramref name="gameBuild"/> unless it exists or is being made.</summary>
    public static void EnsureAsync(IFileProvider provider, string rootDir, string? gameBuild)
    {
        if (string.IsNullOrWhiteSpace(gameBuild) || !Enabled) return;
        if (string.IsNullOrEmpty(rootDir)) rootDir = AppPaths.ProjectRoot;
        var target = OwnMappingPath(rootDir, gameBuild);
        if (target == null || File.Exists(target) || LegacyMappingPath(rootDir, gameBuild) is { } legacy && File.Exists(legacy)) return;
        var version = UefnAesExtractor.VersionOf(gameBuild) ?? gameBuild;

        Running.GetOrAdd(version, _ => Task.Run(async () =>
        {
            try
            {
                await GenerateAsync(provider, rootDir, gameBuild, target);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[mapgen] {gameBuild}: {ex.Message}");
            }
            finally
            {
                Running.TryRemove(version, out Task? _);
            }
        }));
    }

    private static async Task GenerateAsync(IFileProvider provider, string rootDir, string gameBuild, string target)
    {
        void Log(string m) => Console.WriteLine($"[mapgen] {m}");
        var watch = Stopwatch.StartNew();
        Log($"Generating the mapping of {gameBuild} from the UEFN DLLs (wine)...");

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
        var version = (UefnAesExtractor.VersionOf(gameBuild) ?? "x").Replace('.', '_');
        var binRoot = Path.Combine(WorkDir, "bin", version);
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

        var output = Path.Combine(WorkDir, "out", Path.GetFileName(target));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.Delete(output);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("WINE") is { Length: > 0 } w ? w : "wine")
        {
            WorkingDirectory = WorkDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in new[]
                 {
                     Path.Combine(WorkDir, ExeName), "--dir", WinePath(Path.Combine(binRoot, Win64)), "--compression", "zstd",
                     "--no-infer", "--no-wait", "--out", WinePath(output)
                 })
            start.ArgumentList.Add(arg);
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
            await File.WriteAllTextAsync(Path.Combine(WorkDir, "last-run.log"), text);
            if (process.ExitCode != 0 || !File.Exists(output))
            {
                var tail = string.Join(" | ", text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("[download]")).TakeLast(3));
                throw new InvalidOperationException($"the generator failed (exit {process.ExitCode}): {tail}");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(output, target + ".tmp", true);
        File.Move(target + ".tmp", target, true);
        Log($"✓ {Path.GetFileName(target)}: download {downloadSeconds:F1}s, generation {generate.Elapsed.TotalSeconds:F1}s, " +
            $"total {watch.Elapsed.TotalSeconds:F1}s (UEFN {uefn.Build}); switching to it");
        try { Directory.Delete(binRoot, true); } catch { }
        FileProviderFactory.ReloadMappings(provider, rootDir, gameBuild);
    }

    private static string WinePath(string unixPath) => "Z:" + Path.GetFullPath(unixPath).Replace('/', '\\');
}
