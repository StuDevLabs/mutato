using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Mutato.Cli.History;
using Mutato.Cli.Presentation;
using Mutato.Cli.Tracing;

namespace Mutato.Cli.Build;

/// <summary>What precompiling the suite did, or why it didn't run (<see cref="Off"/>).</summary>
/// <param name="Assemblies">Assemblies that now carry native code: <paramref name="FromCache"/>, <paramref name="Compiled"/>
/// and any already native (shipped that way, or left precompiled by an earlier run).</param>
/// <param name="FromCache">Assemblies taken from the cache, compiled by an earlier run.</param>
/// <param name="Compiled">Assemblies crossgen2 compiled this run: the ones new to the cache.</param>
/// <param name="Debug">Assemblies from a Debug build, left to the JIT (see <see cref="Precompile.AssemblyCode.Debug"/>).</param>
/// <param name="Failed">Assemblies crossgen2 couldn't compile. They stay IL and the JIT compiles them, as without
/// precompiling.</param>
/// <param name="Fetched">The crossgen2 version this run downloaded, the first time one is needed.</param>
/// <param name="Off">Why nothing was precompiled. Null when it ran.</param>
internal sealed record PrecompileOutcome(
    int Assemblies,
    int FromCache,
    int Compiled,
    int Debug,
    int Failed,
    TimeSpan Elapsed,
    string? Fetched,
    string? Off)
{
    public static PrecompileOutcome Skipped(string why, TimeSpan elapsed, string? fetched = null) =>
        new(0, 0, 0, 0, 0, elapsed, fetched, why);
}

/// <summary>
/// Precompiling the suite: after the build, crossgen2 compiles the assemblies in the tests' output folder to native
/// code (ReadyToRun), so the coverage worker, every warm worker and every cold one-shot of the run start from that
/// code instead of each JIT-compiling the same methods again. Every process of a run loads the same files (all
/// mutants are compiled into the one instrumented target and picked at runtime), so one compile serves the run.
/// <para>
/// Only optimized assemblies are compiled: packages, and the suite's own when it's built Release. A Debug build is
/// left to the JIT (see <see cref="AssemblyCode.Debug"/>), so it runs exactly as without precompiling. Images are
/// cached across runs by content in mutato's cache, so a run compiles only what is new to it: an assembly it hasn't
/// seen, or one the build changed. An image keeps its IL and metadata, and the runtime falls back to the JIT for any
/// method whose native code it can't use. The native code is crossgen2's, not the JIT's, and the two don't always
/// optimize alike: a box or an allocation the JIT folds away can stay in the image, so a test that counts allocations
/// can fail on it (<see cref="RedBaselineHint"/>).
/// </para>
/// <para>
/// crossgen2 isn't part of the SDK: the SDK restores it as a NuGet package (Microsoft.NETCore.App.Crossgen2.&lt;rid&gt;)
/// when a project publishes with PublishReadyToRun. mutato finds it in the NuGet packages folder, and otherwise
/// restores it once the same way, through the user's own NuGet sources. Anything that goes wrong turns precompiling
/// off for the run, never the run itself.
/// </para>
/// </summary>
internal static class Precompile
{
    /// <summary>How long a run waits for the one-time crossgen2 download.</summary>
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(120);

    /// <summary>A failed download isn't retried for this long: an offline machine would otherwise wait on it every
    /// run.</summary>
    private static readonly TimeSpan FetchBackoff = TimeSpan.FromHours(24);

    /// <summary>A crossgen2 that takes longer than this on one assembly is given up on.</summary>
    private static readonly TimeSpan CompileTimeout = TimeSpan.FromSeconds(180);

    /// <summary>A cached image no run has used for this long is deleted.</summary>
    private static readonly TimeSpan CacheExpiry = TimeSpan.FromDays(30);

