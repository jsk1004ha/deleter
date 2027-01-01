using System.Collections.Concurrent;

namespace ForceDeleter;

public enum SecureWipeFileStatus
{
    Completed,
    SkippedReparsePoint,
    Failed
}

public sealed record SecureWipeFileResult(SecureWipeFileStatus Status, string Message);

/// <summary>Content overwrite results, independent of whether the selected path was deleted.</summary>
public sealed class SecureWipeReport
{
    public bool Requested { get; init; }
    public int OverwrittenFiles { get; init; }
    public int SkippedLinks { get; init; }
    public int FailedFiles { get; init; }
    public int UnverifiedDirectories { get; init; }
    public IReadOnlyList<string> Failures { get; init; } = Array.Empty<string>();
    public bool HasFailures => FailedFiles > 0 || UnverifiedDirectories > 0;

    public string Describe()
    {
        if (!Requested) return string.Empty;
        string summary = $"Secure overwrite: {OverwrittenFiles} file(s) completed, {SkippedLinks} link(s) skipped, " +
            $"{FailedFiles} file(s) failed, {UnverifiedDirectories} directory scan(s) unverified.";
        return Failures.Count == 0 ? summary : summary + Environment.NewLine + string.Join(Environment.NewLine, Failures);
    }
}

/// <summary>
/// One entry per selected path, shared by parallel workers and later deletion tiers.
/// State space forms a finite join-semilattice:
///   ⊥ &lt; Failed &lt; { Completed, SkippedReparsePoint } (terminal top states).
/// </summary>
internal sealed class SecureWipeTracker
{
    private readonly ConcurrentDictionary<string, SecureWipeFileResult> _files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _scanFailures = new(StringComparer.Ordinal);
    private readonly object _renameGate = new();
    private int _fileCount;
    private int _scanFailureCount;

    public void Overwrite(string path, Action<string>? log)
    {
        string key = SecurityManager.ToLongPath(path);
        if (_files.TryGetValue(key, out var previous) && previous.Status != SecureWipeFileStatus.Failed)
            return;

        RecordLongKey(key, ForceDeleteEngine.SecureShredFile(path, log));
    }

    internal bool IsAlreadyTerminalLongKey(string longKey) =>
        _files.TryGetValue(longKey, out var previous) && previous.Status != SecureWipeFileStatus.Failed;

    /// <summary>
    /// Monotone lattice update: never downgrades a terminal state (Completed / SkippedReparsePoint) to Failed.
    /// </summary>
    internal void RecordLongKey(string longKey, SecureWipeFileResult next)
    {
        _files.AddOrUpdate(
            longKey,
            static (_, arg) =>
            {
                Interlocked.Increment(ref arg.Tracker._fileCount);
                return arg.Next;
            },
            static (_, prev, arg) => prev.Status != SecureWipeFileStatus.Failed ? prev : arg.Next,
            (Tracker: this, Next: next));
    }

    public bool WasOverwritten(string path) =>
        WasOverwrittenLongKey(SecurityManager.ToLongPath(path));

    internal bool WasOverwrittenLongKey(string longKey) =>
        _files.TryGetValue(longKey, out var entry) &&
        entry.Status == SecureWipeFileStatus.Completed;

    public void SkipLink(string path) =>
        SkipLinkLongKey(SecurityManager.ToLongPath(path));

    internal void SkipLinkLongKey(string longKey) =>
        RecordLongKey(longKey, new SecureWipeFileResult(SecureWipeFileStatus.SkippedReparsePoint, "Link target was not overwritten."));

    public void ScanFailed(string path, string message)
    {
        string key = SecurityManager.ToLongPath(path).TrimEnd('\\');
        _scanFailures.AddOrUpdate(
            key,
            static (_, arg) =>
            {
                Interlocked.Increment(ref arg.Tracker._scanFailureCount);
                return arg.Message;
            },
            static (_, _, arg) => arg.Message,
            (Tracker: this, Message: message));
    }

    public void ScanCompleted(string path)
    {
        if (_scanFailures.TryRemove(SecurityManager.ToLongPath(path).TrimEnd('\\'), out _))
            Interlocked.Decrement(ref _scanFailureCount);
    }

    /// <summary>
    /// O(1) atomic leaf-file key migration without O(N) dictionary snapshots.
    /// </summary>
    internal void RenameFileLongKey(string oldLongKey, string newLongKey)
    {
        if (string.Equals(oldLongKey, newLongKey, StringComparison.Ordinal))
            return;

        if (_files.TryRemove(oldLongKey, out var value))
        {
            Interlocked.Decrement(ref _fileCount);
            RecordLongKey(newLongKey, value);
        }
    }

