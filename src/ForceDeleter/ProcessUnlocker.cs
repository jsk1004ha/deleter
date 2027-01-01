using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ForceDeleter;

public record LockingProcessInfo(int ProcessId, string Name, string Description, string AppType);

/// <summary>
/// 파일 및 디렉터리 잠금 탐지 및 핸들 강제 해제 모듈.
/// 참고 아키텍처:
/// - Microsoft PowerToys (File Locksmith): DOS -> NT 디바이스 경로 변환 및 파일 핸들 역추적
/// - winsiderss/systeminformer (Process Hacker): File ObjectTypeIndex 사전 필터링 + GetFileType(DISK) 무지연 고속 핸들 스캔
/// - Windows Restart Manager &amp; SCM: 애플리케이션·서비스 레벨 잠금 프로세스 식별 및 서비스 선중지
/// </summary>
public static class ProcessUnlocker
{
    private readonly record struct FileHandleEntry(uint ProcessId, IntPtr HandleValue, IntPtr ObjectPointer);
    private readonly record struct ResolvedFileHandle(uint ProcessId, IntPtr HandleValue, string NtPath);

    private static readonly ConcurrentDictionary<string, string> DevicePrefixCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim RestartManagerGate = new(16, 16);

    private static readonly HashSet<string> ProtectedServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "TrustedInstaller",
        "WinDefend",
        "EventLog",
        "RpcSs",
        "DcomLaunch",
        "LSM",
        "SamSs",
        "Schedule",
        "PlugPlay",
        "BrokerInfrastructure",
        "Power",
        "SystemEventsBroker",
        "ProfSvc",
        "UserManager"
    };

    private const int SnapshotTtlMs = 1500;
    private const int InitialSnapshotBufferSize = 2 * 1024 * 1024; // 2 MB
    private const int QueryNameBufferSize = 8192;

    private static readonly object SnapshotLock = new();
    private static FileHandleEntry[]? _cachedSnapshot;
    private static ResolvedFileHandle[]? _cachedResolvedSnapshot;
    private static long _cachedSnapshotTick;
    private static long _cachedResolvedSnapshotTick;
    private static int _lastSnapshotBufferSize = InitialSnapshotBufferSize;
    private static int _cachedFileObjectTypeIndex = -1;

    /// <summary>
    /// DOS 드라이브 경로(예: C:\Folder\file.txt 또는 C:\Folder\)를 정규 NT 커널 디바이스 경로
    /// (예: \Device\HarddiskVolume3\Folder\file.txt, 비루트 끝 백슬래시 제거)로 변환합니다.
    /// </summary>
    public static string? GetNtDevicePath(string dosPath)
    {
        if (string.IsNullOrWhiteSpace(dosPath))
            return null;

        try
        {
            string trimmed = SecurityManager.UnquoteAndTrimInput(dosPath);
            string resolved = SecurityManager.ResolveTargetPath(trimmed);
            string normalized;
            if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
                resolved.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                normalized = @"\\" + resolved[8..];
            }
            else if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                     resolved.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                     resolved.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                normalized = resolved[4..];
            }
            else
            {
                normalized = resolved;
            }

            string root = Path.GetPathRoot(normalized) ?? string.Empty; // e.g. "C:\"
            string drive = root.TrimEnd('\\'); // e.g. "C:"

            if (drive.Length == 2 && drive[1] == ':')
            {
                string ntDevice = DevicePrefixCache.GetOrAdd(drive, static d =>
                {
                    char[] buf = new char[512];
                    uint chars = NativeMethods.QueryDosDeviceW(d, buf, (uint)buf.Length);
                    if (chars > 0)
                    {
                        int nullIdx = Array.IndexOf(buf, '\0', 0, (int)Math.Min(chars, (uint)buf.Length));
                        int len = nullIdx >= 0 ? nullIdx : (int)Math.Min(chars, (uint)buf.Length);
                        if (len > 0)
                            return new string(buf, 0, len).TrimEnd('\\');
                    }
                    return string.Empty;
                });

                if (!string.IsNullOrEmpty(ntDevice))
                {
                    ReadOnlySpan<char> subPath = normalized.AsSpan(root.Length).Trim('\\');
                    return subPath.IsEmpty
                        ? string.Concat(ntDevice, "\\")
                        : string.Concat(ntDevice.AsSpan(), "\\".AsSpan(), subPath);
                }
            }

            return normalized.Length > 3 ? normalized.TrimEnd('\\') : normalized;
        }
        catch
        {
            return dosPath;
        }
    }

    /// <summary>
    /// O(1) NT 커널 IoCheckShareAccess + MmFlushImageSection 배타적 공유 프로브(~2.5µs).
    /// 단일 파일이 어떤 프로세스에도 열려 있지 않고 이미지 섹션으로도 매핑되지 않았음을
    /// Restart Manager RPC나 50,000개 시스템 핸들 스캔 없이 즉시 증명합니다.
    /// </summary>
    internal static bool IsDefinitelyUnlockedFile(string longPath, out bool isDirectory, out bool exists)
    {
        // Fast 1-syscall probe: try opening as a non-directory file with DELETE and exclusive share (0).
        // For 99.9% of ordinary unlocked writable files, this succeeds in a single kernel round-trip!
        IntPtr hFast = NativeMethods.CreateFileW(
            longPath,
            NativeMethods.DELETE,
            0,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT | NativeMethods.FILE_FLAG_OPEN_NO_RECALL,
            IntPtr.Zero);

        if (hFast != IntPtr.Zero && hFast != NativeMethods.INVALID_HANDLE_VALUE)
        {
            NativeMethods.CloseHandle(hFast);
            isDirectory = false;
            exists = true;
            return true;
        }

        int fastErr = Marshal.GetLastWin32Error();
        if (fastErr is NativeMethods.ERROR_FILE_NOT_FOUND or NativeMethods.ERROR_PATH_NOT_FOUND)
        {
            isDirectory = false;
            exists = false;
            return true;
        }

        uint attrs = NativeMethods.GetFileAttributesW(longPath);
        if (attrs == NativeMethods.INVALID_FILE_ATTRIBUTES)
        {
            int err = Marshal.GetLastWin32Error();
            isDirectory = false;
            exists = err is not (NativeMethods.ERROR_FILE_NOT_FOUND or NativeMethods.ERROR_PATH_NOT_FOUND);
            return !exists;
        }

        exists = true;
        isDirectory = (attrs & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0;
        if (isDirectory)
            return false; // Directory handles do not reflect handles open on descendant files.

        if ((attrs & NativeMethods.FILE_ATTRIBUTE_READONLY) != 0 && !MightBeMappedImage(longPath))
        {
            IntPtr hRo = NativeMethods.CreateFileW(
                longPath,
                NativeMethods.GENERIC_READ,
                0,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT | NativeMethods.FILE_FLAG_OPEN_NO_RECALL,
                IntPtr.Zero);

            if (hRo != IntPtr.Zero && hRo != NativeMethods.INVALID_HANDLE_VALUE)
            {
                NativeMethods.CloseHandle(hRo);
                return true;
            }
        }

        return false;
    }

    private static bool MightBeMappedImage(ReadOnlySpan<char> path)
    {
        int dot = path.LastIndexOf('.');
        if (dot < 0) return false;
        ReadOnlySpan<char> ext = path[dot..];
        return ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".sys", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ocx", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTargetDirectory(string targetPath, string longPath)
    {
        uint attrs = NativeMethods.GetFileAttributesW(longPath);
        if (attrs != NativeMethods.INVALID_FILE_ATTRIBUTES)
            return (attrs & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0;
        return Directory.Exists(targetPath);
    }

    /// <summary>
    /// Restart Manager 및 NT 핸들 테이블 스캔을 결합하여 대상을 점유 중인 모든 프로세스를 정밀 식별합니다.
    /// </summary>
    public static List<LockingProcessInfo> FindLockingProcesses(string path, Action<string>? log = null)
    {
        var result = new List<LockingProcessInfo>();
        if (string.IsNullOrWhiteSpace(path))
            return result;

        string longPath = SecurityManager.ToLongPath(path);
        if (IsDefinitelyUnlockedFile(longPath, out bool isDir, out bool exists) || !exists)
            return result;

        var seenPids = new HashSet<int>();

        // 1단계: Windows Restart Manager (데스크톱 앱, 서비스 식별; 동시 세션 64개 한도 보호)
        if (!isDir)
        {
            RestartManagerGate.Wait();
            try
            {
                string sessionKey = Guid.NewGuid().ToString("N");
                int res = NativeMethods.RmStartSession(out uint sessionHandle, 0, sessionKey);
                if (res == 0)
                {
                    try
                    {
                        string[] resources = [SecurityManager.ResolveTargetPath(path)];
                        res = NativeMethods.RmRegisterResources(sessionHandle, (uint)resources.Length, resources, 0, null, 0, null);
                        if (res == 0)
                        {
                            uint nProcInfoNeeded = 0;
                            uint nProcInfo = 0;
                            uint lpdwRebootReasons = NativeMethods.RmRebootReasonNone;

                            res = NativeMethods.RmGetList(sessionHandle, out nProcInfoNeeded, ref nProcInfo, null, ref lpdwRebootReasons);
                            if (res == NativeMethods.ERROR_MORE_DATA && nProcInfoNeeded > 0)
                            {
                                var processInfo = new NativeMethods.RM_PROCESS_INFO[nProcInfoNeeded];
                                nProcInfo = nProcInfoNeeded;

                                res = NativeMethods.RmGetList(sessionHandle, out nProcInfoNeeded, ref nProcInfo, processInfo, ref lpdwRebootReasons);
                                if (res == 0)
                                {
                                    for (int i = 0; i < nProcInfo; i++)
                                    {
                                        int pid = (int)processInfo[i].Process.dwProcessId;
                                        if (seenPids.Add(pid))
                                        {
                                            string appName = processInfo[i].strAppName;
                                            string svcName = processInfo[i].strServiceShortName;
                                            string displayName = !string.IsNullOrEmpty(appName) ? appName :
                                                                 !string.IsNullOrEmpty(svcName) ? svcName : $"PID {pid}";

                                            string appTypeStr = processInfo[i].ApplicationType switch
                                            {
                                                1 => "MainWindow",
                                                2 => "OtherWindow",
                                                3 => "Service",
                                                4 => "Explorer",
                                                5 => "Console",
                                                6 => "Critical",
                                                _ => "Unknown"
                                            };

                                            result.Add(new LockingProcessInfo(pid, displayName, svcName, appTypeStr));
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"[!] Restart Manager detection note: {ex.Message}");
                    }
                    finally
                    {
                        NativeMethods.RmEndSession(sessionHandle);
                    }
                }
            }
            finally
            {
                RestartManagerGate.Release();
            }
        }

        // 2단계: Restart Manager에서 감지되지 않았거나 디렉터리 대상인 경우 캐싱된 NT 핸들 인덱스 스캔
        if (result.Count == 0)
        {
            try
            {
                EnumerateHandleLockingProcesses(path, isDir, result, seenPids);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[!] Handle table detection note: {ex.Message}");
            }
        }

        return result;
    }

    /// <summary>
    /// 원격 파일 핸들을 강제 해제하고, 필요 시 점유 서비스 중지 및 프로세스 트리를 종료합니다.
    /// </summary>
    public static void UnlockPath(string path, bool killProcesses = true, Action<string>? log = null)
    {
        try
        {
            CloseFileHandles(path, log);
            if (killProcesses)
            {
                KillLockingProcesses(path, log);
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[!] UnlockPath error: {ex.Message}");
        }
    }

    /// <summary>
    /// 대상을 잠그고 있는 Windows 서비스를 우선 정상 중지하고, 잔여 프로세스 트리 전체를 강제 종료합니다.
    /// </summary>
    public static int KillLockingProcesses(string path, Action<string>? log = null)
    {
        var lockingProcesses = FindLockingProcesses(path, log);
        int killedCount = 0;
        int currentPid = Environment.ProcessId;

        foreach (var lockInfo in lockingProcesses)
        {
            try
            {
                if (lockInfo.ProcessId == currentPid || lockInfo.ProcessId <= 4)
                {
                    log?.Invoke($"[!] Skipping protected system process {lockInfo.Name} (PID: {lockInfo.ProcessId})");
                    continue;
                }

                // 자동 재시작 복구 정책이 걸린 Windows 서비스의 재잠금 루프를 막기 위해
                // 프로세스 강제 종료 전 서비스 정지를 먼저 시도합니다.
                if (TryStopLockingServices(lockInfo, log))
                {
                    killedCount++;
                    InvalidateHandleSnapshot();
                    continue;
                }

                using var proc = Process.GetProcessById(lockInfo.ProcessId);
                if (!proc.HasExited)
                {
                    log?.Invoke($"[x] Terminating process {proc.ProcessName} (PID: {proc.Id}) and its child tree...");
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1500);
                    killedCount++;
                    InvalidateHandleSnapshot();
                    log?.Invoke($"[✓] Process tree terminated: {proc.ProcessName}");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[!] Failed to terminate {lockInfo.Name} (PID: {lockInfo.ProcessId}): {ex.Message}");
            }
        }

        return killedCount;
    }

    /// <summary>
    /// 호스트 프로세스를 종료하지 않고 열려 있는 대상 파일 핸들만 원격으로 강제 닫습니다.
    /// (DuplicateHandle with DUPLICATE_CLOSE_SOURCE)
    /// </summary>
    public static int CloseFileHandles(string targetPath, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return 0;

        string longPath = SecurityManager.ToLongPath(targetPath);
        if (IsDefinitelyUnlockedFile(longPath, out bool isDirectory, out bool exists))
            return 0;
        if (!exists)
            return 0;

        string? targetNtPath = GetNtDevicePath(targetPath);
        if (string.IsNullOrEmpty(targetNtPath))
            return 0;

        string targetNtTrimmed = targetNtPath.TrimEnd('\\');
        string targetNtDirPrefix = targetNtTrimmed + "\\";

        int closedCount = 0;
        ResolvedFileHandle[] resolvedEntries = GetResolvedFileHandleSnapshot(allowCached: false);
        if (resolvedEntries.Length == 0)
            return 0;

        var processHandles = new Dictionary<uint, IntPtr>(32);
        try
        {
            for (int i = 0; i < resolvedEntries.Length; i++)
            {
                ResolvedFileHandle entry = resolvedEntries[i];
                bool isMatch = isDirectory
                    ? (entry.NtPath.Equals(targetNtTrimmed, StringComparison.OrdinalIgnoreCase) ||
                       entry.NtPath.Equals(targetNtPath, StringComparison.OrdinalIgnoreCase) ||
                       entry.NtPath.StartsWith(targetNtDirPrefix, StringComparison.OrdinalIgnoreCase))
                    : entry.NtPath.Equals(targetNtPath, StringComparison.OrdinalIgnoreCase);

                if (!isMatch)
                    continue;

                IntPtr hProcess = GetOrOpenProcess(processHandles, entry.ProcessId);
                if (hProcess == IntPtr.Zero)
                    continue;

                if (NativeMethods.DuplicateHandle(
                        hProcess,
                        entry.HandleValue,
                        IntPtr.Zero,
                        out _,
                        0, false, NativeMethods.DUPLICATE_CLOSE_SOURCE))
                {
                    closedCount++;
                    log?.Invoke($"[✓] Closed handle in PID {entry.ProcessId} for {Path.GetFileName(targetPath)}");
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[!] Handle closing error: {ex.Message}");
        }
        finally
        {
            CloseProcessHandleCache(processHandles);
            if (closedCount > 0)
                InvalidateHandleSnapshot();
        }

        return closedCount;
    }

    internal static void InvalidateHandleSnapshot()
    {
        lock (SnapshotLock)
        {
            _cachedSnapshot = null;
            _cachedResolvedSnapshot = null;
            _cachedSnapshotTick = 0;
            _cachedResolvedSnapshotTick = 0;
        }
    }

    internal static int CachedFileObjectTypeIndex
    {
        get
        {
            EnsureFileObjectTypeIndex();
            return Volatile.Read(ref _cachedFileObjectTypeIndex);
        }
    }

    private static void EnumerateHandleLockingProcesses(
        string targetPath,
        bool isDirectory,
        List<LockingProcessInfo> result,
        HashSet<int> seenPids)
    {
        string? targetNtPath = GetNtDevicePath(targetPath);
        if (string.IsNullOrEmpty(targetNtPath))
            return;

        string targetNtTrimmed = targetNtPath.TrimEnd('\\');
        string targetNtDirPrefix = targetNtTrimmed + "\\";

        ResolvedFileHandle[] resolvedEntries = GetResolvedFileHandleSnapshot(allowCached: true);
        for (int i = 0; i < resolvedEntries.Length; i++)
        {
            ResolvedFileHandle entry = resolvedEntries[i];
            int pid = unchecked((int)entry.ProcessId);
            if (seenPids.Contains(pid))
                continue;

            bool isMatch = isDirectory
                ? (entry.NtPath.Equals(targetNtTrimmed, StringComparison.OrdinalIgnoreCase) ||
                   entry.NtPath.Equals(targetNtPath, StringComparison.OrdinalIgnoreCase) ||
                   entry.NtPath.StartsWith(targetNtDirPrefix, StringComparison.OrdinalIgnoreCase))
                : entry.NtPath.Equals(targetNtPath, StringComparison.OrdinalIgnoreCase);

            if (isMatch && seenPids.Add(pid))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    string moduleName = string.Empty;
                    try { moduleName = p.MainModule?.ModuleName ?? string.Empty; } catch { }
                    result.Add(new LockingProcessInfo(pid, p.ProcessName, moduleName, "ProcessHandle"));
                }
                catch
                {
                    result.Add(new LockingProcessInfo(pid, $"PID {pid}", "", "ProcessHandle"));
                }
            }
        }
    }

    private static ResolvedFileHandle[] GetResolvedFileHandleSnapshot(bool allowCached)
    {
        if (allowCached)
        {
            lock (SnapshotLock)
            {
                if (_cachedResolvedSnapshot != null &&
                    (Environment.TickCount64 - _cachedResolvedSnapshotTick) < SnapshotTtlMs)
                {
                    return _cachedResolvedSnapshot;
                }
            }
        }

        FileHandleEntry[] entries = GetFileHandleSnapshot(allowCached);
        if (entries.Length == 0)
            return [];

        IntPtr currentProcess = NativeMethods.GetCurrentProcess();
        var processHandles = new Dictionary<uint, IntPtr>(64);
        var objectPathCache = new Dictionary<IntPtr, string?>(Math.Min(entries.Length, 4096));
        var resolved = new List<ResolvedFileHandle>(Math.Min(entries.Length, 2048));
        byte[] nameBuffer = ArrayPool<byte>.Shared.Rent(QueryNameBufferSize);

        try
        {
            for (int i = 0; i < entries.Length; i++)
            {
                FileHandleEntry entry = entries[i];
                if (entry.ObjectPointer != IntPtr.Zero &&
                    objectPathCache.TryGetValue(entry.ObjectPointer, out string? cachedPath))
                {
                    if (!string.IsNullOrEmpty(cachedPath))
                        resolved.Add(new ResolvedFileHandle(entry.ProcessId, entry.HandleValue, cachedPath));
                    continue;
                }

                IntPtr hProcess = GetOrOpenProcess(processHandles, entry.ProcessId);
                if (hProcess == IntPtr.Zero)
                    continue;

                if (!NativeMethods.DuplicateHandle(
                        hProcess,
                        entry.HandleValue,
                        currentProcess,
                        out IntPtr hDup,
                        0, false, NativeMethods.DUPLICATE_SAME_ACCESS))
                {
                    continue;
                }

                try
                {
                    string? handleName = null;
                    if (NativeMethods.GetFileType(hDup) == NativeMethods.FILE_TYPE_DISK)
                    {
                        handleName = QueryObjectName(hDup, nameBuffer);
                    }

                    if (entry.ObjectPointer != IntPtr.Zero)
                        objectPathCache[entry.ObjectPointer] = handleName;

                    if (!string.IsNullOrEmpty(handleName))
                        resolved.Add(new ResolvedFileHandle(entry.ProcessId, entry.HandleValue, handleName));
                }
                finally
                {
                    NativeMethods.CloseHandle(hDup);
                }
            }
        }
        finally
        {
            CloseProcessHandleCache(processHandles);
            ArrayPool<byte>.Shared.Return(nameBuffer);
        }

        ResolvedFileHandle[] snapshot = resolved.Count == 0 ? [] : resolved.ToArray();
        lock (SnapshotLock)
        {
            _cachedResolvedSnapshot = snapshot;
            _cachedResolvedSnapshotTick = Environment.TickCount64;
        }
        return snapshot;
    }

    private static FileHandleEntry[] GetFileHandleSnapshot(bool allowCached)
    {
        if (allowCached)
        {
            lock (SnapshotLock)
            {
                if (_cachedSnapshot != null && (Environment.TickCount64 - _cachedSnapshotTick) < SnapshotTtlMs)
                {
                    return _cachedSnapshot;
                }
            }
        }

        EnsureFileObjectTypeIndex();
        int fileTypeIndex = Volatile.Read(ref _cachedFileObjectTypeIndex);
        FileHandleEntry[] snapshot = QueryExtendedFileHandles(fileTypeIndex, probePid: 0, probeHandle: IntPtr.Zero, out _);

        lock (SnapshotLock)
        {
            _cachedSnapshot = snapshot;
            _cachedSnapshotTick = Environment.TickCount64;
        }

        return snapshot;
    }

    private static void EnsureFileObjectTypeIndex()
    {
        if (Volatile.Read(ref _cachedFileObjectTypeIndex) >= 0)
            return;

        lock (SnapshotLock)
        {
            if (_cachedFileObjectTypeIndex >= 0)
                return;

            string probePath = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrEmpty(probePath))
                probePath = Environment.CurrentDirectory;

            IntPtr hProbe = NativeMethods.CreateFileW(
                probePath,
                0,
                NativeMethods.FILE_SHARE_ALL,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                NativeMethods.FILE_FLAG_BACKUP_SEMANTICS,
                IntPtr.Zero);

            if (hProbe == IntPtr.Zero || hProbe == NativeMethods.INVALID_HANDLE_VALUE)
                return;

            try
            {
                _ = QueryExtendedFileHandles(
                    fileTypeIndexFilter: -1,
                    probePid: (uint)Environment.ProcessId,
                    probeHandle: hProbe,
                    out int detectedTypeIndex);

                if (detectedTypeIndex >= 0)
                {
                    Volatile.Write(ref _cachedFileObjectTypeIndex, detectedTypeIndex);
                }
            }
            finally
            {
                NativeMethods.CloseHandle(hProbe);
            }
        }
    }

    private static unsafe FileHandleEntry[] QueryExtendedFileHandles(
        int fileTypeIndexFilter,
        uint probePid,
        IntPtr probeHandle,
        out int detectedProbeTypeIndex)
    {
        detectedProbeTypeIndex = -1;
        uint currentPid = (uint)Environment.ProcessId;
        int bufferSize = Math.Max(Volatile.Read(ref _lastSnapshotBufferSize), InitialSnapshotBufferSize);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);

        try
        {
            int status;
            int returnLength = 0;

            while (true)
            {
                fixed (byte* pBuf = buffer)
                {
                    status = NativeMethods.NtQuerySystemInformation(
                        NativeMethods.SystemExtendedHandleInformation,
                        (IntPtr)pBuf,
                        buffer.Length,
                        out returnLength);
                }

                if (status != NativeMethods.STATUS_INFO_LENGTH_MISMATCH)
                    break;

                int nextSize = Math.Max(buffer.Length * 2, returnLength + 0x40000);
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = ArrayPool<byte>.Shared.Rent(nextSize);
            }

            if (status != NativeMethods.STATUS_SUCCESS)
                return [];

            Volatile.Write(ref _lastSnapshotBufferSize, Math.Max(returnLength + 0x40000, InitialSnapshotBufferSize));

            fixed (byte* pBuf = buffer)
            {
                long handleCount = IntPtr.Size == 8 ? *(long*)pBuf : *(int*)pBuf;
                if (handleCount <= 0)
                    return [];

                int headerSize = IntPtr.Size * 2;
                int entrySize = sizeof(NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX);
                long maxPossible = (buffer.Length - headerSize) / entrySize;
                int count = (int)Math.Min(handleCount, maxPossible);

                if (probeHandle != IntPtr.Zero)
                {
                    byte* entryPtr = pBuf + headerSize;
                    for (int i = 0; i < count; i++)
                    {
                        NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX* entry =
                            (NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX*)(entryPtr + ((long)i * entrySize));
                        if ((ulong)entry->UniqueProcessId == probePid && entry->HandleValue == probeHandle)
                        {
                            detectedProbeTypeIndex = entry->ObjectTypeIndex;
                            break;
                        }
                    }
                    return [];
                }

                var list = new List<FileHandleEntry>(Math.Min(count, 4096));
                byte* ptr = pBuf + headerSize;
                for (int i = 0; i < count; i++)
                {
                    NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX* entry =
                        (NativeMethods.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX*)(ptr + ((long)i * entrySize));
                    if (fileTypeIndexFilter >= 0 && entry->ObjectTypeIndex != fileTypeIndexFilter)
                        continue;

                    ulong rawPid = (ulong)entry->UniqueProcessId;
                    if (rawPid <= 4 || rawPid == currentPid || rawPid > uint.MaxValue)
                        continue;

                    list.Add(new FileHandleEntry((uint)rawPid, entry->HandleValue, entry->Object));
                }

                return list.Count == 0 ? [] : list.ToArray();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static IntPtr GetOrOpenProcess(Dictionary<uint, IntPtr> cache, uint pid)
    {
        if (cache.TryGetValue(pid, out IntPtr existing))
            return existing;

        IntPtr hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_DUP_HANDLE, false, pid);
        cache[pid] = hProcess;
        return hProcess;
    }

    private static void CloseProcessHandleCache(Dictionary<uint, IntPtr> cache)
    {
        foreach (IntPtr handle in cache.Values)
        {
            if (handle != IntPtr.Zero)
                NativeMethods.CloseHandle(handle);
        }
        cache.Clear();
    }

    /// <summary>
    /// GetFileType(FILE_TYPE_DISK) 검증을 거친 디스크 파일 핸들의 NT 이름을 풀링된 버퍼로 무지연 조회합니다.
    /// </summary>
    private static unsafe string? QueryObjectName(IntPtr handle, byte[] nameBuffer)
    {
        try
        {
            fixed (byte* pBuf = nameBuffer)
            {
                if (NativeMethods.NtQueryObject(
                        handle,
                        NativeMethods.ObjectNameInformation,
                        (IntPtr)pBuf,
                        nameBuffer.Length,
                        out _) == NativeMethods.STATUS_SUCCESS)
                {
                    NativeMethods.OBJECT_NAME_INFORMATION* oni = (NativeMethods.OBJECT_NAME_INFORMATION*)pBuf;
                    if (oni->Name.Buffer != IntPtr.Zero && oni->Name.Length > 0)
                    {
                        return Marshal.PtrToStringUni(oni->Name.Buffer, oni->Name.Length / 2);
                    }
                }
            }
        }
        catch
        {
            // Ignored
        }

        return null;
    }

    /// <summary>
    /// 잠금 프로세스가 Windows 서비스인 경우 SCM을 통해 정상 중지하여 자동 재시작 복구 루프를 차단합니다.
    /// 공유 svchost 그룹은 건드리지 않고, Restart Manager가 지정한 서비스 또는 전용 프로세스 서비스만 대상화합니다.
    /// </summary>
    private static bool TryStopLockingServices(LockingProcessInfo lockInfo, Action<string>? log)
    {
        var serviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.Equals(lockInfo.AppType, "Service", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(lockInfo.Description))
        {
            serviceNames.Add(lockInfo.Description.Trim());
        }

        foreach (string ownSvc in FindOwnProcessServicesForPid((uint)lockInfo.ProcessId))
        {
            serviceNames.Add(ownSvc);
        }

        if (serviceNames.Count == 0)
            return false;

        IntPtr hScm = NativeMethods.OpenSCManagerW(null, null, NativeMethods.SC_MANAGER_CONNECT);
        if (hScm == IntPtr.Zero)
            return false;

        bool stoppedAny = false;
        try
        {
            foreach (string svcName in serviceNames)
            {
                if (ProtectedServices.Contains(svcName))
                {
                    log?.Invoke($"[!] Skipping protected system service: {svcName}");
                    continue;
                }

                IntPtr hSvc = NativeMethods.OpenServiceW(hScm, svcName, NativeMethods.SERVICE_STOP | NativeMethods.SERVICE_QUERY_STATUS);
                if (hSvc == IntPtr.Zero)
                    continue;

                try
                {
                    if (NativeMethods.ControlService(hSvc, NativeMethods.SERVICE_CONTROL_STOP, out _))
                    {
                        log?.Invoke($"[x] Stopping locking service '{svcName}' (PID: {lockInfo.ProcessId}) to prevent auto-restart...");
                        if (WaitForServiceStop(hSvc, timeoutMs: 2000))
                        {
                            stoppedAny = true;
                            log?.Invoke($"[✓] Service stopped: {svcName}");
                        }
                    }
                }
                finally
                {
                    NativeMethods.CloseServiceHandle(hSvc);
                }
            }
        }
        finally
        {
            NativeMethods.CloseServiceHandle(hScm);
        }

        if (!stoppedAny)
            return false;

        // 서비스 중지로 호스트 프로세스도 종료되었는지 확인
        try
        {
            using var proc = Process.GetProcessById(lockInfo.ProcessId);
            return proc.HasExited || proc.WaitForExit(500);
        }
        catch (ArgumentException)
        {
            return true; // 이미 종료됨
        }
        catch
        {
            return false;
        }
    }

    private static unsafe bool WaitForServiceStop(IntPtr hService, int timeoutMs)
    {
        var status = new NativeMethods.SERVICE_STATUS_PROCESS();
        int elapsed = 0;
        while (elapsed < timeoutMs)
        {
            if (NativeMethods.QueryServiceStatusEx(
                    hService,
                    NativeMethods.SC_ENUM_PROCESS_INFO,
                    (IntPtr)(&status),
                    (uint)sizeof(NativeMethods.SERVICE_STATUS_PROCESS),
                    out _))
            {
                if (status.dwCurrentState == NativeMethods.SERVICE_STOPPED)
                    return true;
            }
            Thread.Sleep(100);
            elapsed += 100;
        }
        return false;
    }

    private static unsafe List<string> FindOwnProcessServicesForPid(uint pid)
    {
        var matches = new List<string>();
        IntPtr hScm = NativeMethods.OpenSCManagerW(null, null, NativeMethods.SC_MANAGER_CONNECT | NativeMethods.SC_MANAGER_ENUMERATE_SERVICE);
        if (hScm == IntPtr.Zero)
            return matches;

        try
        {
            uint resumeHandle = 0;
            NativeMethods.EnumServicesStatusExW(
                hScm,
                NativeMethods.SC_ENUM_PROCESS_INFO,
                NativeMethods.SERVICE_WIN32_OWN_PROCESS,
                NativeMethods.SERVICE_ACTIVE,
                IntPtr.Zero,
                0,
                out uint bytesNeeded,
                out _,
                ref resumeHandle,
                IntPtr.Zero);

            if (bytesNeeded == 0)
                return matches;

            byte[] buffer = ArrayPool<byte>.Shared.Rent((int)bytesNeeded + 4096);
            try
            {
                resumeHandle = 0;
                fixed (byte* pBuf = buffer)
                {
                    if (!NativeMethods.EnumServicesStatusExW(
                            hScm,
                            NativeMethods.SC_ENUM_PROCESS_INFO,
                            NativeMethods.SERVICE_WIN32_OWN_PROCESS,
                            NativeMethods.SERVICE_ACTIVE,
                            (IntPtr)pBuf,
                            (uint)buffer.Length,
                            out _,
                            out uint servicesReturned,
                            ref resumeHandle,
                            IntPtr.Zero))
                    {
                        return matches;
                    }

                    int structSize = sizeof(NativeMethods.ENUM_SERVICE_STATUS_PROCESS);
                    for (uint i = 0; i < servicesReturned; i++)
                    {
                        NativeMethods.ENUM_SERVICE_STATUS_PROCESS* svc =
                            (NativeMethods.ENUM_SERVICE_STATUS_PROCESS*)(pBuf + ((long)i * structSize));
                        if (svc->ServiceStatusProcess.dwProcessId == pid && svc->lpServiceName != IntPtr.Zero)
                        {
                            string? name = Marshal.PtrToStringUni(svc->lpServiceName);
                            if (!string.IsNullOrWhiteSpace(name))
                                matches.Add(name);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch
        {
            // Ignored
        }
        finally
        {
            NativeMethods.CloseServiceHandle(hScm);
        }

        return matches;
    }
}