    /// <summary>Precompiles the suite's output folder (<see cref="Run"/>) and says what it did. Off for the
    /// run, with a note, when crossgen2 can't be had or doesn't apply; the run goes on either way. A note already in
    /// <paramref name="offSaid"/> (another suite's) isn't said again. Returns how many assemblies it put native code
    /// in: 0 when it was off.</summary>
    public static int Suite(Activity? run, string tests, string? testsProject, ISet<string> offSaid,
        TimeProvider time, CancellationToken ct)
    {
        var phase = RunTrace.Phase(run, "precompile");
        // The one-time crossgen2 download restores from inside the test project, so it reads the repo's NuGet.config.
        var fetchDir = testsProject is { } tp
            ? Path.Combine(Path.GetDirectoryName(tp)!, "obj", "mutato", "crossgen2")
            : Path.Combine(HistoryStore.CacheRoot(), "precompile", "fetch");
        PrecompileOutcome outcome;
        try
        {
            outcome = Precompile.Run(tests, fetchDir, HistoryStore.CacheRoot(), time, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            outcome = PrecompileOutcome.Skipped(ex.Message, TimeSpan.Zero);
        }
        phase?.SetTag("assemblies", outcome.Assemblies);
        phase?.SetTag("cached", outcome.FromCache);
        phase?.SetTag("compiled", outcome.Compiled);
        phase?.SetTag("failed", outcome.Failed);
        phase?.SetTag("debug", outcome.Debug);
        phase?.SetTag("fetched", outcome.Fetched);
        phase?.SetTag("off", outcome.Off);
        phase?.Stop();

        var fetched = outcome.Fetched is { } version ? $"downloaded crossgen2 {version} (once); " : "";
        if (outcome.Off is { } why)
        {
            var off = $"  precompile: off this run — {fetched}{why}";
            if (offSaid.Add(off))
            {
                SetupLog.Line(off);
            }
            return 0;
        }
        var left = new List<string>();
        if (outcome.Debug > 0)
        {
            left.Add($"{outcome.Debug} Debug");
        }
        if (outcome.Failed > 0)
        {
            left.Add($"{outcome.Failed} failed");
        }
        var jit = left.Count > 0 ? $", {string.Join(" + ", left)} left to the JIT" : "";
        var seconds = $"{outcome.Elapsed.TotalSeconds:F1}s";
        SetupLog.Fact(SetupFact.Precompile,
            $"  precompile: {fetched}{outcome.Assemblies} assemblies native ({outcome.FromCache} from cache, "
            + $"{outcome.Compiled} compiled{jit}) in {seconds}",
            $"{outcome.Assemblies} assemblies native "
            + RunCards.Dim($"· {outcome.FromCache} cached · {outcome.Compiled} compiled{jit} · {seconds}"));
        return outcome.FromCache + outcome.Compiled;
    }

    /// <summary>For a red baseline in a suite that ran on <paramref name="precompiled"/> assemblies of precompiled
    /// code: that code may be what failed it. Null when nothing was precompiled.</summary>
    internal static string? RedBaselineHint(int precompiled) => precompiled == 0 ? null
        : $"precompiled: {precompiled} {(precompiled == 1 ? "assembly" : "assemblies")} of this suite ran as ReadyToRun "
            + "code, which doesn't always behave as the JIT's does (it can keep a box or an allocation the JIT folds "
            + "away): if `dotnet test` passes, try --no-precompile.";

    /// <summary>Precompiles the suite's output folder in place. <paramref name="fetchDir"/> is where the one-time
    /// crossgen2 download is restored from: inside the test project, so the restore reads the repo's NuGet
    /// configuration. <paramref name="cacheRoot"/> is mutato's cache (<see cref="HistoryStore.CacheRoot"/>), which
    /// keeps the images and where crossgen2 was found.</summary>
    public static PrecompileOutcome Run(string testDll, string fetchDir, string cacheRoot, TimeProvider time,
        CancellationToken ct = default)
    {
        var began = time.GetTimestamp();
        var testDir = Path.GetDirectoryName(Path.GetFullPath(testDll))!;
        if (Frameworks(Path.ChangeExtension(testDll, ".runtimeconfig.json")) is not { Count: > 0 } wanted)
        {
            return PrecompileOutcome.Skipped(
                "the tests have no runtimeconfig.json (not a .NET Core build)",
                time.GetElapsedTime(began));
        }
        if (BuildTooling.CandidateDotnetRoots(Environment.GetEnvironmentVariable, File.Exists) is not [var root, ..])
        {
            return PrecompileOutcome.Skipped("no dotnet installation found", time.GetElapsedTime(began));
        }
        var frameworkDirs = new List<string>();
        string? coreVersion = null;
        foreach (var (name, major) in wanted)
        {
            if (NewestInstalled(Path.Combine(root, "shared", name), major) is not { } dir)
            {
                return PrecompileOutcome.Skipped(
                    $"{name} {major}.x isn't installed under {root}",
                    time.GetElapsedTime(began));
            }
            frameworkDirs.Add(dir);
            if (name == CoreFramework)
            {
                coreVersion = Path.GetFileName(dir);
            }
        }
        if (coreVersion is null)
        {
            return PrecompileOutcome.Skipped(
                "the tests don't run on Microsoft.NETCore.App",
                time.GetElapsedTime(began));
        }
        // The images are for the runtime the suite's processes load, which is not always this process's or the
        // machine's: an x64 runtime under emulation on Arm64 can't load Arm64 code.
        var coreLib = Path.Combine(frameworkDirs[wanted.FindIndex(w => w.Name == CoreFramework)],
            "System.Private.CoreLib.dll");
        if (RuntimeArchitecture(coreLib) is not { } runtimeArch)
        {
            return PrecompileOutcome.Skipped(
                $"can't tell which architecture {coreLib} is for",
                time.GetElapsedTime(began));
        }
        if (Crossgen2Rid(runtimeArch, RuntimeInformation.RuntimeIdentifier) is not { } rid)
        {
            return PrecompileOutcome.Skipped(
                $"no crossgen2 for {runtimeArch.ToString().ToLowerInvariant()} on {RuntimeInformation.RuntimeIdentifier}",
                time.GetElapsedTime(began));
        }

        var host = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var tool = Crossgen2Pack.Resolve(rid, coreVersion, host, fetchDir, Path.Combine(cacheRoot, "precompile"), time,
            ct);
        if (tool.Path is not { } crossgen)
        {
            return PrecompileOutcome.Skipped(
                tool.Error ?? "crossgen2 not found",
                time.GetElapsedTime(began),
                tool.Fetched);
        }

        var cache = Path.Combine(cacheRoot, "precompile", "images", $"{tool.Version}-{rid}");
        Directory.CreateDirectory(cache);
        var (os, arch) = TargetOf(rid);
        var settings = new CompileSettings(crossgen, os, arch,
            [Path.Combine(testDir, "*.dll"), .. frameworkDirs.Select(d => Path.Combine(d, "*.dll"))]);

        int native = 0, fromCache = 0, compiled = 0, debug = 0, failed = 0;
        var toCompile = new List<(string Dll, string CachedAs)>();
        foreach (var dll in Directory.GetFiles(testDir, "*.dll"))
        {
            switch (Inspect(dll))
            {
                case AssemblyCode.Native:
                    native++;
                    continue;
                case AssemblyCode.Debug:
                    debug++;
                    continue;
                case AssemblyCode.None:
                    continue;
            }
            var image = Path.Combine(cache, CacheName(dll));
            if (!File.Exists(image))
            {
                if (!File.Exists(image + ".failed"))
                {
                    toCompile.Add((dll, image));
                }
            }
            else if (Try(() => Install(image, dll)))
            {
                Touch(image, time);
                fromCache++;
            }
            else
            {
                failed++;
            }
        }

        var parallel = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        Parallel.ForEach(toCompile, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct },
            job =>
            {
                var output = Path.Combine(testDir, "." + Path.GetFileName(job.Dll) + ".precompiled");
                var result = Compile(settings, job.Dll, output, time, ct);
                if (result == CompileResult.Compiled && Try(() => Keep(job.Dll, job.CachedAs, output)))
                {
                    Interlocked.Increment(ref compiled);
                    return;
                }
                TryDelete(output);
                if (result == CompileResult.Rejected)
                {
                    // Not tried again until the assembly changes (or the mark expires with the cache). A crossgen2
                    // that couldn't start, a cancelled run or a file step that failed is tried again next run.
                    Try(() => File.WriteAllText(job.CachedAs + ".failed", ""));
                }
                Interlocked.Increment(ref failed);
            });

        Prune(Path.Combine(cacheRoot, "precompile", "images"), time);
        return new PrecompileOutcome(native + fromCache + compiled, fromCache, compiled, debug, failed, time.GetElapsedTime(
            began),
            tool.Fetched, null);
    }

