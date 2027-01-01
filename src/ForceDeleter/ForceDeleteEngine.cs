using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace ForceDeleter;

public enum DeleteResultStatus
{
    Success,
    ScheduledOnReboot,
    Failed
}

public sealed class DeleteResult
{
    public DeleteResultStatus Status { get; set; } = DeleteResultStatus.Success;
    public string Message { get; set; } = string.Empty;
    public int Tier { get; set; } = 1;
    public int DeletedFiles { get; set; }
    public int DeletedDirectories { get; set; }
    public int FailedItems { get; set; }
    public SecureWipeReport SecureWipe { get; set; } = new();
    public bool ScheduledForReboot => Status == DeleteResultStatus.ScheduledOnReboot;
    // Success describes unlinking; a requested overwrite can still have failed.
    public bool Success => Status == DeleteResultStatus.Success;
    public bool HasWarnings => !Success || SecureWipe.HasFailures;

    public DeleteResult() { }

    public DeleteResult(DeleteResultStatus status, string message, int tier)
    {
        Status = status;
        Message = message;
        Tier = tier;
    }

    public static implicit operator bool(DeleteResult? result) => result != null && result.Success;
}

/// <summary>
/// 최적화된 고속·강제 삭제 엔진.
/// 통합 기술 아키텍처:
/// - mtopolski/rmbrr: SetFileInformationByHandle POSIX 삭제 및 의존성 기반 병렬 작업 스케줄링
/// - zerx-lab/rmx: 네이티브 POSIX 언링크, 일시 점유 적응형 백오프 재시도, 비파괴 핸들 해제 우선 정책
/// - gabriel-sztejnworcel/ParallelDelete: BFS 파일 일괄 언링크 및 Bottom-Up(역순) 디렉터리 언링크(ERROR_DIR_NOT_EMPTY 100% 제거)
/// - Microsoft PowerToys / System Informer: NT 커널 디바이스 경로 기반 정밀 핸들 탐지 및 무지연 해제
/// - SuperDelete / NanaRun: 인프로세스 NULL DACL 및 TrustedInstaller 권한 상승
/// </summary>
public static class ForceDeleteEngine
{
    private const int ParallelThreshold = 32;
    private const int DirectoryQueryBufferSize = 64 * 1024;
    private const int FileWorkChunkSize = 32;
    private const int SmallWipeBufferSize = 64 * 1024;    // 64 KB
    private const int MediumWipeBufferSize = 256 * 1024;  // 256 KB
    private const int LargeWipeBufferSize = 1024 * 1024;  // 1 MB

    private static readonly byte[] SharedZeroBuffer = new byte[LargeWipeBufferSize];
    private static long _tempNameCounter = Environment.TickCount64 << 16;

    private static readonly int SsdMaxParallelism = Math.Clamp(Environment.ProcessorCount * 2, 4, 32);
    private static readonly int HddMaxParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
    private static readonly ConcurrentDictionary<string, int> DriveParallelismCache = new(StringComparer.OrdinalIgnoreCase);

    static ForceDeleteEngine()
    {
        PrivilegeManager.EnableAllPrivileges();
    }

    /// <summary>
    /// 드라이브의 스토리지 유형(NVMe/SSD, 회전식 HDD, 네트워크 드라이브)을 1회 조회·캐싱하여
    /// 헤드 경합 없는 최적 병렬도를 결정합니다.
    /// </summary>
    internal static int GetOptimalParallelism(string path)
    {
        try
        {
            string resolved = SecurityManager.ResolveTargetPath(path);
            if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return 4;

            if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal))
                resolved = resolved[4..];

            if (resolved.StartsWith(@"\\", StringComparison.Ordinal))
                return 4;

            string? root = Path.GetPathRoot(resolved);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
                return SsdMaxParallelism;

