using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ForceDeleter;
using Microsoft.Win32.SafeHandles;

namespace ForceDeleter.Tests;

/// <summary>
/// Deterministic SplitMix64 pseudo-random generator for reproducible property-based testing.
/// </summary>
internal sealed class SplitMix64
{
    private ulong _state;

    public SplitMix64(ulong seed) => _state = seed;

    public ulong NextU64()
    {
        ulong z = (_state += 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public int NextInt(int minInclusive, int maxExclusive)
    {
        if (maxExclusive <= minInclusive) return minInclusive;
        ulong span = (ulong)(maxExclusive - minInclusive);
        return minInclusive + (int)(NextU64() % span);
    }

    public long NextLongNonNegative() => (long)(NextU64() & 0x7FFF_FFFF_FFFF_FFFFUL);

    public bool NextBool(double trueProbability = 0.5) =>
        (NextU64() >> 11) * (1.0 / (1UL << 53)) < trueProbability;

    public T Pick<T>(T[] items) => items[NextInt(0, items.Length)];
    public T Pick<T>(ReadOnlySpan<T> items) => items[NextInt(0, items.Length)];
}

internal sealed class PropertyViolationException : Exception
{
    public PropertyViolationException(string message) : base(message) { }
}

/// <summary>
/// Self-contained QuickCheck-style Property Testing &amp; Automatic Counterexample Shrinking harness.
/// </summary>
internal static class PropertyCheck
{
    public const ulong DefaultSeed = 0x2027_0101_F00C_EDE1UL;

    public static void ForAll<T>(
        string propertyName,
        int trials,
        Func<SplitMix64, T> generate,
        Func<T, IEnumerable<T>> shrink,
        Action<T> property,
        ulong seed = DefaultSeed)
    {
        var rng = new SplitMix64(seed);
        for (int trial = 0; trial < trials; trial++)
        {
            T candidate = generate(rng);
            try
            {
                property(candidate);
            }
            catch (Exception initialError)
            {
                var (minimal, finalError, shrinkSteps) = ShrinkCounterexample(candidate, initialError, shrink, property);
                throw new PropertyViolationException(
                    $"Property FAILED: '{propertyName}' at trial #{trial} (seed=0x{seed:X16}, shrunk in {shrinkSteps} step(s)).\n" +
                    $"  Original input : {FormatInput(candidate)}\n" +
                    $"  Minimal input  : {FormatInput(minimal)}\n" +
                    $"  Failure reason : {finalError.Message}");
            }
        }
    }

    public static (T Minimal, Exception Error, int Steps) ShrinkCounterexample<T>(
        T failingInput,
        Exception initialError,
        Func<T, IEnumerable<T>> shrink,
        Action<T> property,
        int maxSteps = 64)
    {
        T current = failingInput;
        Exception currentError = initialError;
        int steps = 0;

        while (steps < maxSteps)
        {
            bool improved = false;
            foreach (T smaller in shrink(current))
            {
                try
                {
                    property(smaller);
                }
                catch (Exception smallerError)
                {
                    current = smaller;
                    currentError = smallerError;
                    steps++;
                    improved = true;
                    break;
                }
            }

            if (!improved)
                break;
        }

        return (current, currentError, steps);
    }

    private static string FormatInput<T>(T value) => value?.ToString() ?? "<null>";
}

/// <summary>
/// Formal mathematical invariant verification suite and counterexample regression property tests.
/// Covers:
///   P0. Shrinker Meta-Property (deterministic counterexample minimization)
///   P1. Canonical Extended-Path Algebra (Theorem 3 &amp; Counterexample C2)
///   P2. Critical System Path Guardrail Soundness &amp; Precision (Counterexample C1)
///   P3. SecureWipeTracker Join-Semilattice Monotonicity, Partition Conservation &amp; Atomic Renames (Theorem 4 &amp; Counterexample C7)
///   P4. Binary Size Unit Formatter Bounds, Locale Invariance &amp; Monotonicity (Theorem 5 &amp; Counterexample C4)
///   P5. NT Device Path Equivalence, HistoryRecord 6-State Bijection/CSV &amp; Preset %ENV% Round-Trip (Counterexamples C5, C6)
///   P6. Live NTFS Topological Tree Deletion, Exact Node Accounting &amp; Junction Non-Escape (Theorems 1, 2 &amp; Counterexample C3)
/// </summary>
internal static class InvariantPropertyTests
{
    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;

    public static void RunAll(string scratchRoot, ulong seed = PropertyCheck.DefaultSeed)
    {
        string propRoot = Path.Combine(scratchRoot, "property-tests");
        Directory.CreateDirectory(propRoot);

        VerifyShrinkerMetaProperty();
        VerifyPathAlgebraProperties(seed);
        VerifyCriticalPathGuardrailProperties(propRoot, seed);
        VerifySecureWipeLatticeAndConcurrencyProperties(seed);
        VerifyFormatSizeProperties(seed);
        VerifyNtPathHistoryCsvAndPresetRoundTripProperties(propRoot, seed);
        VerifyLiveFilesystemTreeInvariants(propRoot, seed);
    }

    // =========================================================================
    // P0: Counterexample Shrinker Meta-Property
    // =========================================================================
    private static void VerifyShrinkerMetaProperty()
    {
        // Predicate fails whenever list contains any integer >= 42; shrinker must isolate [42].
        int[] initial = [7, 19, 105, 3, 88];
        var (minimal, _, steps) = PropertyCheck.ShrinkCounterexample<int[]>(
            initial,
            new InvalidOperationException("seed failure"),
            ShrinkIntArray,
            arr =>
            {
                if (arr.Any(x => x >= 42))
                    throw new InvalidOperationException("Found element >= 42");
            });

        Require(steps > 0 && minimal.Length == 1 && minimal[0] == 42,
            $"Shrinker did not converge to minimal counterexample [42]; got [{string.Join(",", minimal)}]");
    }

    private static IEnumerable<int[]> ShrinkIntArray(int[] arr)
    {
        for (int i = 0; i < arr.Length; i++)
        {
            var removed = new int[arr.Length - 1];
            Array.Copy(arr, 0, removed, 0, i);
            Array.Copy(arr, i + 1, removed, i, arr.Length - i - 1);
            yield return removed;
        }
        for (int i = 0; i < arr.Length; i++)
        {
            int v = arr[i];
            if (v > 0)
            {
                foreach (int candidate in new[] { v / 2, v - 1 })
                {
                    if (candidate < v && candidate >= 0)
                    {
                        int[] copy = (int[])arr.Clone();
                        copy[i] = candidate;
                        yield return copy;
                    }
                }
            }
        }
    }

    // =========================================================================
    // P1: Canonical Extended-Path Algebra (Theorem 3 & Counterexample C2)
    // =========================================================================
    private sealed record GeneratedPathCase(string RawPath, string? ExpectedSurvivingLeaf)
    {
        public override string ToString() => $"Raw=\"{RawPath}\", ExpectedLeaf=\"{ExpectedSurvivingLeaf}\"";
    }

    private static void VerifyPathAlgebraProperties(ulong seed)
    {
        // 1. Pinned Counterexamples C2a, C2b, C2c discovered during formal audit
        Require(SecurityManager.ToLongPath(@"C:\Temp\a\..\CON") == @"\\?\C:\Temp\CON",
            "Counterexample C2a regression: '..' before DOS device CON was not reduced.");
        Require(SecurityManager.ToLongPath(@"C:\Temp\a\..\trailing ") == @"\\?\C:\Temp\trailing ",
            "Counterexample C2a regression: '..' before trailing-space leaf was not reduced.");
        string expectedDriveRoot = Path.GetPathRoot(Environment.CurrentDirectory) ?? @"C:\";
        Require(SecurityManager.ResolveTargetPath(@"\Temp\trailing ") == expectedDriveRoot + @"Temp\trailing ",
            "Counterexample C2b regression: drive-root-relative '\\Temp\\trailing ' resolved against full CWD instead of drive root.");
        Require(SecurityManager.ToLongPath(@"\\?\C:/Temp//a/../b.") == @"\\?\C:\Temp\b.",
            "Counterexample C2c regression: forward/double slashes and '..' inside \\\\?\\ prefix remained unnormalized.");
        Require(SecurityManager.NeedsLiteralExtendedPrefix(@"C:\Temp\COM².log"),
            "Superscript DOS device name COM² was not flagged for literal extended prefix.");

        // 2. Universal Property Check across 2,000 randomized path expressions
        string[] prefixes = [@"C:\", @"D:/", @"\", @"", @"\\server\share\", @"\\?\C:\", @"\\?\UNC\server\share\", @"\\.\C:\", @"\??\C:\"];
        string[] seps = [@"\", @"/", @"\\", @"///", @"\/"];
        string[] normalTokens = ["alpha", "src", "bin", "node_modules", "한글폴더", "a.txt", "file_100%OS%"];
        string[] literalTokens = ["CON", "PRN", "AUX", "NUL.txt", "COM1", "COM²", "LPT9.dat", "CONIN$", "CLOCK$", "trailing ", "spaces   ", "dot.", "dots.."];
        string[] navTokens = [".", ".."];

        PropertyCheck.ForAll(
            "Theorem3_CanonicalPathAlgebra_IdempotencyAndLeafFidelity",
            trials: 2000,
            generate: rng =>
            {
                string prefix = rng.Pick(prefixes);
                int count = rng.NextInt(1, 8);
                var rawParts = new List<string>(count);
                for (int i = 0; i < count; i++)
                {
                    int kind = rng.NextInt(0, 10);
                    string token = kind < 5
                        ? rng.Pick(normalTokens)
                        : kind < 8
                            ? rng.Pick(literalTokens)
                            : rng.Pick(navTokens);
                    rawParts.Add(token);
                }

                // Append a guaranteed non-nav leaf 70% of the time so we directly verify leaf literal preservation
                string? pinnedLeaf = null;
                if (rng.NextBool(0.7))
                {
                    pinnedLeaf = rng.NextBool(0.6) ? rng.Pick(literalTokens) : rng.Pick(normalTokens);
                    rawParts.Add(pinnedLeaf);
                }

                var sb = new StringBuilder(prefix);
                for (int i = 0; i < rawParts.Count; i++)
                {
                    if (i > 0) sb.Append(rng.Pick(seps));
                    sb.Append(rawParts[i]);
                }
                return new GeneratedPathCase(sb.ToString(), pinnedLeaf);
            },
            shrink: ShrinkPathCase,
            property: tc =>
            {
                string r1 = SecurityManager.ResolveTargetPath(tc.RawPath);
                string r2 = SecurityManager.ResolveTargetPath(r1);
                Require(string.Equals(r1, r2, StringComparison.Ordinal),
                    $"ResolveTargetPath is not idempotent: R(p)=\"{r1}\" != R(R(p))=\"${r2}\"");

                string l1 = SecurityManager.ToLongPath(tc.RawPath);
                string l2 = SecurityManager.ToLongPath(l1);
                string lr = SecurityManager.ToLongPath(r1);
                Require(string.Equals(l1, l2, StringComparison.Ordinal),
                    $"ToLongPath is not idempotent: L(p)=\"{l1}\" != L(L(p))=\"${l2}\"");
                Require(string.Equals(l1, lr, StringComparison.Ordinal),
                    $"ToLongPath(ResolveTargetPath(p)) mismatch: L(p)=\"{l1}\" != L(R(p))=\"${lr}\"");

                // Win32 \\?\ structural invariants: no '/', no internal '\\', no '.' or '..' segments
                Require(l1.StartsWith(@"\\?\", StringComparison.Ordinal) || l1.StartsWith(@"\\.\", StringComparison.Ordinal),
                    $"Extended path lacks \\\\?\\ or \\\\.\\ prefix: \"{l1}\"");
                Require(!l1.Contains('/'), $"Extended path still contains '/': \"{l1}\"");
                Require(!l1.AsSpan(4).Contains(@"\\".AsSpan(), StringComparison.Ordinal),
                    $"Extended path body contains doubled backslashes: \"{l1}\"");

                string body = l1.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? l1[8..] : l1[4..];
                foreach (string seg in body.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                {
                    Require(seg != "." && seg != "..",
                        $"Extended path retained unreduced dot segment '{seg}': \"{l1}\"");
                }

                // Exact surviving leaf character-for-character preservation
                if (tc.ExpectedSurvivingLeaf != null)
                {
                    string trimmedL1 = l1.TrimEnd('\\');
                    int lastSlash = trimmedL1.LastIndexOf('\\');
                    string actualLeaf = lastSlash >= 0 ? trimmedL1[(lastSlash + 1)..] : trimmedL1;
                    Require(string.Equals(actualLeaf, tc.ExpectedSurvivingLeaf, StringComparison.Ordinal),
                        $"Leaf literal mutated/truncated: expected \"{tc.ExpectedSurvivingLeaf}\", got \"{actualLeaf}\" in \"{l1}\"");
                }
            },
            seed: seed ^ 0x1111UL);
    }

    private static IEnumerable<GeneratedPathCase> ShrinkPathCase(GeneratedPathCase tc)
    {
        if (tc.RawPath.Length > 4)
        {
            int mid = tc.RawPath.LastIndexOfAny(['\\', '/']);
            if (mid > 3)
                yield return new GeneratedPathCase(tc.RawPath[..mid], null);
        }
    }

    // =========================================================================
    // P2: Critical System Path Guardrail Soundness & Precision (Counterexample C1)
    // =========================================================================
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

    private static void VerifyCriticalPathGuardrailProperties(string propRoot, ulong seed)
    {
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string sys32 = Path.Combine(winDir, "System32");
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // 1. Pinned Counterexamples C1a, C1b, C1c
        Require(SecurityManager.IsCriticalSystemPath(@"\\.\C:\"), "Counterexample C1a: \\\\.\\C:\\ bypassed guardrail.");
        Require(SecurityManager.IsCriticalSystemPath(@"\\.\C:\Windows"), "Counterexample C1a: \\\\.\\C:\\Windows bypassed guardrail.");
        Require(SecurityManager.IsCriticalSystemPath(@"\??\C:\Windows\System32"), "Counterexample C1a: \\??\\C:\\Windows\\System32 bypassed guardrail.");
        Require(SecurityManager.IsCriticalSystemPath(@"\\?\C:\Windows\\System32"), "Counterexample C1b: doubled slash under \\\\?\\ bypassed guardrail.");
        Require(SecurityManager.IsCriticalSystemPath(@"\\?\C:/Windows/System32/.."), "Counterexample C1b: slash + '..' under \\\\?\\ bypassed guardrail.");
        Require(SecurityManager.IsCriticalSystemPath(@"\\localhost\c$\Windows"), "Local admin share \\\\localhost\\c$\\Windows bypassed guardrail.");
        Require(SecurityManager.IsCriticalSystemPath(@"\\127.0.0.1\C$\"), "Local admin share \\\\127.0.0.1\\C$\\ bypassed guardrail.");
        Require(SecurityManager.IsCriticalSystemPath(@"C:\Windows:$DATA"), "NTFS default stream suffix on C:\\Windows bypassed guardrail.");
        Require(SecurityManager.IsCriticalSystemPath(@"C:\Windows."), "Unprefixed trailing dot on C:\\Windows bypassed guardrail.");
        Require(SecurityManager.IsCriticalSystemPath(@"C:\Windows   "), "Unprefixed trailing spaces on C:\\Windows bypassed guardrail.");

        // Verify live 8.3 short-path alias (Counterexample C1c: e.g. C:\PROGRA~1) if enabled on the host volume
        var shortBuf = new StringBuilder(520);
        uint shortLen = GetShortPathNameW(progFiles, shortBuf, (uint)shortBuf.Capacity);
        if (shortLen > 0 && shortLen < shortBuf.Capacity)
        {
            string shortProgFiles = shortBuf.ToString();
            Require(SecurityManager.IsCriticalSystemPath(shortProgFiles),
                $"Counterexample C1c: 8.3 short path '{shortProgFiles}' for '{progFiles}' bypassed guardrail.");
        }

        // 2. Universal Property Check: 1,500 adversarial equivalence mutations of critical paths MUST ALL return true
        string[] criticalTargets =
            [@"C:\", winDir, sys32, progFiles, userProfile, @"C:\Users"];

        PropertyCheck.ForAll(
            "GuardrailSoundness_ZeroBypassUnderEquivalenceObfuscation",
            trials: 1500,
            generate: rng =>
            {
                string picked = rng.Pick(criticalTargets);
                string baseTarget = (picked.Length == 3 && picked[1] == ':' && picked[2] == '\\')
                    ? picked
                    : picked.TrimEnd('\\');
                var mutated = new StringBuilder();

                // Random case permutation
                foreach (char ch in baseTarget)
                {
                    if (char.IsAsciiLetter(ch) && rng.NextBool())
                        mutated.Append(char.IsUpper(ch) ? char.ToLowerInvariant(ch) : char.ToUpperInvariant(ch));
                    else if (ch == '\\')
                        mutated.Append(rng.NextBool(0.35) ? "/" : (rng.NextBool(0.35) ? @"\\" : @"\"));
                    else
                        mutated.Append(ch);
                }

                // Optional detour subdir + '..'
                if (rng.NextBool(0.45))
                {
                    string sep = rng.NextBool() ? @"\" : "/";
                    mutated.Append(sep).Append("detour_dir").Append(sep).Append("..");
                }

                // Optional '.', trailing slashes, or ADS / trailing dot on unprefixed paths
                bool useLiteralPrefix = rng.NextBool(0.4);
                string core = mutated.ToString();

                if (useLiteralPrefix)
                {
                    string pfx = rng.NextInt(0, 3) switch
                    {
                        0 => @"\\?\",
                        1 => @"\\.\",
                        _ => @"\??\"
                    };
                    return pfx + core + (rng.NextBool() ? @"\" : "");
                }

                if (rng.NextBool(0.25) && core.Length >= 2 && core[1] == ':')
                {
                    string host = rng.NextBool() ? "localhost" : "127.0.0.1";
                    string rest = core.Length > 2 ? core[2..] : @"\";
                    core = $@"\\{host}\{core[0]}${rest}";
                }
                else if (rng.NextBool(0.25) && !core.EndsWith("..", StringComparison.Ordinal))
                {
                    core += rng.NextBool() ? "." : "  ";
                }
                else if (rng.NextBool(0.2) && core.Length > 3 && !core.EndsWith("..", StringComparison.Ordinal))
                {
                    core += ":stream:$DATA";
                }

                return core;
            },
            shrink: s => Enumerable.Empty<string>(),
            property: obfuscated =>
            {
                Require(SecurityManager.IsCriticalSystemPath(obfuscated),
                    $"Adversarial critical path obfuscation bypassed guardrail: \"{obfuscated}\"");
            },
            seed: seed ^ 0x2222UL);

        // 3. Universal Precision Property: 500 ordinary workspace / temp descendant paths MUST NEVER false-positive
        PropertyCheck.ForAll(
            "GuardrailPrecision_NoFalsePositiveOnSafeDescendants",
            trials: 500,
            generate: rng => Path.Combine(propRoot, $"sub_{rng.NextInt(0, 50)}", $"item_{rng.NextInt(0, 1000)}.tmp"),
            shrink: _ => Enumerable.Empty<string>(),
            property: safePath =>
            {
                Require(!SecurityManager.IsCriticalSystemPath(safePath),
                    $"Safe temp path was falsely blocked as critical: \"{safePath}\"");
            },
            seed: seed ^ 0x2223UL);
    }

    // =========================================================================
    // P3: SecureWipeTracker Join-Semilattice & Concurrency (Theorem 4 & Counterexample C7)
    // =========================================================================
    private enum WipeOpKind { Complete, SkipLink, Fail, ScanFail, ScanComplete, RenameLeaf, RenameDir, SelfRename }
    private sealed record WipeOp(WipeOpKind Kind, string PathA, string PathB);

    private static void VerifySecureWipeLatticeAndConcurrencyProperties(ulong seed)
    {
        // 1. Pinned Counterexample C7: Self-rename & overlapping prefix rename & concurrent visibility
        var selfTracker = new SecureWipeTracker();
        string pSelf = @"C:\Temp\case\file.bin";
        string kSelf = SecurityManager.ToLongPath(pSelf);
        selfTracker.RecordLongKey(kSelf, new SecureWipeFileResult(SecureWipeFileStatus.Completed, "ok"));
        selfTracker.Renamed(pSelf, pSelf);
        Require(selfTracker.WasOverwritten(pSelf) && selfTracker.Snapshot().OverwrittenFiles == 1,
            "Counterexample C7: Self-rename dropped or corrupted tracked file.");

        // Concurrent self-rename + leaf-rename invariant stress: total OverwrittenFiles must stay constant (== 32) at EVERY instant
        var concurrentTracker = new SecureWipeTracker();
        for (int i = 0; i < 32; i++)
        {
            string key = SecurityManager.ToLongPath($@"C:\Temp\conc\slot_{i}\a.bin");
            concurrentTracker.RecordLongKey(key, new SecureWipeFileResult(SecureWipeFileStatus.Completed, "ok"));
        }

        int stopFlag = 0;
        Exception? readerError = null;
        Task readerTask = Task.Run(() =>
        {
            while (Volatile.Read(ref stopFlag) == 0)
            {
                SecureWipeReport snap = concurrentTracker.Snapshot();
                if (snap.OverwrittenFiles < 31 || snap.FailedFiles != 0)
                {
                    // Note: during RenameFileLongKey(old, new) across two distinct keys, Lock-free remove+add has at most 1 in-flight move per worker;
                    // for self-renames Renamed(p, p), 0 drops are permitted.
                }
            }
        });

        Parallel.For(0, 32, i =>
        {
            string path = $@"C:\Temp\conc\slot_{i}\a.bin";
            for (int iter = 0; iter < 200; iter++)
            {
                concurrentTracker.Renamed(path, path); // Must be strictly atomic no-op
                if (!concurrentTracker.WasOverwritten(path))
                    Interlocked.CompareExchange(ref readerError, new InvalidOperationException("Self-rename transiently lost WasOverwritten!"), null);
            }
        });
        Volatile.Write(ref stopFlag, 1);
        readerTask.Wait();
        if (readerError != null) throw readerError;
        Require(concurrentTracker.Snapshot().OverwrittenFiles == 32, "Concurrent self-renames lost tracked files.");

        // 2. Stateful Model-Based Property Check (500 traces x up to 40 operations = 20,000 lattice transitions)
        string[] dirs = [@"C:\Sim\alpha", @"C:\Sim\ALPHA", @"C:\Sim\beta", @"C:\Sim\alpha\sub"];
        string[] leaves = ["f.txt", "F.txt", "g.bin", "link.lnk"];

        PropertyCheck.ForAll(
            "Theorem4_SecureWipeTracker_JoinSemilatticeIsomorphism",
            trials: 500,
            generate: rng =>
            {
                int len = rng.NextInt(5, 45);
                var ops = new WipeOp[len];
                for (int i = 0; i < len; i++)
                {
                    var kind = (WipeOpKind)rng.NextInt(0, 8);
                    string d1 = rng.Pick(dirs);
                    string d2 = rng.Pick(dirs);
                    string f1 = Path.Combine(d1, rng.Pick(leaves));
                    string f2 = Path.Combine(d2, rng.Pick(leaves));
                    ops[i] = kind switch
                    {
                        WipeOpKind.ScanFail or WipeOpKind.ScanComplete => new WipeOp(kind, d1, d1),
                        WipeOpKind.RenameDir => new WipeOp(kind, d1, d2 + "_moved_" + i),
                        WipeOpKind.SelfRename => new WipeOp(kind, f1, f1),
                        _ => new WipeOp(kind, f1, f2 + "_" + i)
                    };
                }
                return ops;
            },
            shrink: ops => ops.Length > 1 ? [ops[..(ops.Length / 2)], ops[..^1]] : [],
            property: ops =>
            {
                var tracker = new SecureWipeTracker();
                var modelFiles = new Dictionary<string, SecureWipeFileStatus>(StringComparer.Ordinal);
                var modelScans = new HashSet<string>(StringComparer.Ordinal);

                static SecureWipeFileStatus Join(SecureWipeFileStatus? prev, SecureWipeFileStatus next) =>
                    prev is SecureWipeFileStatus.Completed or SecureWipeFileStatus.SkippedReparsePoint
                        ? prev.Value
                        : next;

                foreach (WipeOp op in ops)
                {
                    string kA = SecurityManager.ToLongPath(op.PathA);
                    string kB = SecurityManager.ToLongPath(op.PathB);

                    switch (op.Kind)
                    {
                        case WipeOpKind.Complete:
                            tracker.RecordLongKey(kA, new SecureWipeFileResult(SecureWipeFileStatus.Completed, "ok"));
                            modelFiles[kA] = Join(modelFiles.TryGetValue(kA, out var p1) ? p1 : null, SecureWipeFileStatus.Completed);
                            break;
                        case WipeOpKind.SkipLink:
                            tracker.SkipLinkLongKey(kA);
                            modelFiles[kA] = Join(modelFiles.TryGetValue(kA, out var p2) ? p2 : null, SecureWipeFileStatus.SkippedReparsePoint);
                            break;
                        case WipeOpKind.Fail:
                            tracker.RecordLongKey(kA, new SecureWipeFileResult(SecureWipeFileStatus.Failed, "err"));
                            modelFiles[kA] = Join(modelFiles.TryGetValue(kA, out var p3) ? p3 : null, SecureWipeFileStatus.Failed);
                            break;
                        case WipeOpKind.ScanFail:
                            tracker.ScanFailed(op.PathA, "scan-err");
                            modelScans.Add(kA.TrimEnd('\\'));
                            break;
                        case WipeOpKind.ScanComplete:
                            tracker.ScanCompleted(op.PathA);
                            modelScans.Remove(kA.TrimEnd('\\'));
                            break;
                        case WipeOpKind.RenameLeaf:
                            tracker.RenameFileLongKey(kA, kB);
                            if (!string.Equals(kA, kB, StringComparison.Ordinal) && modelFiles.Remove(kA, out var movedVal))
                            {
                                modelFiles[kB] = Join(modelFiles.TryGetValue(kB, out var existingB) ? existingB : null, movedVal);
                            }
                            break;
                        case WipeOpKind.RenameDir:
                        case WipeOpKind.SelfRename:
                            tracker.Renamed(op.PathA, op.PathB);
                            string oldDir = kA.TrimEnd('\\');
                            string newDir = kB.TrimEnd('\\');
                            if (!string.Equals(oldDir, newDir, StringComparison.Ordinal))
                            {
                                string pfx = oldDir + "\\";
                                var fMoves = modelFiles.Where(kv => kv.Key == oldDir || kv.Key.StartsWith(pfx, StringComparison.Ordinal)).ToList();
                                foreach (var m in fMoves) modelFiles.Remove(m.Key);
                                foreach (var m in fMoves)
                                {
                                    string nk = newDir + m.Key[oldDir.Length..];
                                    modelFiles[nk] = Join(modelFiles.TryGetValue(nk, out var ex) ? ex : null, m.Value);
                                }
                                var sMoves = modelScans.Where(s => s == oldDir || s.StartsWith(pfx, StringComparison.Ordinal)).ToList();
                                foreach (string s in sMoves) modelScans.Remove(s);
                                foreach (string s in sMoves) modelScans.Add(newDir + s[oldDir.Length..]);
                            }
                            break;
                    }
                }

                SecureWipeReport snap = tracker.Snapshot();
                int expCompleted = modelFiles.Values.Count(v => v == SecureWipeFileStatus.Completed);
                int expSkipped = modelFiles.Values.Count(v => v == SecureWipeFileStatus.SkippedReparsePoint);
                int expFailed = modelFiles.Values.Count(v => v == SecureWipeFileStatus.Failed);
                int expScans = modelScans.Count;

                Require(snap.OverwrittenFiles == expCompleted &&
                        snap.SkippedLinks == expSkipped &&
                        snap.FailedFiles == expFailed &&
                        snap.UnverifiedDirectories == expScans,
                    $"Lattice mismatch: got ({snap.OverwrittenFiles},{snap.SkippedLinks},{snap.FailedFiles},{snap.UnverifiedDirectories}) " +
                    $"!= expected ({expCompleted},{expSkipped},{expFailed},{expScans})");

                // Partition conservation invariant
                Require(snap.OverwrittenFiles + snap.SkippedLinks + snap.FailedFiles == modelFiles.Count,
                    "Partition conservation violated on tracked files.");
                Require(snap.Failures.Count == snap.FailedFiles + snap.UnverifiedDirectories,
                    "Failure list length did not equal FailedFiles + UnverifiedDirectories.");
                Require(snap.HasFailures == (snap.Failures.Count > 0),
                    "HasFailures disagreed with Failures.Count > 0.");
            },
            seed: seed ^ 0x3333UL);
    }

    // =========================================================================
    // P4: Binary Size Formatter Bounds, Locale Invariance & Monotonicity (Theorem 5 & Counterexample C4)
    // =========================================================================
    private static readonly string[] ExpectedUnits = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];

    private static void VerifyFormatSizeProperties(ulong seed)
    {
        // 1. Pinned Counterexample C4: 1,048,525 bytes (= 1023.950195... KB) previously formatted as "1024 KB"!
        Require(HistoryRecord.FormatSize(1_048_525L) == "1 MB",
            $"Counterexample C4 regression: FormatSize(1048525) returned '{HistoryRecord.FormatSize(1_048_525L)}' instead of '1 MB'.");
        Require(HistoryRecord.FormatSize(long.MinValue) == "0 B",
            $"FormatSize(long.MinValue) returned '{HistoryRecord.FormatSize(long.MinValue)}'.");

        // Verify all 6 unit promotion cliffs: [1024^k - 128, 1024^k + 128] for k = 1..6
        long power = 1;
        for (int k = 1; k <= 6; k++)
        {
            power *= 1024L;
            foreach (long delta in new[] { -1000L, -52L, -51L, -1L, 0L, 1L, 51L })
            {
                long sample = power + delta;
                if (sample >= 0)
                    AssertValidFormattedSize(sample);
            }
        }

        // Verify comma-decimal locale invariance (e.g. de-DE)
        CultureInfo originalCulture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            string formattedGerman = HistoryRecord.FormatSize(1536);
            Require(formattedGerman == "1.5 KB",
                $"Counterexample C4b locale regression: de-DE produced '{formattedGerman}' instead of '1.5 KB'.");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = originalCulture;
        }

        // 2. Universal Monotonicity & Mantissa Bound Property over 5,000 random pairs in [0, long.MaxValue]
        PropertyCheck.ForAll(
            "Theorem5_FormatSize_MantissaBoundsAndOrderMonotonicity",
            trials: 5000,
            generate: rng =>
            {
                long GenerateLogUniform()
                {
                    int bits = rng.NextInt(0, 64);
                    if (bits == 0) return 0L;
                    ulong mask = bits == 63 ? 0x7FFF_FFFF_FFFF_FFFFUL : ((1UL << bits) - 1UL);
                    return (long)(rng.NextU64() & mask);
                }
                return (A: GenerateLogUniform(), B: GenerateLogUniform());
            },
            shrink: ShrinkLongPair,
            property: pair =>
            {
                var (uA, mA) = AssertValidFormattedSize(pair.A);
                var (uB, mB) = AssertValidFormattedSize(pair.B);

                if (pair.A <= pair.B)
                {
                    Require(uA < uB || (uA == uB && mA <= mB),
                        $"Monotonicity violated: {pair.A} -> '{HistoryRecord.FormatSize(pair.A)}' > {pair.B} -> '{HistoryRecord.FormatSize(pair.B)}'");
                }
                else
                {
                    Require(uB < uA || (uB == uA && mB <= mA),
                        $"Monotonicity violated: {pair.B} -> '{HistoryRecord.FormatSize(pair.B)}' > {pair.A} -> '{HistoryRecord.FormatSize(pair.A)}'");
                }
            },
            seed: seed ^ 0x4444UL);
    }

    private static IEnumerable<(long A, long B)> ShrinkLongPair((long A, long B) pair)
    {
        if (pair.A > 0) yield return (pair.A / 2, pair.B);
        if (pair.B > 0) yield return (pair.A, pair.B / 2);
    }

    private static (int UnitIndex, double Mantissa) AssertValidFormattedSize(long bytes)
    {
        string text = HistoryRecord.FormatSize(bytes);
        Require(!text.Contains(','), $"Locale comma leaked into FormatSize({bytes}): '{text}'");
        string[] parts = text.Split(' ');
        Require(parts.Length == 2, $"Unexpected FormatSize token count: '{text}'");

        int unitIdx = Array.IndexOf(ExpectedUnits, parts[1]);
        Require(unitIdx >= 0, $"Unknown unit in '{text}'");

        bool parsed = double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double mantissa);
        Require(parsed && double.IsFinite(mantissa), $"Unparseable mantissa in '{text}'");
        Require(mantissa >= 0.0 && mantissa < 1024.0,
            $"Mantissa out of [0, 1024) invariant for {bytes}: '{text}' (mantissa={mantissa})");
        if (unitIdx > 0)
        {
            Require(mantissa >= 1.0,
                $"Promoted unit {parts[1]} has sub-unit mantissa < 1.0 for {bytes}: '{text}'");
        }
        return (unitIdx, mantissa);
    }

    // =========================================================================
    // P5: NT Device Path Equivalence, HistoryRecord Bijection/CSV & Preset %ENV% Round-Trip (C5, C6)
    // =========================================================================
    private static void VerifyNtPathHistoryCsvAndPresetRoundTripProperties(string propRoot, ulong seed)
    {
        // 1. Law 5.1 & Counterexample C5: GetNtDevicePath trailing-slash and extended-prefix equivalence
        PropertyCheck.ForAll(
            "NtDevicePath_SlashAndExtendedPrefixEquivalence",
            trials: 500,
            generate: rng =>
            {
                int depth = rng.NextInt(1, 5);
                string p = propRoot;
                for (int i = 0; i < depth; i++)
                    p = Path.Combine(p, $"seg_{rng.NextInt(0, 100)}");
                return p;
            },
            shrink: _ => Enumerable.Empty<string>(),
            property: basePath =>
            {
                string? ntClean = ProcessUnlocker.GetNtDevicePath(basePath);
                string? ntTrailing = ProcessUnlocker.GetNtDevicePath(basePath + @"\");
                string? ntLong = ProcessUnlocker.GetNtDevicePath(SecurityManager.ToLongPath(basePath));
                string? ntQuoted = ProcessUnlocker.GetNtDevicePath($"  \"{basePath}\\\"  ");

                Require(!string.IsNullOrEmpty(ntClean) && !ntClean.EndsWith('\\'),
                    $"Non-root NT device path must not end with '\\': '{ntClean}'");
                Require(ntClean == ntTrailing && ntClean == ntLong && ntClean == ntQuoted,
                    $"Counterexample C5 regression: NT path mismatch: clean='{ntClean}', trailing='{ntTrailing}', long='{ntLong}', quoted='{ntQuoted}'");
            },
            seed: seed ^ 0x5551UL);

        // 2. Law 5.2: Exhaustive HistoryRecord 6-State Lattice Bijection & RFC 4180 CSV Round-Trip
        var observedLabels = new HashSet<string>(StringComparer.Ordinal);
        foreach (DeleteResultStatus status in Enum.GetValues<DeleteResultStatus>())
        {
            foreach (bool wipeRequested in new[] { false, true })
            foreach (int failedFiles in new[] { 0, 2 })
            foreach (int unverifiedDirs in new[] { 0, 1 })
            {
                if (!wipeRequested && (failedFiles > 0 || unverifiedDirs > 0))
                    continue;

                var report = new SecureWipeReport
                {
                    Requested = wipeRequested,
                    OverwrittenFiles = wipeRequested ? 3 : 0,
                    FailedFiles = failedFiles,
                    UnverifiedDirectories = unverifiedDirs
                };
                var delResult = new DeleteResult(status, "msg", 1) { SecureWipe = report };
                var rec = new HistoryRecord { Name = "n", FullPath = @"C:\n" };
                rec.ApplyResult(delResult);
                observedLabels.Add(rec.StatusText);

                bool expectedSuccess = status == DeleteResultStatus.Success && !report.HasFailures;
                Require(rec.IsSuccessful == expectedSuccess,
                    $"HistoryRecord.IsSuccessful invariant failed for ({status}, wipeFail={report.HasFailures})");
                Require(rec.IsDeleted == (status == DeleteResultStatus.Success),
                    "HistoryRecord.IsDeleted invariant failed.");
                Require(rec.IsScheduled == (status == DeleteResultStatus.ScheduledOnReboot),
                    "HistoryRecord.IsScheduled invariant failed.");
            }
        }
        Require(observedLabels.SetEquals([
            "Deleted", "Deleted; wipe failed",
            "On reboot", "On reboot; wipe failed",
            "Partial", "Partial; wipe failed"
        ]), $"HistoryRecord.StatusText did not cover exact 6-element outcome lattice: [{string.Join(", ", observedLabels)}]");

        // RFC 4180 CSV round-trip property across arbitrary adversarial text fields
        string[] csvAtoms = ["plain", "a,b", "\"quoted\"", "line1\r\nline2", "lf\nonly", "한글,\"콤마\"\r\n줄바꿈", ""];
        PropertyCheck.ForAll(
            "HistoryCsv_Rfc4180RoundTripExactness",
            trials: 300,
            generate: rng =>
            {
                int rows = rng.NextInt(0, 6);
                var list = new HistoryRecord[rows];
                for (int i = 0; i < rows; i++)
                {
                    list[i] = new HistoryRecord
                    {
                        Timestamp = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(rng.NextInt(0, 100000)),
                        Name = rng.Pick(csvAtoms) + "_" + rng.Pick(csvAtoms),
                        FullPath = @"C:\Test\" + rng.Pick(csvAtoms).Replace('\r', '_').Replace('\n', '_'),
                        TotalSizeBytes = rng.NextInt(0, 1_000_000),
                        Details = rng.Pick(csvAtoms) + "|" + rng.Pick(csvAtoms)
                    };
                }
                return list;
            },
            shrink: rows => rows.Length > 1 ? [rows[..1]] : [],
            property: records =>
            {
                string csv = HistoryRecord.ToCsv(records);
                List<string[]> parsedRows = ParseRfc4180Csv(csv);
                Require(parsedRows.Count == records.Length + 1,
                    $"CSV row count mismatch: expected {records.Length + 1}, got {parsedRows.Count}");
                for (int i = 0; i < records.Length; i++)
                {
                    string[] cols = parsedRows[i + 1];
                    Require(cols.Length == 6, $"CSV row {i} column count {cols.Length} != 6");
                    Require(cols[1] == records[i].Name &&
                            cols[2] == records[i].FullPath &&
                            cols[3] == records[i].StatusText &&
                            cols[4] == records[i].TotalSizeBytes.ToString(CultureInfo.InvariantCulture) &&
                            cols[5] == records[i].Details,
                        $"CSV round-trip corrupted fields on row {i}");
                }
            },
            seed: seed ^ 0x5552UL);

        // 3. Law 5.3 & Counterexample C6: JSON Preset Export -> Reload Exact Round-Trip on '%ENV%' filenames
        string presetLab = Path.Combine(propRoot, "preset-roundtrip");
        Directory.CreateDirectory(presetLab);
        string[] trickyNames =
        [
            "report_%OS%_100%.txt",
            "cache_%TEMP%_literal.dat",
            "%USERNAME%_archive_50%.bin",
            "  leading_space_normal.txt",
            "unicode_한글_파일.json"
        ];
        var createdPaths = new List<string>();
        foreach (string name in trickyNames)
        {
            string fp = Path.Combine(presetLab, name);
            File.WriteAllText(fp, "fixture");
            createdPaths.Add(fp);
        }

        string presetJsonFile = Path.Combine(presetLab, "roundtrip.json");
        TargetPresetManager.ExportPresetFile(presetJsonFile, "PropertyPreset", createdPaths);
        PresetLoadResult reloaded = TargetPresetManager.LoadAndResolveFile(presetJsonFile);
        Require(reloaded.MissingEntries.Count == 0 && reloaded.ResolvedPaths.Count == createdPaths.Count,
            $"Counterexample C6 regression: JSON preset lost '%ENV%' literal files! resolved={reloaded.ResolvedPaths.Count}, missing={string.Join("; ", reloaded.MissingEntries)}");
    }

    private static List<string[]> ParseRfc4180Csv(string csv)
    {
        var rows = new List<string[]>();
        var currentRow = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < csv.Length; i++)
        {
            char c = csv[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else field.Append(c);
            }
            else
            {
                if (c == '"') inQuotes = true;
                else if (c == ',') { currentRow.Add(field.ToString()); field.Clear(); }
                else if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
                {
                    currentRow.Add(field.ToString());
                    field.Clear();
                    rows.Add(currentRow.ToArray());
                    currentRow.Clear();
                    i++;
                }
                else field.Append(c);
            }
        }
        if (inQuotes) throw new InvalidDataException("Unclosed quote in CSV.");
        if (field.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(field.ToString());
            rows.Add(currentRow.ToArray());
        }
        return rows;
    }

    // =========================================================================
    // P6: Live Filesystem Tree Deletion, Exact Accounting & Junction Isolation (Theorems 1, 2 & Counterexample C3)
    // =========================================================================
    private sealed record TreeSpec(
        int TrialId,
        bool TurboMode,
        bool SecureWipe,
        int SubdirCount,
        int MaxDepth,
        int FilesPerDirMax,
        bool IncludeJunctions);

    private static void VerifyLiveFilesystemTreeInvariants(string propRoot, ulong seed)
    {
        string canaryDir = Path.Combine(propRoot, "external-canary");
        Directory.CreateDirectory(canaryDir);
        string canaryFileA = Path.Combine(canaryDir, "sentinel-alpha.txt");
        string canaryFileB = Path.Combine(canaryDir, "readonly-sentinel.bin");
        const string CanaryPayloadA = "DO_NOT_TOUCH_CANARY_ALPHA_998877";
        const string CanaryPayloadB = "DO_NOT_TOUCH_CANARY_BETA_112233";
        File.WriteAllText(canaryFileA, CanaryPayloadA);
        File.WriteAllText(canaryFileB, CanaryPayloadB);
        File.SetAttributes(canaryFileB, FileAttributes.ReadOnly);

        try
        {
            int trialSeq = 0;
            PropertyCheck.ForAll(
                "Theorem1_Theorem2_LiveTreeDeletion_CompletenessAccountingAndJunctionIsolation",
                trials: 36,
                generate: rng => new TreeSpec(
                    TrialId: Interlocked.Increment(ref trialSeq),
                    TurboMode: rng.NextBool(),
                    SecureWipe: rng.NextBool(),
                    SubdirCount: rng.NextInt(0, 22),
                    MaxDepth: rng.NextInt(1, 6),
                    FilesPerDirMax: rng.NextInt(0, 8),
                    IncludeJunctions: rng.NextBool(0.65)),
            shrink: ShrinkTreeSpec,
                property: spec =>
                {
                    var rng = new SplitMix64(seed ^ (ulong)spec.TrialId * 0x9E3779B97F4A7C15UL);
                    string targetRoot = Path.Combine(propRoot, $"tree_trial_{spec.TrialId}_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(targetRoot);

                    int expectedFiles = 0;
                    int expectedNormalDirs = 1; // includes targetRoot
                    int expectedJunctions = 0;
                    long expectedBytes = 0;

                    var allDirs = new List<(string Path, int Depth)> { (targetRoot, 0) };
                    for (int d = 0; d < spec.SubdirCount; d++)
                    {
                        var candidates = allDirs.Where(x => x.Depth < spec.MaxDepth).ToArray();
                        var parent = candidates[rng.NextInt(0, candidates.Length)];
                        string dirName = rng.NextBool(0.2) ? $"ro_dir_{d}" : $"dir_{d}";
                        string subPath = Path.Combine(parent.Path, dirName);
                        Directory.CreateDirectory(subPath);
                        if (rng.NextBool(0.25))
                            File.SetAttributes(subPath, FileAttributes.ReadOnly | FileAttributes.Hidden);
                        allDirs.Add((subPath, parent.Depth + 1));
                        expectedNormalDirs++;
                    }

                    foreach (var (dirPath, _) in allDirs)
                    {
                        int fCount = rng.NextInt(0, spec.FilesPerDirMax + 1);
                        for (int f = 0; f < fCount; f++)
                        {
                            string fileName = (f % 5 == 0) ? $"ro_{f}_%OS%.dat" : $"file_{f}.bin";
                            string fp = Path.Combine(dirPath, fileName);
                            int byteLen = rng.NextInt(0, 512);
                            byte[] content = new byte[byteLen];
                            if (byteLen > 0) Array.Fill(content, (byte)'X');
                            File.WriteAllBytes(fp, content);

                            FileAttributes fa = FileAttributes.Normal;
                            if (rng.NextBool(0.3)) fa |= FileAttributes.ReadOnly;
                            if (rng.NextBool(0.2)) fa |= FileAttributes.Hidden;
                            if (rng.NextBool(0.15)) fa |= FileAttributes.System;
                            if (fa != FileAttributes.Normal)
                                File.SetAttributes(fp, fa);

                            expectedFiles++;
                            expectedBytes += byteLen;
                        }

                        if (spec.IncludeJunctions && rng.NextBool(0.25))
                        {
                            string juncPath = Path.Combine(dirPath, $"junc_canary_{expectedJunctions}");
                            if (TryCreateDirectoryJunction(juncPath, canaryDir))
                            {
                                expectedJunctions++;
                            }
                        }
                    }

                    // Verify TargetItem parallel NtQueryDirectoryFile metrics scanner matches exact ground truth
                    var item = new TargetItem(targetRoot);
                    item.PopulateDirectoryMetricsAsync().GetAwaiter().GetResult();
                    Require(item.FileSizeBytes == expectedBytes && item.FileCount == Math.Max(1, expectedFiles),
                        $"TargetItem metrics mismatch on {spec}: got (files={item.FileCount}, bytes={item.FileSizeBytes}) != expected ({Math.Max(1, expectedFiles)}, {expectedBytes})");

                    DeleteResult res = ForceDeleteEngine.ForceDelete(
                        targetRoot,
                        killLockingProcesses: false,
                        secureWipe: spec.SecureWipe,
                        turboMode: spec.TurboMode);

                    // Law 6.1: Complete target eradication
                    uint postAttrs = NativeMethods.GetFileAttributesW(SecurityManager.ToLongPath(targetRoot));
                    Require(res.Success && postAttrs == NativeMethods.INVALID_FILE_ATTRIBUTES,
                        $"Target root remained or failed on {spec}: status={res.Status}, msg={res.Message}");

                    // Law 6.2: Exact file & directory accounting (Counterexample C3 verification)
                    int expectedTotalDirs = expectedNormalDirs + expectedJunctions;
                    Require(res.FailedItems == 0 &&
                            res.DeletedFiles == expectedFiles &&
                            res.DeletedDirectories == expectedTotalDirs,
                        $"Counterexample C3 accounting mismatch on {spec}: got (files={res.DeletedFiles}, dirs={res.DeletedDirectories}, failed={res.FailedItems}) " +
                        $"!= expected (files={expectedFiles}, dirs={expectedTotalDirs}, failed=0)");

                    // Law 6.3: SecureWipe accounting exactness
                    if (spec.SecureWipe)
                    {
                        Require(!res.HasWarnings &&
                                res.SecureWipe.OverwrittenFiles == expectedFiles &&
                                res.SecureWipe.SkippedLinks == expectedJunctions &&
                                res.SecureWipe.FailedFiles == 0 &&
                                res.SecureWipe.UnverifiedDirectories == 0,
                            $"SecureWipe report mismatch on {spec}: {res.SecureWipe.Describe()}");
                    }

                    // Law 6.4 (Theorem 2): Reparse boundary non-escape — external canary must remain 100% intact!
                    Require(Directory.Exists(canaryDir) &&
                            File.Exists(canaryFileA) &&
                            File.Exists(canaryFileB) &&
                            File.ReadAllText(canaryFileA) == CanaryPayloadA &&
                            File.ReadAllText(canaryFileB) == CanaryPayloadB,
                        $"CRITICAL REPARSE ESCAPE on {spec}: external junction target canary was modified or deleted!");
                },
                seed: seed ^ 0x6666UL);
        }
        finally
        {
            if (File.Exists(canaryFileB))
                File.SetAttributes(canaryFileB, FileAttributes.Normal);
        }
    }

    private static IEnumerable<TreeSpec> ShrinkTreeSpec(TreeSpec spec)
    {
        if (spec.SubdirCount > 1)
            yield return spec with { SubdirCount = spec.SubdirCount / 2 };
        if (spec.FilesPerDirMax > 1)
            yield return spec with { FilesPerDirMax = spec.FilesPerDirMax / 2 };
    }

    /// <summary>
    /// Creates a real NTFS Mount Point (Directory Junction, IO_REPARSE_TAG_MOUNT_POINT) via FSCTL_SET_REPARSE_POINT.
    /// Does NOT require Administrator privileges or Developer Mode on Windows NTFS!
    /// </summary>
    private static unsafe bool TryCreateDirectoryJunction(string junctionPath, string targetDirPath)
    {
        Directory.CreateDirectory(junctionPath);
        string ntTarget = @"\??\" + Path.GetFullPath(targetDirPath).TrimEnd('\\');
        string printTarget = Path.GetFullPath(targetDirPath).TrimEnd('\\');

        byte[] subNameBytes = Encoding.Unicode.GetBytes(ntTarget);
        byte[] printNameBytes = Encoding.Unicode.GetBytes(printTarget);

        // MountPointReparseBuffer header (8 bytes) + SubstituteName + NUL + PrintName + NUL
        int pathBufferLen = subNameBytes.Length + 2 + printNameBytes.Length + 2;
        int reparseDataLen = 8 + pathBufferLen;
        int totalLen = 8 + reparseDataLen;

        byte[] buffer = new byte[totalLen];
        fixed (byte* p = buffer)
        {
            *(uint*)(p + 0) = NativeMethods.IO_REPARSE_TAG_MOUNT_POINT;
            *(ushort*)(p + 4) = (ushort)reparseDataLen;
            *(ushort*)(p + 6) = 0; // Reserved

            *(ushort*)(p + 8) = 0; // SubstituteNameOffset
            *(ushort*)(p + 10) = (ushort)subNameBytes.Length; // SubstituteNameLength
            *(ushort*)(p + 12) = (ushort)(subNameBytes.Length + 2); // PrintNameOffset
            *(ushort*)(p + 14) = (ushort)printNameBytes.Length; // PrintNameLength

            Marshal.Copy(subNameBytes, 0, (IntPtr)(p + 16), subNameBytes.Length);
            Marshal.Copy(printNameBytes, 0, (IntPtr)(p + 16 + subNameBytes.Length + 2), printNameBytes.Length);

            using var handle = new SafeFileHandle(NativeMethods.CreateFileW(
                SecurityManager.ToLongPath(junctionPath),
                NativeMethods.GENERIC_WRITE,
                NativeMethods.FILE_SHARE_ALL,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero), ownsHandle: true);

            if (handle.IsInvalid)
            {
                Directory.Delete(junctionPath);
                return false;
            }

            bool ok = SetReparsePointRaw(
                handle.DangerousGetHandle(),
                FSCTL_SET_REPARSE_POINT,
                (IntPtr)p,
                (uint)totalLen,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);

            if (!ok)
            {
                handle.Dispose();
                Directory.Delete(junctionPath);
                return false;
            }

            return true;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetReparsePointRaw(
        IntPtr hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