    private const string CoreFramework = "Microsoft.NETCore.App";

    internal sealed record CompileSettings(string Crossgen2, string TargetOs, string TargetArch, string[] References);

    /// <summary>What one crossgen2 process did with an assembly.</summary>
    internal enum CompileResult
    {
        Compiled,

        /// <summary>crossgen2 failed on it, or took over <see cref="CompileTimeout"/>: it would again, so the assembly
        /// is marked and not tried until it changes.</summary>
        Rejected,

        /// <summary>crossgen2 couldn't be started: nothing about the assembly, tried again next run.</summary>
        Unavailable,

        /// <summary>The run was cancelled while it compiled.</summary>
        Cancelled,
    }

    private static CompileResult Compile(CompileSettings s, string input, string output, TimeProvider time,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(s.Crossgen2)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in Crossgen2Args(s, input, output))
        {
            psi.ArgumentList.Add(arg);
        }
        try
        {
            using var p = Process.Start(psi)!;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!WaitOrKill(p, CompileTimeout, time, ct))
            {
                return ct.IsCancellationRequested ? CompileResult.Cancelled : CompileResult.Rejected;
            }
            return p.ExitCode == 0 && File.Exists(output) ? CompileResult.Compiled : CompileResult.Rejected;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return CompileResult.Unavailable;
        }
    }

    /// <summary>Waits for <paramref name="p"/> to exit by itself within <paramref name="timeout"/>; past it, or once
    /// <paramref name="ct"/> is cancelled, kills its process tree and waits for that instead. True when it exited by
    /// itself.</summary>
    private static bool WaitOrKill(Process p, TimeSpan timeout, TimeProvider time, CancellationToken ct)
    {
        using var expiry = new CancellationTokenSource(timeout, time);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
        try
        {
            p.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            return true;
        }
        catch (OperationCanceledException)
        {
            p.Kill(entireProcessTree: true);
            p.WaitForExit(TimeSpan.FromSeconds(10));
            return false;
        }
    }

    /// <summary>Keeps a freshly compiled image: in the cache under the content key <paramref name="cachedAs"/>, then
    /// in <paramref name="dll"/>'s place. Neither when the file no longer has the content the key was taken from: a
    /// build that rewrote it meanwhile had crossgen2 compile other IL than the key names.</summary>
    private static bool Keep(string dll, string cachedAs, string image)
    {
        if (Path.GetFileName(cachedAs) != CacheName(dll))
        {
            return false;
        }
        var staged = cachedAs + "." + Environment.ProcessId + ".tmp";
        File.Copy(image, staged, overwrite: true);
        File.Move(staged, cachedAs, overwrite: true);
        Replace(dll, image);
        return true;
    }

    /// <summary>One assembly per crossgen2 process, so one that fails leaves the others compiled.
    /// <c>--resilient</c> skips a method crossgen2 can't compile rather than failing the assembly; the JIT compiles
    /// that method at runtime.</summary>
    internal static IEnumerable<string> Crossgen2Args(CompileSettings s, string input, string output)
    {
        yield return input;
        yield return "-o:" + output;
        foreach (var r in s.References)
        {
            yield return "-r:" + r;
        }
        yield return "--targetos:" + s.TargetOs;
        yield return "--targetarch:" + s.TargetArch;
        yield return "-O";
        yield return "--resilient";
        yield return "--parallelism:2";
    }

    private static void Install(string image, string dll)
    {
        var staged = Path.Combine(Path.GetDirectoryName(dll)!, "." + Path.GetFileName(dll) + ".precompiled");
        File.Copy(image, staged, overwrite: true);
        Replace(dll, staged);
    }

    /// <summary>Puts <paramref name="image"/> in <paramref name="dll"/>'s place.
    /// <para>By renaming it over the file, never writing through it: a build can leave a hard link into the NuGet
    /// packages folder in the output, and writing through that would change the package for every project on the
    /// machine.</para>
    /// <para>Dated long ago, older than any source: the next build has to copy the IL back over it. A copy that skips
    /// unchanged files sees another size and time; one that copies only a newer source (a package's content item,
    /// PreserveNewest, such as xunit's test adapter) sees a newer source. With the file's own date the second kind
    /// would leave the image there, and the next run's build, which the remembered recheck fingerprints before
    /// precompiling, would differ from this one's.</para></summary>
    private static void Replace(string dll, string image)
    {
        File.SetLastWriteTimeUtc(image, ReplacedStamp);
        File.Move(image, dll, overwrite: true);
    }

    /// <summary>The date a precompiled file in the output folder carries (<see cref="Replace"/>).</summary>
    internal static readonly DateTime ReplacedStamp = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A file step that may fail on a file someone else holds or removed: the assembly it was for stays as it
    /// was, IL the JIT compiles, and the run goes on.</summary>
    private static bool Try(Action step) => Try(() =>
    {
        step();
        return true;
    });

    private static bool Try(Func<bool> step)
    {
        try
        {
            return step();
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Touch(string path, TimeProvider time)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, time.GetUtcNow().UtcDateTime);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Deletes images and failure marks no run has used for <see cref="CacheExpiry"/>, at most once a day:
    /// a package version the suites have moved past stops taking space.</summary>
    private static void Prune(string images, TimeProvider time)
    {
        var stamp = Path.Combine(images, ".pruned");
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (File.Exists(stamp) && now - File.GetLastWriteTimeUtc(stamp) < TimeSpan.FromDays(1))
            {
                return;
            }
            File.WriteAllText(stamp, "");
            var cutoff = now - CacheExpiry;
            foreach (var f in Directory.EnumerateFiles(images, "*", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(f) != ".pruned" && File.GetLastWriteTimeUtc(f) < cutoff)
                {
                    TryDelete(f);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>An assembly's image in the cache, by its content. The crossgen2 version and platform are the cache
    /// folder. An image doesn't depend on the assemblies it references: ReadyToRun code checks them when it loads, and
    /// the runtime JIT-compiles any method whose check fails.</summary>
    internal static string CacheName(string dll)
    {
        using var stream = File.OpenRead(dll);
        var hash = Convert.ToHexStringLower(SHA256.HashData(stream), 0, 16);
        return $"{Path.GetFileNameWithoutExtension(dll)}-{hash}.dll";
    }

    /// <summary>What a file in the output folder holds, for precompiling.</summary>
    internal enum AssemblyCode
    {
        /// <summary>Nothing crossgen2 takes: not managed, mixed-mode, a reference assembly or a satellite.</summary>
        None,

        /// <summary>Already precompiled: shipped that way, or left by an earlier run where the build didn't copy
        /// the IL back.</summary>
        Native,

        /// <summary>IL from an optimized build: compiled with <c>-O</c>.</summary>
        Optimized,

        /// <summary>IL from a build that disables optimizations (Debug): left to the JIT. The runtime never
        /// recompiles a Debug assembly's code once it has some, so its native code would be what runs for the whole
        /// process, and ReadyToRun code reaches statics and other assemblies through indirections the JIT doesn't need:
        /// a hot loop runs slower than JIT-compiled Debug code.
        /// Optimized ReadyToRun code doesn't have that cost, because the runtime recompiles hot methods (tiering). Left
        /// to the JIT, a Debug build also keeps exactly its Debug behaviour, a local living to the end of its method
        /// included.</summary>
        Debug,
    }

    /// <summary>What <paramref name="path"/> holds, read from its headers and its <c>DebuggableAttribute</c>.</summary>
    internal static AssemblyCode Inspect(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata || pe.PEHeaders.CorHeader is not { } cor)
            {
                return AssemblyCode.None;
            }
            // Before the IL-only test: a ReadyToRun image no longer says it is IL only.
            if (cor.ManagedNativeHeaderDirectory.Size != 0)
            {
                return AssemblyCode.Native;
            }
            if ((cor.Flags & CorFlags.ILOnly) == 0)
            {
                return AssemblyCode.None;
            }
            var md = pe.GetMetadataReader();
            if (!md.IsAssembly || !md.GetAssemblyDefinition().Culture.IsNil)
            {
                return AssemblyCode.None;
            }
            var optimize = true;
            foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = md.GetCustomAttribute(h);
                switch (AttributeName(md, attribute))
                {
                    case "System.Runtime.CompilerServices.ReferenceAssemblyAttribute":
                        return AssemblyCode.None;
                    case "System.Diagnostics.DebuggableAttribute":
                        optimize = !DisablesOptimizations(md.GetBlobBytes(attribute.Value));
                        break;
                }
            }
            return optimize ? AssemblyCode.Optimized : AssemblyCode.Debug;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return AssemblyCode.None;
        }
    }

    private static string? AttributeName(MetadataReader md, CustomAttribute attribute)
    {
        var parent = attribute.Constructor.Kind switch
        {
            HandleKind.MemberReference => md.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
            HandleKind.MethodDefinition => (EntityHandle)md
                    .GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
            _ => default,
        };
        return parent.Kind switch
        {
            HandleKind.TypeReference => md.GetTypeReference((TypeReferenceHandle)parent) is var t
                ? md.GetString(t.Namespace) + "." + md.GetString(t.Name)
                : null,
            HandleKind.TypeDefinition => md.GetTypeDefinition((TypeDefinitionHandle)parent) is var d
                ? md.GetString(d.Namespace) + "." + md.GetString(d.Name)
                : null,
            _ => null,
        };
    }

    /// <summary>The value of a <c>DebuggableAttribute</c>: either <c>(DebuggingModes)</c>, an int whose 0x100 bit is
    /// DisableOptimizations, or <c>(bool isJITTrackingEnabled, bool isJITOptimizerDisabled)</c>.</summary>
    internal static bool DisablesOptimizations(ReadOnlySpan<byte> value)
    {
        const int disableOptimizations = 0x100;
        // Prolog (01 00), the fixed arguments, then the named-argument count (2 bytes): 8 bytes for the enum form, 6
        // for the two bools.
        if (value.Length < 2 || value[0] != 1 || value[1] != 0)
        {
            return false;
        }
        return value.Length switch
        {
            8 => (BitConverter.ToInt32(value[2..6]) & disableOptimizations) != 0,
            6 => value[3] != 0,
            _ => false,
        };
    }

    /// <summary>The shared frameworks the tests run on, by name and major version, from their runtimeconfig.json.
    /// Empty when there is none (a .NET Framework build).</summary>
    internal static List<(string Name, int Major)> Frameworks(string runtimeConfig)
    {
        var list = new List<(string, int)>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(runtimeConfig),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("runtimeOptions", out var options)
                || options.ValueKind != JsonValueKind.Object)
            {
                return list;
            }
            var frameworks = options.TryGetProperty("frameworks", out var many) && many.ValueKind == JsonValueKind.Array
                ? many.EnumerateArray().ToList()
                : options.TryGetProperty("framework", out var one) ? [one] : [];
            foreach (var f in frameworks)
            {
                if (f.ValueKind == JsonValueKind.Object
                    && f.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                    && f.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String
                    && name.GetString() is { Length: > 0 } n
                    && Version.TryParse(version.GetString()!.Split('-')[0], out var v))
                {
                    list.Add((n, v.Major));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return list;
    }

    /// <summary>The newest installed version of a shared framework with <paramref name="major"/>, which is what the
    /// host rolls a test process forward to by default.</summary>
    internal static string? NewestInstalled(string frameworkRoot, int major)
    {
        if (!Directory.Exists(frameworkRoot))
        {
            return null;
        }
        return Directory.GetDirectories(frameworkRoot)
            .Select(d => (Dir: d, Version: Version.TryParse(Path.GetFileName(d), out var v) ? v : null))
            .Where(x => x.Version is { } v && v.Major == major)
            .OrderByDescending(x => x.Version)
            .Select(x => x.Dir)
            .FirstOrDefault();
    }

    /// <summary>The architecture a runtime runs as, from its precompiled CoreLib's PE header. Null when that isn't a
    /// ReadyToRun image (whose machine field is the architecture's) or names none mutato knows.</summary>
    internal static Architecture? RuntimeArchitecture(string coreLib)
    {
        try
        {
            using var fs = File.OpenRead(coreLib);
            using var pe = new PEReader(fs);
            return pe.PEHeaders.CorHeader is { ManagedNativeHeaderDirectory.Size: not 0 }
                ? MachineArchitecture((ushort)pe.PEHeaders.CoffHeader.Machine)
                : null;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The architecture of a ReadyToRun image's machine field, which off Windows is the PE machine XORed with
    /// a value for the OS (Linux 0x7B79, macOS 0x4644, FreeBSD 0xADC4, NetBSD 0x1993).</summary>
    internal static Architecture? MachineArchitecture(ushort machine)
    {
        foreach (var os in (ushort[])[0, 0x7B79, 0x4644, 0xADC4, 0x1993])
        {
            switch ((ushort)(machine ^ os))
            {
                case 0x8664:
                    return Architecture.X64;
                case 0xAA64:
                    return Architecture.Arm64;
                case 0x014C:
                    return Architecture.X86;
                case 0x01C4:
                    return Architecture.Arm;
            }
        }
        return null;
    }

    /// <summary>The runtime identifier of the crossgen2 that compiles for <paramref name="arch"/> on this OS: null where
    /// none ships.</summary>
    internal static string? Crossgen2Rid(Architecture arch, string runtimeIdentifier)
    {
        var cpu = arch switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => null,
        };
        if (cpu is null)
        {
            return null;
        }
        if (OperatingSystem.IsWindows())
        {
            return cpu is "x64" or "arm64" or "x86" ? "win-" + cpu : null;
        }
        if (OperatingSystem.IsMacOS())
        {
            return cpu is "x64" or "arm64" ? "osx-" + cpu : null;
        }
        if (OperatingSystem.IsLinux())
        {
            if (cpu == "x86")
            {
                return null;
            }
            return (runtimeIdentifier.Contains("musl", StringComparison.Ordinal) ? "linux-musl-" : "linux-") + cpu;
        }
        return null;
    }

    /// <summary>crossgen2's <c>--targetos</c> and <c>--targetarch</c> for a runtime identifier.</summary>
    internal static (string Os, string Arch) TargetOf(string rid)
    {
        var os = rid.StartsWith("win-", StringComparison.Ordinal) ? "windows"
            : rid.StartsWith("osx-", StringComparison.Ordinal) ? "osx"
                : "linux";
        return (os, rid[(rid.LastIndexOf('-') + 1)..]);
    }

    /// <summary>
    /// Where crossgen2 comes from. The SDK doesn't ship it: it restores the Microsoft.NETCore.App.Crossgen2.&lt;rid&gt;
    /// package when a project publishes ReadyToRun. mutato uses that package from the NuGet packages folder when any
    /// version for the suite's .NET major is there, and otherwise restores the version matching the installed runtime
    /// through a throwaway project, so the download goes through the user's NuGet sources and credentials. The path
    /// found is remembered in mutato's cache, so later runs don't look again.
    /// </summary>
    internal static class Crossgen2Pack
    {
        internal sealed record Found(string? Path, string? Version, string? Fetched, string? Error);

        /// <summary>crossgen2 for <paramref name="rid"/> and the runtime's major version. <paramref name="state"/>
        /// remembers where it was found, and a failed download for a day.</summary>
        public static Found Resolve(string rid, string runtimeVersion, string dotnetHost, string fetchDir,
            string state, TimeProvider time, CancellationToken ct)
        {
            var major = Version.Parse(runtimeVersion).Major;
            Directory.CreateDirectory(state);
            var memo = Path.Combine(state, $"crossgen2-{rid}-{major}.path");
            if (File.Exists(memo) && File.ReadAllText(memo).Trim() is { Length: > 0 } remembered
                && File.Exists(remembered))
            {
                return new Found(remembered, VersionOf(remembered), null, null);
            }
            if (InPackagesFolder(DefaultPackagesFolder(), rid, major) is { } cached)
            {
                File.WriteAllText(memo, cached);
                return new Found(cached, VersionOf(cached), null, null);
            }

            // Per restore: another project's NuGet configuration may have a source this one's lacks.
            var context = Convert.ToHexStringLower(
                SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(fetchDir))), 0, 8);
            var backoff = Path.Combine(state, $"crossgen2-{rid}-{runtimeVersion}-{context}.failed");
            if (File.Exists(backoff) && time.GetUtcNow().UtcDateTime - File.GetLastWriteTimeUtc(backoff) < FetchBackoff)
            {
                return new Found(null, null, null,
                    $"crossgen2 couldn't be downloaded earlier ({File.ReadAllText(backoff).Trim()}); retried a day later");
            }
            var (path, error) = Fetch(rid, runtimeVersion, dotnetHost, fetchDir, time, ct);
            if (path is null)
            {
                File.WriteAllText(backoff, error);
                return new Found(null, null, null, $"crossgen2 couldn't be downloaded ({error})");
            }
            TryDelete(backoff);
            File.WriteAllText(memo, path);
            return new Found(path, VersionOf(path), runtimeVersion, null);
        }

        private static string ExeName => OperatingSystem.IsWindows() ? "crossgen2.exe" : "crossgen2";

        /// <summary>The version folder two levels above <c>tools/crossgen2</c>.</summary>
        private static string VersionOf(string exe) =>
            Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(exe)))!;

        private static string DefaultPackagesFolder() =>
            Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } custom
                ? custom
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

        internal static string? InPackagesFolder(string packagesFolder, string rid, int major)
        {
            var package = Path.Combine(packagesFolder, "microsoft.netcore.app.crossgen2." + rid);
            if (!Directory.Exists(package))
            {
                return null;
            }
            return Directory.GetDirectories(package)
                .Select(
                    d => (Dir: d, Version: Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null))
                .Where(x => x.Version is { } v && v.Major == major)
                .OrderByDescending(x => x.Version)
                .Select(x => Path.Combine(x.Dir, "tools", ExeName))
                .FirstOrDefault(File.Exists);
        }

        /// <summary>The throwaway project the download restores. Its folder's Directory.Build.* and central package
        /// versions are kept out (on the command line, <see cref="RestoreArgs"/>): they belong to the repo's own
        /// projects, and a PackageDownload needs none of them.</summary>
        internal static string FetchProject(string rid, string version, int major) =>
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net{major}.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageDownload Include="Microsoft.NETCore.App.Crossgen2.{rid}" Version="[{version}]" />
              </ItemGroup>
            </Project>
            """;

        internal static string[] RestoreArgs(string project) =>
        [
            "restore", project, "-nologo", "-v:q", "--disable-build-servers",
            "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
            "-p:ImportDirectoryPackagesProps=false", "-p:ManagePackageVersionsCentrally=false",
        ];

        private static (string? Path, string Error) Fetch(string rid, string version, string dotnetHost,
            string fetchDir, TimeProvider time, CancellationToken ct)
        {
            try
            {
                Directory.CreateDirectory(fetchDir);
                var project = Path.Combine(fetchDir, "crossgen2-fetch.csproj");
                File.WriteAllText(project, FetchProject(rid, version, Version.Parse(version).Major));
                var psi = new ProcessStartInfo(dotnetHost)
                {
                    WorkingDirectory = fetchDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                foreach (var a in RestoreArgs(project))
                {
                    psi.ArgumentList.Add(a);
                }
                psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
                psi.Environment["DOTNET_NOLOGO"] = "1";
                using var p = Process.Start(psi)!;
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                if (!WaitOrKill(p, FetchTimeout, time, ct))
                {
                    // Cancelled: out of the run, and not remembered as a failed download.
                    ct.ThrowIfCancellationRequested();
                    return (null, $"restore took over {FetchTimeout.TotalSeconds:F0}s");
                }
                if (p.ExitCode != 0)
                {
                    var said = (Said(stdout) + "\n" + Said(stderr)).Split('\n',
                            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase));
                    return (null, said ?? $"restore exited {p.ExitCode}");
                }
                // Restore says where the packages folder is (a NuGet.config can move it).
                var assets = Path.Combine(fetchDir, "obj", "project.assets.json");
                using var doc = JsonDocument.Parse(File.ReadAllText(assets));
                foreach (var folder in doc.RootElement.GetProperty("packageFolders").EnumerateObject())
                {
                    if (InPackagesFolder(folder.Name, rid, Version.Parse(version).Major) is { } exe)
                    {
                        return (exe, "");
                    }
                }
                return (null, "restore succeeded but crossgen2 isn't in the packages folder");
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException
                or System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
            {
                return (null, ex.Message);
            }
        }

        /// <summary>What an exited restore wrote, or nothing when the pipe failed: the exit code says the rest.</summary>
        private static string Said(Task<string> read)
        {
            try
            {
                return read.GetAwaiter().GetResult();
            }
            catch (IOException)
            {
                return "";
            }
        }
    }
}