            string driveKey = root.EndsWith('\\') ? root : root + "\\";
            return DriveParallelismCache.GetOrAdd(driveKey, static key =>
            {
                if (NativeMethods.GetDriveTypeW(key) == NativeMethods.DRIVE_REMOTE)
                    return 4;

                string volumePath = @"\\.\" + key[..2];
                IntPtr hVol = NativeMethods.CreateFileW(
                    volumePath,
                    0,
                    NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    NativeMethods.OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (hVol == IntPtr.Zero || hVol == NativeMethods.INVALID_HANDLE_VALUE)
                    return SsdMaxParallelism;

                try
                {
                    var query = new NativeMethods.STORAGE_PROPERTY_QUERY
                    {
                        PropertyId = NativeMethods.StorageDeviceSeekPenaltyProperty,
                        QueryType = NativeMethods.PropertyStandardQuery
                    };

                    if (NativeMethods.DeviceIoControl(
                            hVol,
                            NativeMethods.IOCTL_STORAGE_QUERY_PROPERTY,
                            ref query,
                            (uint)Marshal.SizeOf<NativeMethods.STORAGE_PROPERTY_QUERY>(),
                            out NativeMethods.DEVICE_SEEK_PENALTY_DESCRIPTOR desc,
                            (uint)Marshal.SizeOf<NativeMethods.DEVICE_SEEK_PENALTY_DESCRIPTOR>(),
                            out _,
                            IntPtr.Zero) &&
                        desc.IncursSeekPenalty != 0)
                    {
                        return HddMaxParallelism;
                    }
                }
                finally
                {
                    NativeMethods.CloseHandle(hVol);
                }

                return SsdMaxParallelism;
            });
        }
        catch
        {
            return SsdMaxParallelism;
        }
    }

    private static ParallelOptions GetParallelOptionsForPath(string path) => new()
    {
        MaxDegreeOfParallelism = GetOptimalParallelism(path)
    };

    /// <summary>
    /// 파일 또는 폴더에 대한 강제 삭제 파이프라인을 실행합니다.
    /// </summary>
    public static DeleteResult ForceDelete(
        string targetPath,
        bool killLockingProcesses = true,
        bool secureWipe = false,
        bool turboMode = true,
        Action<string>? log = null)
    {
        var wipe = secureWipe ? new SecureWipeTracker() : null;
        DeleteResult result = ForceDeleteCore(targetPath, killLockingProcesses, wipe, turboMode, log);
        if (wipe != null)
        {
            result.SecureWipe = wipe.Snapshot();
            result.Message += Environment.NewLine + result.SecureWipe.Describe();
        }
        return result;
    }

    private static DeleteResult ForceDeleteCore(
        string targetPath,
        bool killLockingProcesses,
        SecureWipeTracker? wipe,
        bool turboMode,
        Action<string>? log)
    {
        var result = new DeleteResult();
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            result.Status = DeleteResultStatus.Failed;
            result.Message = "Target path is empty.";
            result.Tier = 0;
            return result;
        }

        string fullPath = SecurityManager.ResolveTargetPath(targetPath);
        string longPath = SecurityManager.ToLongPath(fullPath);

        uint attrs = GetAttributesWithAccessRecovery(longPath, log, out int attributeError);
        if (attrs == NativeMethods.INVALID_FILE_ATTRIBUTES)
        {
            return IsMissingError(attributeError)
                ? new DeleteResult(DeleteResultStatus.Success, "File or folder does not exist (already deleted).", 0)
                : AttributeReadFailure(fullPath, attributeError);
        }

        bool isDirectory = (attrs & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0;
        bool isReparsePoint = (attrs & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0;

        log?.Invoke($"\n[>>>] Starting force deletion for: {fullPath}");
        log?.Invoke($"[i] Target type: {(isDirectory ? (isReparsePoint ? "ReparsePoint/Junction" : "Directory") : "File")}, Turbo: {turboMode}");

        if (!isDirectory)
        {
            return DeleteSingleFile(fullPath, killLockingProcesses, wipe, turboMode, log);
        }

        // 심볼릭 링크 또는 정션(Junction) 디렉토리인 경우:
        // 원본 데이터 보호를 위해 내부 재귀 진입 없이 링크 자체만 제거 (rmx / rmbrr 안전 규정)
        if (isReparsePoint)
        {
            wipe?.SkipLink(fullPath);
            log?.Invoke($"[ReparsePoint] Unlinking directory junction/symlink without recursing: {fullPath}");
            if (UnlinkReparseDirectory(longPath, log))
            {
                result.Status = DeleteResultStatus.Success;
                result.DeletedDirectories = 1;
                result.Message = "Unlinked reparse point directory.";
                result.Tier = 1;
                return result;
            }
        }

        // Instant Detach: 동일 볼륨 내 임시 이름으로 원자적 이동(< 0.1ms)하여 사용자 경로를 즉시 해제
        string workingPath = fullPath;
        if (turboMode && !SecurityManager.NeedsLiteralExtendedPrefix(fullPath))
        {
            try
            {
                string? parentDir = Path.GetDirectoryName(fullPath.TrimEnd('\\', '/'));
                if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
                {
                    string detachedPath = Path.Combine(parentDir, $".__force_del_{NextFastToken()}");
                    string normPath = SecurityManager.ToLongPath(fullPath);
                    string normDetach = SecurityManager.ToLongPath(detachedPath);
                    if (NativeMethods.MoveFileExW(normPath, normDetach, 0))
                    {
                        wipe?.Renamed(workingPath, detachedPath);
                        workingPath = detachedPath;
                        log?.Invoke($"[⚡ Instant Detach] Folder decoupled in <0.1ms -> {Path.GetFileName(detachedPath)}");
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[!] Instant detach note: {ex.Message}");
            }
        }

        int treeDeletedFiles = 0;
        int treeDeletedDirs = 0;
        try
        {
            (treeDeletedFiles, treeDeletedDirs) = FastDeleteDirectoryTree(workingPath, killLockingProcesses, wipe, log);
        }
        catch (Exception ex)
        {
            wipe?.ScanFailed(workingPath, $"Tree processing did not finish: {ex.Message}");
            log?.Invoke($"[!] Fast tree deletion note: {ex.Message}");
        }

        string postCheckPath = SecurityManager.ToLongPath(workingPath);
        uint postAttrs = NativeMethods.GetFileAttributesW(postCheckPath);
        if (postAttrs == NativeMethods.INVALID_FILE_ATTRIBUTES)
        {
            int postError = Marshal.GetLastWin32Error();
            if (!IsMissingError(postError))
                return AttributeReadFailure(workingPath, postError);
            log?.Invoke("[✓] Directory completely wiped.");
            result.Status = DeleteResultStatus.Success;
            result.DeletedFiles = treeDeletedFiles;
            result.DeletedDirectories = Math.Max(1, treeDeletedDirs);
            result.Message = "Directory tree deleted at high speed.";
            result.Tier = 1;
            return result;
        }

        DeleteResult escalated = ForceDeleteSingleTarget(workingPath, isDirectory: true, killLockingProcesses, wipe, log);
        escalated.DeletedFiles += treeDeletedFiles;
        escalated.DeletedDirectories += treeDeletedDirs;
        return escalated;
    }

    private static DeleteResult DeleteSingleFile(
        string filePath,
        bool killLockingProcesses,
        SecureWipeTracker? wipe,
        bool turboMode,
        Action<string>? log)
    {
        string longPath = SecurityManager.ToLongPath(filePath);

        if (turboMode && wipe == null)
        {
            // Fast direct unlink
            if (NativeMethods.DeleteFileW(longPath))
            {
                log?.Invoke("[✓] Fast Path Success: File deleted immediately.");
                return new DeleteResult(DeleteResultStatus.Success, "Deleted via fast path.", 1) { DeletedFiles = 1 };
            }

            // Fast attribute strip + unlink
            SecurityManager.ClearAttributes(longPath);
            if (NativeMethods.DeleteFileW(longPath))
            {
                log?.Invoke("[✓] Fast Path Success: Deleted after clearing attributes.");
                return new DeleteResult(DeleteResultStatus.Success, "Deleted after attribute reset.", 1) { DeletedFiles = 1 };
            }

            // Fast NT / Handle POSIX unlink (rmbrr / rmx)
            if (LowLevelNtDelete(longPath, null))
            {
                log?.Invoke("[✓] Fast Path Success: Deleted using NT POSIX semantics.");
                return new DeleteResult(DeleteResultStatus.Success, "Deleted via NT POSIX disposition.", 1) { DeletedFiles = 1 };
            }

            // rmx 스타일 적응형 마이크로 백오프 재시도 (안티바이러스 / 검색 인덱서 일시 락 해제 대기)
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Thread.Sleep(attempt == 0 ? 5 : 15);
                if (NativeMethods.DeleteFileW(longPath) || LowLevelNtDelete(longPath, null))
                {
                    log?.Invoke($"[✓ rmx Retry] Deleted on attempt {attempt + 2} after transient lock release.");
                    return new DeleteResult(DeleteResultStatus.Success, "Deleted after transient lock release.", 1) { DeletedFiles = 1 };
                }
            }
        }

        // 완강한 단일 파일 다단계 에스컬레이션
        return ForceDeleteSingleTarget(filePath, isDirectory: false, killLockingProcesses, wipe, log);
    }

    private sealed class DirWorkNode
    {
        public required string LongPath;
        public DirWorkNode? Parent;
        public uint Attributes;
        public int PendingCount = 1;

        public string DisplayPath => LongPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            ? @"\\" + LongPath[8..]
            : LongPath.StartsWith(@"\\?\", StringComparison.Ordinal)
                ? LongPath[4..]
                : LongPath;
    }

    private readonly record struct FileEntryWork(string LongPath, uint Attributes)
    {
        public string DisplayPath => LongPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            ? @"\\" + LongPath[8..]
            : LongPath.StartsWith(@"\\?\", StringComparison.Ordinal)
                ? LongPath[4..]
                : LongPath;
    }

    private sealed class FileChunkWork
    {
        public required DirWorkNode Owner;
        public required List<FileEntryWork> Files;
    }

    private static string NextFastToken()
    {
        ulong val = unchecked((ulong)Interlocked.Increment(ref _tempNameCounter));
        // SplitMix64 bijection for collision-free hex token without BCrypt syscall overhead
        val ^= val >> 30;
        val *= 0xBF58476D1CE4E5B9UL;
        val ^= val >> 27;
        val *= 0x94D049BB133111EBUL;
        val ^= val >> 31;
        return val.ToString("x16");
    }

    /// <summary>
    /// 병렬 NtQueryDirectoryFile 탐색 + 부모 핸들 상대 NtOpenFile POSIX 언링크 + 원자적 참조 카운트 기반 Bottom-Up 디렉터리 제거.
    /// 모든 하위 항목과 자식 폴더가 완전히 비워진 시점(PendingCount == 0)에만 부모 폴더 제거가 실행됩니다.
    /// </summary>
    private static (int DeletedFiles, int DeletedDirectories) FastDeleteDirectoryTree(
        string rootDirPath,
        bool killLocks,
        SecureWipeTracker? wipe,
        Action<string>? log)
    {
        string longRoot = SecurityManager.ToLongPath(rootDirPath);
        uint rootAttrs = NativeMethods.GetFileAttributesW(longRoot);
        if (rootAttrs == NativeMethods.INVALID_FILE_ATTRIBUTES)
        {
            int error = Marshal.GetLastWin32Error();
            if (!IsMissingError(error))
                wipe?.ScanFailed(rootDirPath, $"Cannot inspect directory (Win32 {error}: {new Win32Exception(error).Message}).");
            return (0, 0);
        }

        if ((rootAttrs & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            wipe?.SkipLink(rootDirPath);
            bool unlinked = UnlinkReparseDirectory(longRoot, log);
            return (0, unlinked ? 1 : 0);
        }

        string trimmedLongRoot = longRoot.Length > 7 ? longRoot.TrimEnd('\\') : longRoot;

        var rootNode = new DirWorkNode
        {
            LongPath = trimmedLongRoot,
            Parent = null,
            Attributes = rootAttrs,
            PendingCount = 1
        };

        var dirQueue = new ConcurrentQueue<DirWorkNode>();
        var fileChunkQueue = new ConcurrentQueue<FileChunkWork>();
        dirQueue.Enqueue(rootNode);

        int activeWork = 1;
        int totalDeletedFiles = 0;
        int totalDeletedDirs = 0;
        int flushedNonEmptyWipes = 0;
        int maxWorkers = Math.Clamp(GetOptimalParallelism(rootDirPath), 2, 32);
        using var doneEvent = new ManualResetEventSlim(false);

        void WorkerLoop()
        {
            byte[] queryBuffer = ArrayPool<byte>.Shared.Rent(DirectoryQueryBufferSize);
            int localFiles = 0;
            int localDirs = 0;
            int localNonEmptyWipes = 0;
            try
            {
                while (true)
                {
                    if (fileChunkQueue.TryDequeue(out FileChunkWork? chunk))
                    {
                        List<FileEntryWork> list = chunk.Files;
                        for (int i = 0; i < list.Count; i++)
                        {
                            FileEntryWork item = list[i];
                            if (ProcessQueuedFile(item, killLocks, wipe, log, batchNoSyncFlush: true, out bool wroteData))
                            {
                                localFiles++;
                                if (wroteData) localNonEmptyWipes++;
                            }
                        }

                        CompleteDirNode(chunk.Owner, killLocks, log, ref localDirs);
                        if (Interlocked.Decrement(ref activeWork) == 0)
                        {
                            doneEvent.Set();
                            break;
                        }
                        continue;
                    }

                    if (dirQueue.TryDequeue(out DirWorkNode? dirNode))
                    {
                        ProcessDirectoryNodeNt(
                            dirNode,
                            queryBuffer,
                            dirQueue,
                            fileChunkQueue,
                            ref activeWork,
                            maxWorkers,
                            killLocks,
                            wipe,
                            log,
                            ref localFiles,
                            ref localDirs);

                        CompleteDirNode(dirNode, killLocks, log, ref localDirs);
                        if (Interlocked.Decrement(ref activeWork) == 0)
                        {
                            doneEvent.Set();
                            break;
                        }
                        continue;
                    }

                    if (Volatile.Read(ref activeWork) == 0)
                        break;

                    Thread.SpinWait(24);
                    if (dirQueue.IsEmpty && fileChunkQueue.IsEmpty && Volatile.Read(ref activeWork) > 0)
                        Thread.Yield();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(queryBuffer);
                if (localFiles != 0)
                    Interlocked.Add(ref totalDeletedFiles, localFiles);
                if (localDirs != 0)
                    Interlocked.Add(ref totalDeletedDirs, localDirs);
                if (localNonEmptyWipes != 0)
                    Interlocked.Add(ref flushedNonEmptyWipes, localNonEmptyWipes);
            }
        }

        var workerTasks = new Task[maxWorkers - 1];
        for (int i = 0; i < workerTasks.Length; i++)
            workerTasks[i] = Task.Run(WorkerLoop);

        WorkerLoop();
        doneEvent.Wait();
        Task.WaitAll(workerTasks);

        // Group-commit durability barrier: flush volume/parent journal & storage write cache once for the entire tree
        if (wipe != null && Volatile.Read(ref flushedNonEmptyWipes) > 0)
        {
            FlushParentDirectoryBarrier(trimmedLongRoot);
        }

        return (Volatile.Read(ref totalDeletedFiles), Volatile.Read(ref totalDeletedDirs));
    }

    private static void FlushParentDirectoryBarrier(string trimmedLongRoot)
    {
        int lastSep = trimmedLongRoot.LastIndexOf('\\');
        if (lastSep <= 3)
            return;

        string parentLong = trimmedLongRoot[..lastSep];
        if (parentLong.EndsWith(':'))
            parentLong += "\\";

        IntPtr hParent = NativeMethods.CreateFileW(
            parentLong,
            NativeMethods.GENERIC_WRITE,
            NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);

        if (hParent != IntPtr.Zero && hParent != NativeMethods.INVALID_HANDLE_VALUE)
        {
            try
            {
                _ = NativeMethods.FlushFileBuffers(hParent);
            }
            finally
            {
                NativeMethods.CloseHandle(hParent);
            }
        }
    }

    private static unsafe void ProcessDirectoryNodeNt(
        DirWorkNode node,
        byte[] buffer,
        ConcurrentQueue<DirWorkNode> dirQueue,
        ConcurrentQueue<FileChunkWork> fileChunkQueue,
        ref int activeWork,
        int maxWorkers,
        bool killLocks,
        SecureWipeTracker? wipe,
        Action<string>? log,
        ref int localFiles,
        ref int localDirs)
    {
        IntPtr hDir = NativeMethods.CreateFileW(
            node.LongPath,
            NativeMethods.FILE_LIST_DIRECTORY | NativeMethods.SYNCHRONIZE,
            NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (hDir == IntPtr.Zero || hDir == NativeMethods.INVALID_HANDLE_VALUE)
        {
            int error = Marshal.GetLastWin32Error();
            if (!IsMissingError(error))
                wipe?.ScanFailed(node.DisplayPath, $"Cannot enumerate directory (Win32 {error}: {new Win32Exception(error).Message}).");
            return;
        }

        List<FileEntryWork>? pendingChunk = null;
        int inlineUnlinkedInDir = 0;

        try
        {
            bool restart = true;
            int lastStatus = NativeMethods.STATUS_SUCCESS;

            fixed (byte* pBuf = buffer)
            {
                while (true)
                {
                    lastStatus = NativeMethods.NtQueryDirectoryFile(
                        hDir,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        out _,
                        pBuf,
                        (uint)buffer.Length,
                        NativeMethods.FileFullDirectoryInformation,
                        ReturnSingleEntry: false,
                        IntPtr.Zero,
                        RestartScan: restart);

                    restart = false;
                    if (lastStatus != NativeMethods.STATUS_SUCCESS)
                        break;

                    byte* entry = pBuf;
                    while (true)
                    {
                        uint nextOffset = *(uint*)entry;
                        uint attrs = *(uint*)(entry + 56);
                        uint nameByteLen = *(uint*)(entry + 60);
                        char* namePtr = (char*)(entry + NativeMethods.FileFullDirInfoNameOffset);
                        int charLen = (int)(nameByteLen >> 1);

                        bool isDot = (charLen == 1 && namePtr[0] == '.') ||
                                     (charLen == 2 && namePtr[0] == '.' && namePtr[1] == '.');

                        if (!isDot && charLen > 0)
                        {
                            bool isSubDir = (attrs & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0;
                            bool isReparse = (attrs & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0;

                            if (isSubDir)
                            {
                                string childLong = TargetItem.ConcatLongChild(node.LongPath, namePtr, charLen);
                                if (isReparse)
                                {
                                    if (wipe != null)
                                    {
                                        wipe.SkipLinkLongKey(childLong);
                                    }
                                    if (UnlinkReparseDirectory(childLong, log))
                                        localDirs++;
                                }
                                else
                                {
                                    var childNode = new DirWorkNode
                                    {
                                        LongPath = childLong,
                                        Parent = node,
                                        Attributes = attrs,
                                        PendingCount = 1
                                    };
                                    Interlocked.Increment(ref node.PendingCount);
                                    Interlocked.Increment(ref activeWork);
                                    dirQueue.Enqueue(childNode);
                                }
                            }
                            else if (wipe == null &&
                                     (inlineUnlinkedInDir < 64 || Volatile.Read(ref activeWork) >= maxWorkers))
                            {
                                if (TryRelativeNtUnlinkFile(hDir, namePtr, (ushort)nameByteLen, attrs))
                                {
                                    inlineUnlinkedInDir++;
                                    localFiles++;
                                }
                                else
                                {
                                    string childLong = TargetItem.ConcatLongChild(node.LongPath, namePtr, charLen);
                                    EnqueueFileForWorker(node, ref pendingChunk, fileChunkQueue, ref activeWork,
                                        new FileEntryWork(childLong, attrs));
                                }
                            }
                            else
                            {
                                string childLong = TargetItem.ConcatLongChild(node.LongPath, namePtr, charLen);
                                EnqueueFileForWorker(node, ref pendingChunk, fileChunkQueue, ref activeWork,
                                    new FileEntryWork(childLong, attrs));
                            }
                        }

                        if (nextOffset == 0)
                            break;
                        entry += nextOffset;
                    }
                }
            }

            if (lastStatus is NativeMethods.STATUS_NO_MORE_FILES or NativeMethods.STATUS_NO_SUCH_FILE)
            {
                wipe?.ScanCompleted(node.DisplayPath);
            }
            else if (lastStatus != NativeMethods.STATUS_SUCCESS)
            {
                int win32Err = (int)NativeMethods.RtlNtStatusToDosError(lastStatus);
                wipe?.ScanFailed(node.DisplayPath, $"Directory enumeration was interrupted (Win32 {win32Err}: {new Win32Exception(win32Err).Message}).");
            }
        }
        finally
        {
            NativeMethods.CloseHandle(hDir);
        }

        if (pendingChunk is { Count: > 0 })
        {
            Interlocked.Increment(ref node.PendingCount);
            Interlocked.Increment(ref activeWork);
            fileChunkQueue.Enqueue(new FileChunkWork { Owner = node, Files = pendingChunk });
        }
    }

    private static void EnqueueFileForWorker(
        DirWorkNode owner,
        ref List<FileEntryWork>? pendingChunk,
        ConcurrentQueue<FileChunkWork> fileChunkQueue,
        ref int activeWork,
        FileEntryWork entry)
    {
        pendingChunk ??= new List<FileEntryWork>(FileWorkChunkSize);
        pendingChunk.Add(entry);
        if (pendingChunk.Count >= FileWorkChunkSize)
        {
            Interlocked.Increment(ref owner.PendingCount);
            Interlocked.Increment(ref activeWork);
            fileChunkQueue.Enqueue(new FileChunkWork { Owner = owner, Files = pendingChunk });
            pendingChunk = null;
        }
    }

    private static unsafe bool TryRelativeNtUnlinkFile(
        IntPtr hParentDir,
        char* fileNamePtr,
        ushort fileNameByteLen,
        uint fileAttributes)
    {
        var ustr = new NativeMethods.UNICODE_STRING_RAW
        {
            Length = fileNameByteLen,
            MaximumLength = fileNameByteLen,
            Buffer = fileNamePtr
        };

        var oa = new NativeMethods.OBJECT_ATTRIBUTES
        {
            Length = sizeof(NativeMethods.OBJECT_ATTRIBUTES),
            RootDirectory = hParentDir,
            ObjectName = &ustr,
            Attributes = 0,
            SecurityDescriptor = IntPtr.Zero,
            SecurityQualityOfService = IntPtr.Zero
        };

        bool isReadOnly = (fileAttributes & NativeMethods.FILE_ATTRIBUTE_READONLY) != 0;
        int openStatus = NativeMethods.NtOpenFile(
            out IntPtr hFile,
            NativeMethods.DELETE,
            ref oa,
            out NativeMethods.IO_STATUS_BLOCK ioStatus,
            NativeMethods.FILE_SHARE_ALL,
            NativeMethods.FILE_NON_DIRECTORY_FILE | NativeMethods.FILE_OPEN_REPARSE_POINT |
                NativeMethods.FILE_OPEN_FOR_BACKUP_INTENT);

        // Some volumes reject NtOpenFile(DELETE) on ReadOnly entries with STATUS_CANNOT_DELETE before
        // FileDispositionInformationEx(IGNORE_READONLY) can run; clear attributes relative to hParentDir first.
        if ((openStatus != NativeMethods.STATUS_SUCCESS || hFile == IntPtr.Zero) && isReadOnly)
        {
            if (NativeMethods.NtOpenFile(
                    out IntPtr hAttr,
                    NativeMethods.FILE_WRITE_ATTRIBUTES,
                    ref oa,
                    out ioStatus,
                    NativeMethods.FILE_SHARE_ALL,
                    NativeMethods.FILE_NON_DIRECTORY_FILE | NativeMethods.FILE_OPEN_REPARSE_POINT |
                        NativeMethods.FILE_OPEN_FOR_BACKUP_INTENT) == NativeMethods.STATUS_SUCCESS &&
                hAttr != IntPtr.Zero)
            {
                var clearBasic = new NativeMethods.FILE_BASIC_INFORMATION
                {
                    FileAttributes = NativeMethods.FILE_ATTRIBUTE_NORMAL
                };
                _ = NativeMethods.NtSetInformationFile(
                    hAttr,
                    ref ioStatus,
                    ref clearBasic,
                    (uint)sizeof(NativeMethods.FILE_BASIC_INFORMATION),
                    NativeMethods.FileBasicInformation);
                NativeMethods.CloseHandle(hAttr);
            }

            openStatus = NativeMethods.NtOpenFile(
                out hFile,
                NativeMethods.DELETE,
                ref oa,
                out ioStatus,
                NativeMethods.FILE_SHARE_ALL,
                NativeMethods.FILE_NON_DIRECTORY_FILE | NativeMethods.FILE_OPEN_REPARSE_POINT |
                    NativeMethods.FILE_OPEN_FOR_BACKUP_INTENT);
        }

        if (openStatus != NativeMethods.STATUS_SUCCESS || hFile == IntPtr.Zero)
            return false;

        try
        {
            var dispEx = new NativeMethods.FILE_DISPOSITION_INFORMATION_EX
            {
                Flags = NativeMethods.FILE_DISPOSITION_FLAG_DELETE
                      | NativeMethods.FILE_DISPOSITION_FLAG_POSIX_SEMANTICS
                      | NativeMethods.FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE
            };

            if (NativeMethods.NtSetInformationFile(
                    hFile,
                    ref ioStatus,
                    ref dispEx,
                    (uint)sizeof(NativeMethods.FILE_DISPOSITION_INFORMATION_EX),
                    NativeMethods.FileDispositionInformationEx) == NativeMethods.STATUS_SUCCESS)
            {
                return true;
            }

            if (isReadOnly)
            {
                var basic = new NativeMethods.FILE_BASIC_INFORMATION
                {
                    FileAttributes = NativeMethods.FILE_ATTRIBUTE_NORMAL
                };
                _ = NativeMethods.NtSetInformationFile(
                    hFile,
                    ref ioStatus,
                    ref basic,
                    (uint)sizeof(NativeMethods.FILE_BASIC_INFORMATION),
                    NativeMethods.FileBasicInformation);
            }

            var disp = new NativeMethods.FILE_DISPOSITION_INFORMATION { DeleteFile = 1 };
            return NativeMethods.NtSetInformationFile(
                hFile,
                ref ioStatus,
                ref disp,
                (uint)sizeof(NativeMethods.FILE_DISPOSITION_INFORMATION),
                NativeMethods.FileDispositionInformation) == NativeMethods.STATUS_SUCCESS;
        }
        finally
        {
            NativeMethods.CloseHandle(hFile);
        }
    }

    private static bool ProcessQueuedFile(
        FileEntryWork entry,
        bool killLocks,
        SecureWipeTracker? wipe,
        Action<string>? log,
        bool batchNoSyncFlush,
        out bool wroteNonEmptyData)
    {
        wroteNonEmptyData = false;
        if (wipe != null)
        {
            if (TrySingleHandleOverwriteAndUnlink(entry, wipe, log, batchNoSyncFlush, out wroteNonEmptyData))
                return true;
        }
        else
        {
            SecurityManager.ClearAttributesIfNeeded(entry.LongPath, entry.Attributes);
            if (NativeMethods.DeleteFileW(entry.LongPath) || LowLevelNtDelete(entry.LongPath, null))
                return true;
        }

        return FastDeleteFile(entry.DisplayPath, entry.LongPath, entry.Attributes, killLocks, wipe, log);
    }

    private static void CompleteDirNode(
        DirWorkNode? node,
        bool killLocks,
        Action<string>? log,
        ref int localDirs)
    {
        while (node != null && Interlocked.Decrement(ref node.PendingCount) == 0)
        {
            if (RemoveEmptyDirectoryNode(node, killLocks, log))
                localDirs++;
            node = node.Parent;
        }
    }

    private static bool RemoveEmptyDirectoryNode(DirWorkNode node, bool killLocks, Action<string>? log)
    {
        string longDir = node.LongPath;
        SecurityManager.ClearAttributesIfNeeded(longDir, node.Attributes);

        if (NativeMethods.RemoveDirectoryW(longDir))
            return true;

        SecurityManager.ClearAttributes(longDir);
        if (NativeMethods.RemoveDirectoryW(longDir))
            return true;

        for (int retry = 0; retry < 2; retry++)
        {
            Thread.Sleep(retry == 0 ? 5 : 15);
            if (NativeMethods.RemoveDirectoryW(longDir) || LowLevelNtDelete(longDir, null))
                return true;
        }

        SecurityManager.TakeOwnershipAndGrantFullControl(longDir);
        if (NativeMethods.RemoveDirectoryW(longDir))
            return true;

        if (killLocks)
        {
            ProcessUnlocker.UnlockPath(node.DisplayPath, killProcesses: true, log);
            if (NativeMethods.RemoveDirectoryW(longDir))
                return true;
        }

        if (LowLevelNtDelete(longDir, log))
            return true;

        if (IsMissing(longDir))
            return true;

        ScheduleDeleteOnReboot(longDir);
        return false;
    }

    private static bool FastDeleteFile(
        string filePath,
        string longPath,
        uint knownAttributes,
        bool killLocks,
        SecureWipeTracker? wipe,
        Action<string>? log)
    {
        SecurityManager.ClearAttributesIfNeeded(longPath, knownAttributes);

        if (wipe != null)
        {
            wipe.Overwrite(filePath, log);
            TryScrubFilenameBeforeDelete(ref filePath, ref longPath, wipe);
        }

        // Fast Path 1: Direct native unlink (< 0.05ms)
        if (NativeMethods.DeleteFileW(longPath))
            return true;

        // Fast Path 2: Clear Read-Only/Hidden attributes and retry
        SecurityManager.ClearAttributes(longPath);
        if (wipe != null)
        {
            wipe.Overwrite(filePath, log);
            TryScrubFilenameBeforeDelete(ref filePath, ref longPath, wipe);
        }
        if (NativeMethods.DeleteFileW(longPath))
            return true;

        // Fast Path 3: Low-Level NT POSIX Disposition
        if (LowLevelNtDelete(longPath, null))
            return true;

        // Fast Path 4: Short backoff retry for transient indexer handles
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Thread.Sleep(attempt == 0 ? 5 : 15);
            if (wipe != null)
            {
                wipe.Overwrite(filePath, log);
                TryScrubFilenameBeforeDelete(ref filePath, ref longPath, wipe);
            }
            if (NativeMethods.DeleteFileW(longPath) || LowLevelNtDelete(longPath, null))
                return true;
        }

        // Escalate stubborn file to multi-tiered force delete
        return ForceDeleteSingleTarget(filePath, isDirectory: false, killLocks, wipe, log).Success;
    }

    /// <summary>
    /// 잠금, 권한 거부, 커널 드라이버 점유 파일에 대한 6단계 종합 에스컬레이션 파이프라인
    /// </summary>
    private static DeleteResult ForceDeleteSingleTarget(
        string targetPath,
        bool isDirectory,
        bool killLockingProcesses,
        SecureWipeTracker? wipe,
        Action<string>? log)
    {
        string longPath = SecurityManager.ToLongPath(targetPath);

        void PrepareOverwrite()
        {
            if (wipe == null) return;
            if (isDirectory)
            {
                try
                {
                    FastDeleteDirectoryTree(targetPath, killLockingProcesses, wipe, log);
                }
                catch (Exception ex)
                {
                    wipe.ScanFailed(targetPath, $"Tree processing did not finish: {ex.Message}");
                    log?.Invoke($"[!] Secure directory processing failed: {ex.Message}");
                }
            }
            else
            {
                wipe.Overwrite(targetPath, log);
                TryScrubFilenameBeforeDelete(ref targetPath, ref longPath, wipe);
            }
        }

        // Tier 1: 표준 삭제
        try
        {
            PrepareOverwrite();
            bool delOk = isDirectory
                ? (wipe == null && TryManagedDirectoryDelete(targetPath) || NativeMethods.RemoveDirectoryW(longPath))
                : NativeMethods.DeleteFileW(longPath);

            if (delOk || IsMissing(targetPath))
            {
                return new DeleteResult(DeleteResultStatus.Success, "Deleted via standard method.", 1)
                {
                    DeletedFiles = isDirectory ? 0 : 1,
                    DeletedDirectories = isDirectory ? 1 : 0
                };
            }
        }
        catch { }

        // Tier 2: 인프로세스 소유권 탈취 및 NULL DACL 주입
        try
        {
            SecurityManager.ClearAttributes(longPath);
            SecurityManager.TakeOwnershipAndGrantFullControl(longPath, log);
            PrepareOverwrite();

            bool delOk = isDirectory ? NativeMethods.RemoveDirectoryW(longPath) : NativeMethods.DeleteFileW(longPath);
            if (delOk || IsMissing(targetPath))
            {
                log?.Invoke($"[✓ Tier 2] Deleted via in-process ACL bypass: {Path.GetFileName(targetPath)}");
                return new DeleteResult(DeleteResultStatus.Success, "Deleted after taking ownership and resetting attributes.", 2)
                {
                    DeletedFiles = isDirectory ? 0 : 1,
                    DeletedDirectories = isDirectory ? 1 : 0
                };
            }
        }
        catch { }

        // Tier 3: TrustedInstaller / SYSTEM 토큰 가장 (캐싱된 토큰 재사용)
        try
        {
            bool tier3Success = PrivilegeManager.RunWithHighestPrivileges(() =>
            {
                SecurityManager.ClearAttributes(longPath);
                SecurityManager.TakeOwnershipAndGrantFullControl(longPath, null);
                PrepareOverwrite();

                return isDirectory ? NativeMethods.RemoveDirectoryW(longPath) : NativeMethods.DeleteFileW(longPath);
            }, null);

            if (tier3Success || IsMissing(targetPath))
            {
                log?.Invoke($"[✓ Tier 3] Deleted under TrustedInstaller authority: {Path.GetFileName(targetPath)}");
                return new DeleteResult(DeleteResultStatus.Success, "Deleted using TrustedInstaller privilege escalation.", 3)
                {
                    DeletedFiles = isDirectory ? 0 : 1,
                    DeletedDirectories = isDirectory ? 1 : 0
                };
            }
        }
        catch { }

        // Tier 4: 원격 파일 핸들 비파괴 닫기 우선 -> 필요 시 서비스 중지 및 프로세스 트리 종료 (rmx 아키텍처)
        try
        {
            int closedHandles = ProcessUnlocker.CloseFileHandles(targetPath, null);
            if (closedHandles > 0)
            {
                log?.Invoke($"[+] Closed {closedHandles} remote handle(s) for {Path.GetFileName(targetPath)}");
                PrepareOverwrite();
                bool delAfterClose = isDirectory ? NativeMethods.RemoveDirectoryW(longPath) : NativeMethods.DeleteFileW(longPath);
                if (delAfterClose || IsMissing(targetPath))
                {
                    log?.Invoke($"[✓ Tier 4] Deleted after closing remote handles without killing process: {Path.GetFileName(targetPath)}");
                    return new DeleteResult(DeleteResultStatus.Success, "Deleted after closing remote handles.", 4)
                    {
                        DeletedFiles = isDirectory ? 0 : 1,
                        DeletedDirectories = isDirectory ? 1 : 0
                    };
                }
            }

            if (killLockingProcesses)
            {
                int killed = ProcessUnlocker.KillLockingProcesses(targetPath, log);
                if (killed > 0)
                    log?.Invoke($"[+] Stopped/terminated {killed} locking service/process tree(s) for {Path.GetFileName(targetPath)}");
            }

            PrepareOverwrite();
            bool delOk = isDirectory ? NativeMethods.RemoveDirectoryW(longPath) : NativeMethods.DeleteFileW(longPath);
            if (delOk || IsMissing(targetPath))
            {
                log?.Invoke($"[✓ Tier 4] Deleted after unlocking handles/processes: {Path.GetFileName(targetPath)}");
                return new DeleteResult(DeleteResultStatus.Success, "Deleted after unlocking processes and handles.", 4)
                {
                    DeletedFiles = isDirectory ? 0 : 1,
                    DeletedDirectories = isDirectory ? 1 : 0
                };
            }
        }
        catch { }

        // Tier 5: 저수준 NT POSIX 커널 언링크
        if (!isDirectory)
        {
            try
            {
                PrepareOverwrite();
                if (LowLevelNtDelete(longPath, log) || IsMissing(targetPath))
                {
                    log?.Invoke($"[✓ Tier 5] Deleted using NT POSIX semantics: {Path.GetFileName(targetPath)}");
                    return new DeleteResult(DeleteResultStatus.Success, "Deleted using low-level NT kernel disposition.", 5)
                    {
                        DeletedFiles = 1
                    };
                }
            }
            catch { }
        }

        // Tier 6: 동일 볼륨 %TEMP% 격리 이동(POSIX FileRenameInfoEx -> MoveFileExW) 후 즉시 삭제 또는 재부팅 삭제 예약
        // 실행 중인 EXE/DLL이나 Image Section이 잠긴 파일도 원본 경로를 즉시 비워 사실상 즉시 삭제 효과를 제공합니다.
        try
        {
            string targetForReboot = longPath;
            bool movedAside = false;

            foreach (string stagingCandidate in GetRenameStagingCandidates(targetPath))
            {
                string longStaging = SecurityManager.ToLongPath(stagingCandidate);
                if (TryPosixRenameFile(longPath, longStaging) ||
                    NativeMethods.MoveFileExW(longPath, longStaging, NativeMethods.MOVEFILE_REPLACE_EXISTING))
                {
                    movedAside = true;
                    wipe?.Renamed(targetPath, stagingCandidate);
                    targetForReboot = longStaging;

                    if (!isDirectory) wipe?.Overwrite(stagingCandidate, log);
                    bool delOk = isDirectory
                        ? NativeMethods.RemoveDirectoryW(targetForReboot)
                        : (NativeMethods.DeleteFileW(targetForReboot) || LowLevelNtDelete(targetForReboot, null));

                    if (delOk || IsMissing(stagingCandidate))
                    {
                        log?.Invoke($"[✓ Tier 6] Deleted after rename-aside: {Path.GetFileName(targetPath)}");
                        return new DeleteResult(DeleteResultStatus.Success, "Deleted successfully after renaming.", 6)
                        {
                            DeletedFiles = isDirectory ? 0 : 1,
                            DeletedDirectories = isDirectory ? 1 : 0
                        };
                    }

                    break;
                }
            }

            if (ScheduleDeleteOnReboot(targetForReboot))
            {
                string msg = movedAside
                    ? "Locked target was moved out of its original path to temporary staging and scheduled for permanent deletion on next reboot."
                    : "The target is locked at the kernel level and has been scheduled for permanent deletion upon next system reboot.";
                log?.Invoke($"[!] {msg} ({Path.GetFileName(targetPath)})");
                return new DeleteResult(DeleteResultStatus.ScheduledOnReboot, msg, 6)
                {
                    FailedItems = 1
                };
            }
        }
        catch { }

        return new DeleteResult(DeleteResultStatus.Failed, "All deletion tiers failed.", 0) { FailedItems = 1 };
    }

    private static bool TryManagedDirectoryDelete(string targetPath)
    {
        if (SecurityManager.NeedsLiteralExtendedPrefix(targetPath))
            return false;

        try
        {
            Directory.Delete(targetPath, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 단일 커널 핸들에서 내용 덮어쓰기, 크기 0 절삭, ADS 스트림 확인, 임시 이름 전환 및 POSIX 삭제를 연속 처리합니다.
    /// 공유 충돌이나 권한 제한이 있으면 false를 반환하여 표준 단계별 복구 파이프라인으로 위임합니다.
    /// </summary>
    private static unsafe bool TrySingleHandleOverwriteAndUnlink(
        FileEntryWork entry,
        SecureWipeTracker wipe,
        Action<string>? log,
        bool batchNoSyncFlush,
        out bool wroteNonEmptyData)
    {
        wroteNonEmptyData = false;
        string longPath = entry.LongPath;
        if (wipe.IsAlreadyTerminalLongKey(longPath))
            return false;

        SecurityManager.ClearAttributesIfNeeded(longPath, entry.Attributes);

        // Omit FILE_FLAG_WRITE_THROUGH on the handle so SetLength(0), FileRenameInfoEx, and FileDispositionInfoEx
        // do not trigger 3 extra synchronous $LogFile LSN barrier stalls; instead flush zeroed content once before truncation.
        using var handle = new SafeFileHandle(NativeMethods.CreateFileW(
            longPath,
            NativeMethods.GENERIC_WRITE | NativeMethods.DELETE | NativeMethods.FILE_READ_ATTRIBUTES | NativeMethods.SYNCHRONIZE,
            NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT | NativeMethods.FILE_FLAG_OPEN_NO_RECALL |
                NativeMethods.FILE_FLAG_SEQUENTIAL_SCAN,
            IntPtr.Zero), ownsHandle: true);

        if (handle.IsInvalid)
            return false;

        if (!NativeMethods.GetFileInformationByHandleEx(
                handle,
                NativeMethods.FileAttributeTagInfo,
                out NativeMethods.FILE_ATTRIBUTE_TAG_INFO info,
                (uint)sizeof(NativeMethods.FILE_ATTRIBUTE_TAG_INFO)))
        {
            return false;
        }

        IntPtr rawHandle = handle.DangerousGetHandle();
        if ((info.FileAttributes & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            log?.Invoke("[ReparsePoint] Skipped content overwrite; only the file link will be removed.");
            wipe.SkipLinkLongKey(longPath);
            return TryDisposeHandlePosix(rawHandle);
        }

        if ((info.FileAttributes & (NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | NativeMethods.FILE_ATTRIBUTE_RECALL_ON_OPEN)) != 0)
        {
            log?.Invoke("[CloudStub] Skipped content overwrite to avoid triggering cloud file download.");
            wipe.SkipLinkLongKey(longPath);
            return TryDisposeHandlePosix(rawHandle);
        }

        long length;
        try
        {
            length = RandomAccess.GetLength(handle);
            if (length > 0)
            {
                WriteZeroBytes(handle, length);
                wroteNonEmptyData = true;
                if (batchNoSyncFlush)
                {
                    // Flush system cache (CcFlushCache -> physical LBA / MFT record write) without per-file NVMe barrier;
                    // a single hardware NVMe FLUSH barrier is issued once at the end of the tree batch.
                    int flushStatus = NativeMethods.NtFlushBuffersFileEx(
                        rawHandle,
                        NativeMethods.FLUSH_FLAGS_NO_SYNC,
                        IntPtr.Zero,
                        0,
                        out _);
                    if (flushStatus != NativeMethods.STATUS_SUCCESS)
                    {
                        _ = NativeMethods.FlushFileBuffers(rawHandle);
                    }
                }
                else
                {
                    _ = NativeMethods.FlushFileBuffers(rawHandle);
                }
            }
            RandomAccess.SetLength(handle, 0);
        }
        catch
        {
            return false;
        }

        int scrubbedStreams = 0;
        if (HasAlternateDataStreams(rawHandle))
        {
            scrubbedStreams = ScrubAlternateDataStreams(longPath, log);
        }

        if (scrubbedStreams > 0)
            log?.Invoke($"[★ SDelete] Overwrote and truncated file contents ({length} bytes) + {scrubbedStreams} ADS stream(s).");
        else
            log?.Invoke($"[★ SDelete] Overwrote and truncated file contents ({length} bytes).");

        var completed = new SecureWipeFileResult(SecureWipeFileStatus.Completed, "File contents were overwritten and truncated.");
        string trackedKey = longPath;

        int lastSep = longPath.LastIndexOf('\\');
        if (lastSep > 3)
        {
            string randomLong = string.Concat(longPath.AsSpan(0, lastSep + 1), ".", NextFastToken());
            if (TryRenameOpenHandle(rawHandle, randomLong))
                trackedKey = randomLong;
        }

        wipe.RecordLongKey(trackedKey, completed);
        if (TryDisposeHandlePosix(rawHandle))
            return true;

        handle.Dispose();
        return NativeMethods.DeleteFileW(trackedKey) || LowLevelNtDelete(trackedKey, null);
    }

    private static unsafe bool TryRenameOpenHandle(IntPtr hFile, string longDestinationPath)
    {
        int fileNameOffset = (int)Marshal.OffsetOf<NativeMethods.FILE_RENAME_INFO_EX_HEADER>(
            nameof(NativeMethods.FILE_RENAME_INFO_EX_HEADER.FirstChar));
        int nameByteLength = longDestinationPath.Length * sizeof(char);
        int totalSize = fileNameOffset + nameByteLength + sizeof(char);

        if (totalSize <= 1024)
        {
            byte* stackBuf = stackalloc byte[totalSize];
            new Span<byte>(stackBuf, totalSize).Clear();
            return ExecuteRenameInfoEx(hFile, stackBuf, totalSize, fileNameOffset, longDestinationPath, nameByteLength);
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(totalSize);
        Array.Clear(rented, 0, totalSize);
        try
        {
            fixed (byte* pBuf = rented)
            {
                return ExecuteRenameInfoEx(hFile, pBuf, totalSize, fileNameOffset, longDestinationPath, nameByteLength);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static unsafe bool ExecuteRenameInfoEx(
        IntPtr hFile,
        byte* pBuf,
        int totalSize,
        int fileNameOffset,
        string longDestinationPath,
        int nameByteLength)
    {
        NativeMethods.FILE_RENAME_INFO_EX_HEADER* header = (NativeMethods.FILE_RENAME_INFO_EX_HEADER*)pBuf;
        header->Flags = NativeMethods.FILE_RENAME_FLAG_REPLACE_IF_EXISTS
                      | NativeMethods.FILE_RENAME_FLAG_POSIX_SEMANTICS;
        header->RootDirectory = IntPtr.Zero;
        header->FileNameLength = (uint)nameByteLength;

        fixed (char* pDest = longDestinationPath)
        {
            Buffer.MemoryCopy(pDest, pBuf + fileNameOffset, nameByteLength, nameByteLength);
        }

        return NativeMethods.SetFileInformationByHandle(
            hFile,
            NativeMethods.FileRenameInfoEx,
            (IntPtr)pBuf,
            (uint)totalSize);
    }

    private static unsafe bool TryDisposeHandlePosix(IntPtr hFile)
    {
        var dispInfoEx = new NativeMethods.FILE_DISPOSITION_INFO_EX
        {
            Flags = NativeMethods.FILE_DISPOSITION_FLAG_DELETE
                  | NativeMethods.FILE_DISPOSITION_FLAG_POSIX_SEMANTICS
                  | NativeMethods.FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE
        };

        if (NativeMethods.SetFileInformationByHandle(
                hFile,
                NativeMethods.FileDispositionInfoEx,
                ref dispInfoEx,
                (uint)sizeof(NativeMethods.FILE_DISPOSITION_INFO_EX)))
        {
            return true;
        }

        var ioStatus = new NativeMethods.IO_STATUS_BLOCK();
        var disp = new NativeMethods.FILE_DISPOSITION_INFORMATION { DeleteFile = 1 };
        return NativeMethods.NtSetInformationFile(
            hFile,
            ref ioStatus,
            ref disp,
            (uint)sizeof(NativeMethods.FILE_DISPOSITION_INFORMATION),
            NativeMethods.FileDispositionInformation) == NativeMethods.STATUS_SUCCESS;
    }

    private static void WriteZeroBytes(SafeFileHandle handle, long length)
    {
        int chunkMax = SelectWipeBufferSize(length);
        long offset = 0;
        while (offset < length)
        {
            int toWrite = (int)Math.Min(length - offset, chunkMax);
            RandomAccess.Write(handle, SharedZeroBuffer.AsSpan(0, toWrite), offset);
            offset += toWrite;
        }
    }

    private static unsafe bool HasAlternateDataStreams(IntPtr hFile)
    {
        const int StackBufLen = 512;
        byte* stackBuf = stackalloc byte[StackBufLen];
        int status = NativeMethods.NtQueryInformationFile(
            hFile,
            out _,
            stackBuf,
            StackBufLen,
            NativeMethods.FileStreamInformation);

        if (status == NativeMethods.STATUS_BUFFER_OVERFLOW)
            return true;
        if (status != NativeMethods.STATUS_SUCCESS)
            return false;

        byte* entry = stackBuf;
        while (true)
        {
            uint nextOffset = *(uint*)entry;
            uint nameByteLen = *(uint*)(entry + 4);
            if (nameByteLen > 0)
            {
                ReadOnlySpan<char> streamName = new((char*)(entry + NativeMethods.FileStreamInfoNameOffset), (int)(nameByteLen >> 1));
                if (!streamName.Equals("::$DATA".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            if (nextOffset == 0)
                break;
            entry += nextOffset;
        }

        return false;
    }

    /// <summary>
    /// 정적 공유 0 버퍼와 RandomAccess.Write(FILE_FLAG_WRITE_THROUGH)를 사용하여
    /// 힙 버퍼 할당 없이 파일 본문과 NTFS 대체 데이터 스트림(ADS)을 0으로 덮어쓰고 크기를 절삭합니다.
    /// 심볼릭 링크 및 클라우드 스텁은 원본 보호를 위해 건너뜁니다.
    /// </summary>
    public static SecureWipeFileResult SecureShredFile(string filePath, Action<string>? log = null)
    {
        try
        {
            string longPath = SecurityManager.ToLongPath(filePath);
            const uint OpenFlags = NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT
                                 | NativeMethods.FILE_FLAG_OPEN_NO_RECALL
                                 | NativeMethods.FILE_FLAG_WRITE_THROUGH
                                 | NativeMethods.FILE_FLAG_SEQUENTIAL_SCAN;

            IntPtr raw = NativeMethods.CreateFileW(
                longPath,
                NativeMethods.GENERIC_WRITE | NativeMethods.FILE_READ_ATTRIBUTES,
                NativeMethods.FILE_SHARE_ALL,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                OpenFlags,
                IntPtr.Zero);

            if (raw == IntPtr.Zero || raw == NativeMethods.INVALID_HANDLE_VALUE)
            {
                int firstErr = Marshal.GetLastWin32Error();
                if (firstErr == NativeMethods.ERROR_ACCESS_DENIED)
                {
                    SecurityManager.ClearAttributes(longPath);
                    raw = NativeMethods.CreateFileW(
                        longPath,
                        NativeMethods.GENERIC_WRITE | NativeMethods.FILE_READ_ATTRIBUTES,
                        NativeMethods.FILE_SHARE_ALL,
                        IntPtr.Zero,
                        NativeMethods.OPEN_EXISTING,
                        OpenFlags,
                        IntPtr.Zero);
                }
            }

            using var handle = new SafeFileHandle(raw, ownsHandle: true);
            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!NativeMethods.GetFileInformationByHandleEx(handle,
                    NativeMethods.FileAttributeTagInfo, out NativeMethods.FILE_ATTRIBUTE_TAG_INFO info,
                    (uint)Marshal.SizeOf<NativeMethods.FILE_ATTRIBUTE_TAG_INFO>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((info.FileAttributes & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                log?.Invoke("[ReparsePoint] Skipped content overwrite; only the file link will be removed.");
                return new SecureWipeFileResult(SecureWipeFileStatus.SkippedReparsePoint,
                    "Link target was not overwritten.");
            }
            if ((info.FileAttributes & (NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | NativeMethods.FILE_ATTRIBUTE_RECALL_ON_OPEN)) != 0)
            {
                log?.Invoke("[CloudStub] Skipped content overwrite to avoid triggering cloud file download.");
                return new SecureWipeFileResult(SecureWipeFileStatus.SkippedReparsePoint,
                    "Cloud placeholder was not hydrated or overwritten.");
            }

            long length = RandomAccess.GetLength(handle);
            if (length > 0)
            {
                WriteZeroBytes(handle, length);
            }
            RandomAccess.SetLength(handle, 0);

            bool checkAds = HasAlternateDataStreams(handle.DangerousGetHandle());
            handle.Dispose();

            int scrubbedStreams = checkAds ? ScrubAlternateDataStreams(longPath, log) : 0;
            if (scrubbedStreams > 0)
            {
                log?.Invoke($"[★ SDelete] Overwrote and truncated file contents ({length} bytes) + {scrubbedStreams} ADS stream(s).");
            }
            else
            {
                log?.Invoke($"[★ SDelete] Overwrote and truncated file contents ({length} bytes).");
            }

            return new SecureWipeFileResult(SecureWipeFileStatus.Completed, "File contents were overwritten and truncated.");
        }
        catch (Exception ex)
        {
            string error = ex is Win32Exception native ? $"Win32 {native.NativeErrorCode}: {native.Message}" : ex.Message;
            log?.Invoke($"[!] Secure overwrite failed for {filePath}: {error}");
            return new SecureWipeFileResult(SecureWipeFileStatus.Failed, error);
        }
    }

    internal static int SelectWipeBufferSize(long fileLength) => fileLength switch
    {
        <= 256 * 1024 => SmallWipeBufferSize,
        <= 4 * 1024 * 1024 => MediumWipeBufferSize,
        _ => LargeWipeBufferSize
    };

    private static int ScrubAlternateDataStreams(string longPath, Action<string>? log)
    {
        IntPtr hStream = NativeMethods.FindFirstStreamW(
            longPath,
            NativeMethods.FindStreamInfoStandard,
            out NativeMethods.WIN32_FIND_STREAM_DATA streamData,
            0);

        if (hStream == NativeMethods.INVALID_HANDLE_VALUE || hStream == IntPtr.Zero)
            return 0;

        var alternateStreams = new List<string>();
        try
        {
            do
            {
                string streamName = streamData.cStreamName;
                if (!string.IsNullOrEmpty(streamName) &&
                    !streamName.Equals("::$DATA", StringComparison.OrdinalIgnoreCase))
                {
                    alternateStreams.Add(streamName);
                }
            }
            while (NativeMethods.FindNextStreamW(hStream, out streamData));
        }
        finally
        {
            NativeMethods.FindClose(hStream);
        }

        int scrubbed = 0;
        foreach (string streamName in alternateStreams)
        {
            string adsPath = longPath + streamName;
            try
            {
                using var adsHandle = new SafeFileHandle(NativeMethods.CreateFileW(
                    adsPath,
                    NativeMethods.GENERIC_WRITE,
                    NativeMethods.FILE_SHARE_ALL,
                    IntPtr.Zero,
                    NativeMethods.OPEN_EXISTING,
                    NativeMethods.FILE_FLAG_WRITE_THROUGH | NativeMethods.FILE_FLAG_SEQUENTIAL_SCAN,
                    IntPtr.Zero), ownsHandle: true);

                if (!adsHandle.IsInvalid)
                {
                    long len = RandomAccess.GetLength(adsHandle);
                    if (len > 0)
                        WriteZeroBytes(adsHandle, len);
                    RandomAccess.SetLength(adsHandle, 0);
                }

                if (NativeMethods.DeleteFileW(adsPath))
                    scrubbed++;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[!] ADS scrub note ({streamName}): {ex.Message}");
            }
        }

        return scrubbed;
    }

    /// <summary>
    /// 덮어쓰기 완료 후 삭제 전 파일명을 임의 토큰으로 교체합니다.
    /// </summary>
    private static void TryScrubFilenameBeforeDelete(
        ref string filePath,
        ref string longPath,
        SecureWipeTracker? wipe)
    {
        if (wipe == null || !wipe.WasOverwrittenLongKey(longPath))
            return;

        try
        {
            string? parentDir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(parentDir))
                return;

            string randomPath = Path.Combine(parentDir, $".{NextFastToken()}");
            string longRandom = SecurityManager.ToLongPath(randomPath);

            if (NativeMethods.MoveFileExW(longPath, longRandom, 0))
            {
                wipe.RenameFileLongKey(longPath, longRandom);
                filePath = randomPath;
                longPath = longRandom;
            }
        }
        catch
        {
            // 이름 난수화 실패 시 원본 경로 그대로 언링크 진행
        }
    }

    private static bool UnlinkReparseDirectory(string longPath, Action<string>? log)
    {
        SecurityManager.ClearAttributes(longPath);
        if (NativeMethods.RemoveDirectoryW(longPath) || LowLevelNtDelete(longPath, log))
            return true;

        return TryStripReparsePointAndRemove(longPath, log);
    }

    private static unsafe bool TryStripReparsePointAndRemove(string longPath, Action<string>? log)
    {
        using var handle = new SafeFileHandle(NativeMethods.CreateFileW(
            longPath,
            NativeMethods.GENERIC_WRITE | NativeMethods.FILE_READ_ATTRIBUTES,
            NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero), ownsHandle: true);

        if (handle.IsInvalid)
            return false;

        if (!NativeMethods.GetFileInformationByHandleEx(
                handle,
                NativeMethods.FileAttributeTagInfo,
                out NativeMethods.FILE_ATTRIBUTE_TAG_INFO info,
                (uint)sizeof(NativeMethods.FILE_ATTRIBUTE_TAG_INFO)))
        {
            return false;
        }

        // 마운트 포인트(Junction) 및 디렉터리 심볼릭 링크 태그만 안전하게 해제
        if (info.ReparseTag is not (NativeMethods.IO_REPARSE_TAG_MOUNT_POINT or NativeMethods.IO_REPARSE_TAG_SYMLINK))
            return false;

        var header = new NativeMethods.REPARSE_DATA_BUFFER_HEADER
        {
            ReparseTag = info.ReparseTag,
            ReparseDataLength = 0,
            Reserved = 0
        };

        if (!NativeMethods.DeviceIoControl(
                handle.DangerousGetHandle(),
                NativeMethods.FSCTL_DELETE_REPARSE_POINT,
                ref header,
                (uint)sizeof(NativeMethods.REPARSE_DATA_BUFFER_HEADER),
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero))
        {
            return false;
        }

        handle.Dispose();
        log?.Invoke("[ReparsePoint] Removed reparse tag via FSCTL_DELETE_REPARSE_POINT.");
        return NativeMethods.RemoveDirectoryW(longPath) || LowLevelNtDelete(longPath, log);
    }

    internal static IEnumerable<string> GetRenameStagingCandidates(string targetPath)
    {
        string token = $".__fd_del_{Guid.NewGuid():N}.tmp";

        string resolved = SecurityManager.ResolveTargetPath(targetPath);
        string plainTarget = resolved.StartsWith(@"\\?\", StringComparison.Ordinal) ? resolved[4..] : resolved;
        string? targetRoot = Path.GetPathRoot(plainTarget);

        string tempDir = Path.GetTempPath();
        string? tempRoot = Path.GetPathRoot(tempDir);

        // 동일 볼륨의 %TEMP%로 먼저 이동하여 원본 경로 및 상위 디렉터리를 즉시 해방
        if (!string.IsNullOrEmpty(targetRoot) &&
            !string.IsNullOrEmpty(tempRoot) &&
            targetRoot.Equals(tempRoot, StringComparison.OrdinalIgnoreCase))
        {
            yield return Path.Combine(tempDir, token);
        }

        string? parentDir = Path.GetDirectoryName(plainTarget.TrimEnd('\\', '/'));
        if (!string.IsNullOrEmpty(parentDir))
        {
            yield return Path.Combine(parentDir, token);
        }
    }

    /// <summary>
    /// Windows 10 RS5+ FileRenameInfoEx(POSIX + ReplaceIfExists)로 실행 중인 바이너리/매핑 파일을
    /// 핸들 기반으로 동일 볼륨의 임시 경로로 원자적 이동합니다.
    /// </summary>
    internal static unsafe bool TryPosixRenameFile(string longSourcePath, string longDestinationPath)
    {
        IntPtr hFile = NativeMethods.CreateFileW(
            longSourcePath,
            NativeMethods.DELETE | NativeMethods.SYNCHRONIZE,
            NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (hFile == IntPtr.Zero || hFile == NativeMethods.INVALID_HANDLE_VALUE)
            return false;

        int fileNameOffset = (int)Marshal.OffsetOf<NativeMethods.FILE_RENAME_INFO_EX_HEADER>(
            nameof(NativeMethods.FILE_RENAME_INFO_EX_HEADER.FirstChar));
        int nameByteLength = Encoding.Unicode.GetByteCount(longDestinationPath);
        int totalSize = fileNameOffset + nameByteLength + 2; // null terminator

        byte[] buffer = ArrayPool<byte>.Shared.Rent(totalSize);
        Array.Clear(buffer, 0, totalSize);

        try
        {
            fixed (byte* pBuf = buffer)
            {
                NativeMethods.FILE_RENAME_INFO_EX_HEADER* header = (NativeMethods.FILE_RENAME_INFO_EX_HEADER*)pBuf;
                header->Flags = NativeMethods.FILE_RENAME_FLAG_REPLACE_IF_EXISTS
                              | NativeMethods.FILE_RENAME_FLAG_POSIX_SEMANTICS;
                header->RootDirectory = IntPtr.Zero;
                header->FileNameLength = (uint)nameByteLength;

                fixed (char* pDest = longDestinationPath)
                {
                    Buffer.MemoryCopy(pDest, pBuf + fileNameOffset, nameByteLength, nameByteLength);
                }

                return NativeMethods.SetFileInformationByHandle(
                    hFile,
                    NativeMethods.FileRenameInfoEx,
                    (IntPtr)pBuf,
                    (uint)totalSize);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            NativeMethods.CloseHandle(hFile);
        }
    }

    /// <summary>
    /// PendingFileRenameOperations 레지스트리 중복 등록을 방지하면서 재부팅 시 삭제를 예약합니다.
    /// </summary>
    internal static bool ScheduleDeleteOnReboot(string longPath)
    {
        if (IsAlreadyScheduledForRebootDeletion(longPath))
            return true;

        return NativeMethods.MoveFileExW(longPath, null, NativeMethods.MOVEFILE_DELAY_UNTIL_REBOOT);
    }

    internal static bool IsAlreadyScheduledForRebootDeletion(string path)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Session Manager", writable: false);
            if (key?.GetValue("PendingFileRenameOperations") is not string[] entries || entries.Length < 2)
                return false;

            string candidateNt = ToPendingRenameNtPath(path);
            for (int i = 0; i + 1 < entries.Length; i += 2)
            {
                string src = entries[i];
                string dst = entries[i + 1];
                if (string.IsNullOrEmpty(dst) && src.Equals(candidateNt, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch
        {
            // 레지스트리 조회 불가 시 표준 MoveFileExW 진행
        }

        return false;
    }

    internal static string ToPendingRenameNtPath(string path)
    {
        string longPath = SecurityManager.ToLongPath(path);
        if (longPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            return @"\??\" + longPath[4..];
        if (longPath.StartsWith(@"\??\", StringComparison.Ordinal))
            return longPath;
        return @"\??\" + longPath;
    }

    /// <summary>
    /// SetFileInformationByHandle 및 NtSetInformationFile을 통한 Windows 10 RS5+ POSIX Semantics + Ignore ReadOnly 즉시 언링크
    /// (rmbrr 및 rmx의 핵심 네이티브 언링크 메커니즘 차용)
    /// </summary>
    private static bool LowLevelNtDelete(string longPath, Action<string>? log)
    {
        IntPtr hFile = NativeMethods.CreateFileW(
            longPath,
            NativeMethods.DELETE | NativeMethods.SYNCHRONIZE | NativeMethods.GENERIC_WRITE,
            NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (hFile == IntPtr.Zero || hFile == NativeMethods.INVALID_HANDLE_VALUE)
        {
            return false;
        }

        try
        {
            // 1차 시도 (rmbrr / rmx): SetFileInformationByHandle with FileDispositionInfoEx
            var dispInfoEx = new NativeMethods.FILE_DISPOSITION_INFO_EX
            {
                Flags = NativeMethods.FILE_DISPOSITION_FLAG_DELETE
                      | NativeMethods.FILE_DISPOSITION_FLAG_POSIX_SEMANTICS
                      | NativeMethods.FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE
            };

            if (NativeMethods.SetFileInformationByHandle(
                    hFile,
                    NativeMethods.FileDispositionInfoEx,
                    ref dispInfoEx,
                    (uint)Marshal.SizeOf<NativeMethods.FILE_DISPOSITION_INFO_EX>()))
            {
                return true;
            }

            // 2차 시도: NtSetInformationFile with FILE_DISPOSITION_INFORMATION_EX (POSIX + Ignore ReadOnly)
            var ioStatus = new NativeMethods.IO_STATUS_BLOCK();
            var dispEx = new NativeMethods.FILE_DISPOSITION_INFORMATION_EX
            {
                Flags = NativeMethods.FILE_DISPOSITION_FLAG_DELETE
                      | NativeMethods.FILE_DISPOSITION_FLAG_POSIX_SEMANTICS
                      | NativeMethods.FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE
            };

            int ntStatus = NativeMethods.NtSetInformationFile(
                hFile,
                ref ioStatus,
                ref dispEx,
                (uint)Marshal.SizeOf(dispEx),
                NativeMethods.FileDispositionInformationEx);

            if (ntStatus == NativeMethods.STATUS_SUCCESS)
            {
                return true;
            }

            // 3차 폴백: 표준 FileDispositionInformation (class 13)
            var disp = new NativeMethods.FILE_DISPOSITION_INFORMATION { DeleteFile = 1 };
            ntStatus = NativeMethods.NtSetInformationFile(
                hFile,
                ref ioStatus,
                ref disp,
                (uint)Marshal.SizeOf(disp),
                NativeMethods.FileDispositionInformation);

            return ntStatus == NativeMethods.STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[LowLevelNtDelete] {ex.Message}");
            return false;
        }
        finally
        {
            NativeMethods.CloseHandle(hFile);
        }
    }

    private static bool IsMissingError(int error) =>
        error is NativeMethods.ERROR_FILE_NOT_FOUND or NativeMethods.ERROR_PATH_NOT_FOUND;

    private static bool IsMissing(string path)
    {
        uint attributes = NativeMethods.GetFileAttributesW(SecurityManager.ToLongPath(path));
        return attributes == NativeMethods.INVALID_FILE_ATTRIBUTES && IsMissingError(Marshal.GetLastWin32Error());
    }

    private static uint GetAttributesWithAccessRecovery(string path, Action<string>? log, out int error)
    {
        uint attributes = NativeMethods.GetFileAttributesW(path);
        error = attributes == NativeMethods.INVALID_FILE_ATTRIBUTES ? Marshal.GetLastWin32Error() : 0;
        if (error == NativeMethods.ERROR_ACCESS_DENIED)
        {
            // The target type is unknown until this succeeds. Recover permissions
            // before choosing the file/directory pipeline, without assuming absence.
            SecurityManager.TakeOwnershipAndGrantFullControl(path, log);
            attributes = NativeMethods.GetFileAttributesW(path);
            error = attributes == NativeMethods.INVALID_FILE_ATTRIBUTES ? Marshal.GetLastWin32Error() : 0;
        }
        return attributes;
    }

    private static DeleteResult AttributeReadFailure(string path, int error) =>
        new(DeleteResultStatus.Failed,
            $"Cannot verify target attributes: {path} (Win32 {error}: {new Win32Exception(error).Message}).", 0)
        { FailedItems = 1 };
}