    /// <summary>
    /// Collision-safe, self-rename-idempotent prefix &amp; exact key migration.
    /// Lock-free O(1) fast path for leaf entries and empty trackers; two-phase staged migration for subtrees.
    /// </summary>
    public void Renamed(string oldPath, string newPath)
    {
        string oldKey = SecurityManager.ToLongPath(oldPath).TrimEnd('\\');
        string newKey = SecurityManager.ToLongPath(newPath).TrimEnd('\\');
        if (string.Equals(oldKey, newKey, StringComparison.Ordinal))
            return;

        int filesNow = Volatile.Read(ref _fileCount);
        int scansNow = Volatile.Read(ref _scanFailureCount);
        if (filesNow == 0 && scansNow == 0)
            return;

        // Lock-free O(1) fast path when oldKey is a tracked leaf file and there are no directory scan failures:
        if (scansNow == 0 && _files.TryRemove(oldKey, out var directFile))
        {
            Interlocked.Decrement(ref _fileCount);
            RecordLongKey(newKey, directFile);
            return;
        }

        string prefix = oldKey + "\\";
        lock (_renameGate)
        {
            if (Volatile.Read(ref _fileCount) > 0)
            {
                List<(string OldKey, string NewKey, SecureWipeFileResult Value)>? fileMoves = null;
                foreach (var entry in _files)
                {
                    if (entry.Key.Equals(oldKey, StringComparison.Ordinal) ||
                        entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        fileMoves ??= new List<(string, string, SecureWipeFileResult)>();
                        fileMoves.Add((entry.Key, string.Concat(newKey, entry.Key.AsSpan(oldKey.Length)), entry.Value));
                    }
                }

                if (fileMoves != null)
                {
                    foreach (var move in fileMoves)
                    {
                        if (_files.TryRemove(move.OldKey, out _))
                            Interlocked.Decrement(ref _fileCount);
                    }
                    foreach (var move in fileMoves)
                        RecordLongKey(move.NewKey, move.Value);
                }
            }

            if (Volatile.Read(ref _scanFailureCount) > 0)
            {
                List<(string OldKey, string NewKey, string Value)>? scanMoves = null;
                foreach (var entry in _scanFailures)
                {
                    if (entry.Key.Equals(oldKey, StringComparison.Ordinal) ||
                        entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        scanMoves ??= new List<(string, string, string)>();
                        scanMoves.Add((entry.Key, string.Concat(newKey, entry.Key.AsSpan(oldKey.Length)), entry.Value));
                    }
                }

                if (scanMoves != null)
                {
                    foreach (var move in scanMoves)
                    {
                        if (_scanFailures.TryRemove(move.OldKey, out _))
                            Interlocked.Decrement(ref _scanFailureCount);
                    }
                    foreach (var move in scanMoves)
                    {
                        _scanFailures.AddOrUpdate(
                            move.NewKey,
                            static (_, arg) =>
                            {
                                Interlocked.Increment(ref arg.Tracker._scanFailureCount);
                                return arg.Val;
                            },
                            static (_, _, arg) => arg.Val,
                            (Tracker: this, Val: move.Value));
                    }
                }
            }
        }
    }

    public SecureWipeReport Snapshot()
    {
        int overwritten = 0, skipped = 0, failed = 0;
        List<string>? failures = null;

        foreach (var entry in _files)
        {
            switch (entry.Value.Status)
            {
                case SecureWipeFileStatus.Completed:
                    overwritten++;
                    break;
                case SecureWipeFileStatus.SkippedReparsePoint:
                    skipped++;
                    break;
                case SecureWipeFileStatus.Failed:
                    failed++;
                    failures ??= new List<string>();
                    failures.Add($"{entry.Key}: {entry.Value.Message}");
                    break;
            }
        }

        int unverified = 0;
        foreach (var scan in _scanFailures)
        {
            unverified++;
            failures ??= new List<string>();
            failures.Add($"{scan.Key}: {scan.Value}");
        }

        string[] sortedFailures;
        if (failures == null || failures.Count == 0)
        {
            sortedFailures = Array.Empty<string>();
        }
        else
        {
            failures.Sort(StringComparer.OrdinalIgnoreCase);
            sortedFailures = failures.ToArray();
        }

        return new SecureWipeReport
        {
            Requested = true,
            OverwrittenFiles = overwritten,
            SkippedLinks = skipped,
            FailedFiles = failed,
            UnverifiedDirectories = unverified,
            Failures = sortedFailures
        };
    }
}
