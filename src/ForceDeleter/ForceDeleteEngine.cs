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
    private const int SmallWipeBufferSize = 64 * 1024;    // 64 KB
    private const int MediumWipeBufferSize = 256 * 1024;  // 256 KB
    private const int LargeWipeBufferSize = 1024 * 1024;  // 1 MB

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
                    string detachedPath = Path.Combine(parentDir, $".__force_del_{Guid.NewGuid():N}");
                    string normPath = SecurityManager.ToLongPath(fullPath);
                    string normDetach = SecurityManager.ToLongPath(detachedPath);
                    if (NativeMethods.MoveFileExW(normPath, normDetach, NativeMethods.MOVEFILE_WRITE_THROUGH))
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

        // rmbrr + ParallelDelete 기반 초고속 Two-Phase(파일 병렬 언링크 -> 역순 디렉터리 언링크) 삭제
        try
        {
            FastDeleteDirectoryTree(workingPath, killLockingProcesses, wipe, log);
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
            result.Message = "Directory tree deleted at high speed.";
            result.Tier = 1;
            return result;
        }

        // 잔여 파일이 남아있는 경우 다단계 에스컬레이션 실행
        return ForceDeleteSingleTarget(workingPath, isDirectory: true, killLockingProcesses, wipe, log);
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

    /// <summary>
    /// rmbrr &amp; ParallelDelete 아키텍처:
    /// 1단계) 고속 BFS 탐색으로 모든 하위 파일과 디렉터리를 일괄 수집
    /// 2단계) 모든 파일을 스토리지 유형별 최적 병렬도로 고속 언링크 (POSIX + Ignore ReadOnly)
    /// 3단계) 수집된 디렉터리 목록을 역순(Bottom-Up: 가장 깊은 자식 -> 부모)으로 언링크
    ///       -> 모든 부모는 자식이 이미 삭제된 빈 폴더 상태이므로 ERROR_DIR_NOT_EMPTY(145)가 절대 발생하지 않음!
    /// </summary>
    private static void FastDeleteDirectoryTree(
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
            return;
        }

        if ((rootAttrs & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            wipe?.SkipLink(rootDirPath);
            UnlinkReparseDirectory(longRoot, log);
            return;
        }

        var allFiles = new List<string>(256);
        var allDirs = new List<string>(64);
        var dirQueue = new Queue<string>(64);
        dirQueue.Enqueue(rootDirPath);

        // 1단계: 고속 BFS 디렉터리 크롤링
        while (dirQueue.Count > 0)
        {
            string currentDir = dirQueue.Dequeue();
            string longCurrent = SecurityManager.ToLongPath(currentDir);
            SecurityManager.ClearAttributes(longCurrent);

            string searchPattern = longCurrent.EndsWith('\\') ? longCurrent + "*" : longCurrent + "\\*";

            IntPtr hFind = NativeMethods.FindFirstFileExW(
                searchPattern,
                NativeMethods.FindExInfoBasic,
                out NativeMethods.WIN32_FIND_DATA findData,
                NativeMethods.FindExSearchNameMatch,
                IntPtr.Zero,
                NativeMethods.FIND_FIRST_EX_LARGE_FETCH);

            if (hFind == NativeMethods.INVALID_HANDLE_VALUE || hFind == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                if (!IsMissingError(error))
                    wipe?.ScanFailed(currentDir, $"Cannot enumerate directory (Win32 {error}: {new Win32Exception(error).Message}).");
                else if (error == NativeMethods.ERROR_FILE_NOT_FOUND)
                    wipe?.ScanCompleted(currentDir); // The wildcard found no entries.
                continue;
            }

            try
            {
                do
                {
                    string name = findData.cFileName;
                    if (name == "." || name == "..")
                        continue;

                    string childFullPath = Path.Combine(currentDir, name);
                    bool isSubDir = (findData.dwFileAttributes & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0;
                    bool isReparse = (findData.dwFileAttributes & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0;

                    if (isSubDir)
                    {
                        if (isReparse)
                        {
                            wipe?.SkipLink(childFullPath);
                            // 하위 폴더가 심볼릭 링크/정션이면 내부 탐색 없이 즉시 언링크
                            string longChild = SecurityManager.ToLongPath(childFullPath);
                            UnlinkReparseDirectory(longChild, log);
                        }
                        else
                        {
                            allDirs.Add(childFullPath);
                            dirQueue.Enqueue(childFullPath);
                        }
                    }
                    else
                    {
                        allFiles.Add(childFullPath);
                    }
                }
                while (NativeMethods.FindNextFileW(hFind, out findData));
                int error = Marshal.GetLastWin32Error();
                if (error == NativeMethods.ERROR_NO_MORE_FILES)
                    wipe?.ScanCompleted(currentDir);
                else
                    wipe?.ScanFailed(currentDir, $"Directory enumeration was interrupted (Win32 {error}: {new Win32Exception(error).Message}).");
            }
            finally
            {
                NativeMethods.FindClose(hFind);
            }
        }

        // 2단계: Phase 1 — 스토리지 유형별 최적 병렬 파일 삭제 (rmbrr worker 모델)
        if (allFiles.Count > 0)
        {
            if (allFiles.Count < ParallelThreshold)
            {
                for (int i = 0; i < allFiles.Count; i++)
                {
                    FastDeleteFile(allFiles[i], killLocks, wipe, log);
                }
            }
            else
            {
                Parallel.ForEach(allFiles, GetParallelOptionsForPath(rootDirPath), file =>
                {
                    FastDeleteFile(file, killLocks, wipe, log);
                });
            }
        }

        // 3단계: Phase 2 — 역순(Bottom-Up) 디렉터리 언링크 (ParallelDelete & rmbrr 모델)
        for (int i = allDirs.Count - 1; i >= 0; i--)
        {
            string dir = allDirs[i];
            string longDir = SecurityManager.ToLongPath(dir);

            if (NativeMethods.RemoveDirectoryW(longDir))
                continue;

            SecurityManager.ClearAttributes(longDir);
            if (NativeMethods.RemoveDirectoryW(longDir))
                continue;

            // rmx 스타일 짧은 백오프 재시도
            bool removed = false;
            for (int retry = 0; retry < 2; retry++)
            {
                Thread.Sleep(retry == 0 ? 5 : 15);
                if (NativeMethods.RemoveDirectoryW(longDir) || LowLevelNtDelete(longDir, null))
                {
                    removed = true;
                    break;
                }
            }
            if (removed)
                continue;

            // 잠금 및 권한 에스컬레이션
            SecurityManager.TakeOwnershipAndGrantFullControl(longDir);
            if (NativeMethods.RemoveDirectoryW(longDir))
                continue;

            if (killLocks)
            {
                ProcessUnlocker.UnlockPath(dir, killProcesses: true, log);
                if (NativeMethods.RemoveDirectoryW(longDir))
                    continue;
            }

            if (LowLevelNtDelete(longDir, log))
                continue;

            ScheduleDeleteOnReboot(longDir);
        }

        // 4단계: 루트 디렉터리 컨테이너 최종 제거
        if (NativeMethods.RemoveDirectoryW(longRoot))
            return;

        SecurityManager.ClearAttributes(longRoot);
        if (NativeMethods.RemoveDirectoryW(longRoot))
            return;

        SecurityManager.TakeOwnershipAndGrantFullControl(longRoot);
        if (NativeMethods.RemoveDirectoryW(longRoot))
            return;

        if (killLocks)
        {
            ProcessUnlocker.UnlockPath(rootDirPath, killProcesses: true, log);
            if (NativeMethods.RemoveDirectoryW(longRoot))
                return;
        }

        if (LowLevelNtDelete(longRoot, log))
            return;

        ScheduleDeleteOnReboot(longRoot);
    }

    private static void FastDeleteFile(
        string filePath,
        bool killLocks,
        SecureWipeTracker? wipe,
        Action<string>? log)
    {
        string longPath = SecurityManager.ToLongPath(filePath);

        wipe?.Overwrite(filePath, log);
        TryScrubFilenameBeforeDelete(ref filePath, ref longPath, wipe);

        // Fast Path 1: Direct native unlink (< 0.05ms)
        if (NativeMethods.DeleteFileW(longPath))
            return;

        // Fast Path 2: Clear Read-Only/Hidden attributes and retry
        SecurityManager.ClearAttributes(longPath);
        wipe?.Overwrite(filePath, log);
        TryScrubFilenameBeforeDelete(ref filePath, ref longPath, wipe);
        if (NativeMethods.DeleteFileW(longPath))
            return;

        // Fast Path 3: Low-Level NT POSIX Disposition
        if (LowLevelNtDelete(longPath, null))
            return;

        // Fast Path 4: rmx 적응형 마이크로 백오프 재시도 (안티바이러스 / 검색 인덱서 일시 점유 해제 대기)
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Thread.Sleep(attempt == 0 ? 5 : 15);
            wipe?.Overwrite(filePath, log);
            TryScrubFilenameBeforeDelete(ref filePath, ref longPath, wipe);
            if (NativeMethods.DeleteFileW(longPath) || LowLevelNtDelete(longPath, null))
                return;
        }

        // Stubborn file: escalate to full multi-tiered force delete
        ForceDeleteSingleTarget(filePath, isDirectory: false, killLocks, wipe, log);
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
    /// ArrayPool&lt;byte&gt; 가변 버퍼(64KB~1MB)를 재사용하여 GC(LOH) 압박 없이
    /// 파일 본문과 NTFS 대체 데이터 스트림(ADS)을 0으로 덮어쓰고 크기를 절삭합니다.
    /// 심볼릭 링크 및 OneDrive/iCloud 클라우드 스텁은 다운로드를 유발하지 않고 안전하게 건너뜁니다.
    /// </summary>
    public static SecureWipeFileResult SecureShredFile(string filePath, Action<string>? log = null)
    {
        try
        {
            string longPath = SecurityManager.ToLongPath(filePath);
            SecurityManager.ClearAttributes(longPath);

            // Inspect the opened object, not the path before opening it: a file link
            // must never redirect a secure overwrite to an unselected target, and
            // FILE_FLAG_OPEN_NO_RECALL prevents cloud stub hydration downloads.
            using var handle = new SafeFileHandle(NativeMethods.CreateFileW(
                longPath, NativeMethods.GENERIC_WRITE | NativeMethods.FILE_READ_ATTRIBUTES, NativeMethods.FILE_SHARE_ALL,
                IntPtr.Zero, NativeMethods.OPEN_EXISTING,
                NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT | NativeMethods.FILE_FLAG_OPEN_NO_RECALL |
                    NativeMethods.FILE_FLAG_WRITE_THROUGH | NativeMethods.FILE_FLAG_SEQUENTIAL_SCAN,
                IntPtr.Zero), ownsHandle: true);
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

            long length;
            using (var fs = new FileStream(handle, FileAccess.Write, bufferSize: 4096))
            {
                length = fs.Length;
                if (length > 0)
                {
                    int bufferSize = SelectWipeBufferSize(length);
                    byte[] rentedBuffer = ArrayPool<byte>.Shared.Rent(bufferSize);
                    int clearLen = (int)Math.Min(length, bufferSize);
                    Array.Clear(rentedBuffer, 0, clearLen);

                    try
                    {
                        long remaining = length;
                        fs.Position = 0;
                        while (remaining > 0)
                        {
                            int toWrite = (int)Math.Min(remaining, bufferSize);
                            fs.Write(rentedBuffer, 0, toWrite);
                            remaining -= toWrite;
                        }
                        fs.Flush(flushToDisk: true);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rentedBuffer);
                    }
                }

                fs.SetLength(0);
            }

            // 숨겨진 NTFS 대체 데이터 스트림(ADS)도 함께 0으로 덮어쓰고 제거합니다.
            int scrubbedStreams = ScrubAlternateDataStreams(longPath, log);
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
                    using var fs = new FileStream(adsHandle, FileAccess.Write, bufferSize: 4096);
                    long len = fs.Length;
                    if (len > 0)
                    {
                        int bufSize = SelectWipeBufferSize(len);
                        byte[] buf = ArrayPool<byte>.Shared.Rent(bufSize);
                        Array.Clear(buf, 0, (int)Math.Min(len, bufSize));
                        try
                        {
                            long remaining = len;
                            fs.Position = 0;
                            while (remaining > 0)
                            {
                                int toWrite = (int)Math.Min(remaining, bufSize);
                                fs.Write(buf, 0, toWrite);
                                remaining -= toWrite;
                            }
                            fs.Flush(flushToDisk: true);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buf);
                        }
                    }
                    fs.SetLength(0);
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
    /// 보안 덮어쓰기 완료 직후 언링크 전 무작위 파일명으로 Rename하여
    /// MFT 레코드에 잔존하는 원본 파일명·크기 메타데이터 흔적을 제거합니다.
    /// </summary>
    private static void TryScrubFilenameBeforeDelete(
        ref string filePath,
        ref string longPath,
        SecureWipeTracker? wipe)
    {
        if (wipe == null || !wipe.WasOverwritten(filePath))
            return;

        try
        {
            string? parentDir = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(parentDir))
                return;

            string randomPath = Path.Combine(parentDir, $".{Guid.NewGuid():N}");
            string longRandom = SecurityManager.ToLongPath(randomPath);

            if (NativeMethods.MoveFileExW(longPath, longRandom, 0))
            {
                wipe.Renamed(filePath, randomPath);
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
