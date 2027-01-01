using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ForceDeleter;

public enum TargetFileType
{
    Document,
    Folder,
    Image,
    Archive,
    Executable,
    Generic
}

public enum ItemLockStatus
{
    Checking,
    Ready,      // Green dot: unlocked, ready to delete
    Locked,     // Orange/Yellow dot: locked by one or more processes
    Protected   // Red dot: system or permission denied
}

/// <summary>
/// 삭제 대상 파일/폴더 모델.
/// 단일 GetFileAttributesExW 호출로 메타데이터를 조회하고, 폴더는 64KB 풀링 버퍼 기반
/// NtQueryDirectoryFile 병렬 작업 큐(파일 문자열 무할당)로 총 용량과 파일 수를 초고속 집계합니다.
/// </summary>
public class TargetItem
{
    private const int DirectoryQueryBufferSize = 64 * 1024;

    public string FullPath { get; set; }
    public string Name { get; set; }
    public bool IsDirectory { get; set; }
    public TargetFileType FileType { get; set; }
    public ItemLockStatus Status { get; set; } = ItemLockStatus.Checking;
    public List<LockingProcessInfo> LockingProcesses { get; set; } = [];
    public long FileSizeBytes { get; set; }
    public int FileCount { get; set; } = 1;
    public bool IsSizeCalculated { get; private set; }

    public TargetItem(string path)
    {
        string trimmed = path.Trim('\"');
        if (!SecurityManager.NeedsLiteralExtendedPrefix(trimmed))
            trimmed = trimmed.Trim(' ');
        FullPath = SecurityManager.ResolveTargetPath(trimmed);
        Name = Path.GetFileName(FullPath);
        if (string.IsNullOrEmpty(Name))
            Name = FullPath; // Root drive like C:\

        string longPath = SecurityManager.ToLongPath(FullPath);
        if (NativeMethods.GetFileAttributesExW(longPath, NativeMethods.GetFileExInfoStandard, out NativeMethods.WIN32_FILE_ATTRIBUTE_DATA attrData))
        {
            IsDirectory = (attrData.dwFileAttributes & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0;
            if (IsDirectory)
            {
                FileType = TargetFileType.Folder;
                FileSizeBytes = 0;
                FileCount = 0;
                IsSizeCalculated = false;
            }
            else
            {
                FileType = ClassifyExtension(Path.GetExtension(FullPath));
                FileSizeBytes = ((long)attrData.nFileSizeHigh << 32) | attrData.nFileSizeLow;
                FileCount = 1;
                IsSizeCalculated = true;
            }
        }
        else
        {
            IsDirectory = Directory.Exists(FullPath);
            if (IsDirectory)
            {
                FileType = TargetFileType.Folder;
                FileSizeBytes = 0;
                FileCount = 0;
                IsSizeCalculated = false;
            }
            else
            {
                FileType = ClassifyExtension(Path.GetExtension(FullPath));
                FileSizeBytes = 0;
                FileCount = 1;
                IsSizeCalculated = true;
            }
        }
    }

    /// <summary>
    /// 디렉토리의 총 파일 수와 용량을 병렬 NtQueryDirectoryFile(무마샬링, 파일명 문자열 무할당)로 초고속 집계합니다.
    /// (심볼릭 링크/정션은 무한 루프 및 외부 트리 탐색 방지를 위해 건너뜀)
    /// </summary>
    public Task PopulateDirectoryMetricsAsync(Action? onCompleted = null, CancellationToken cancellationToken = default)
    {
        if (!IsDirectory || IsSizeCalculated)
        {
            onCompleted?.Invoke();
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            AccumulateDirectoryTreeParallel(FullPath, out long totalSize, out int totalFiles, cancellationToken);
            FileSizeBytes = totalSize;
            FileCount = Math.Max(1, totalFiles);
            IsSizeCalculated = true;
            onCompleted?.Invoke();
        }, cancellationToken);
    }

    private static void AccumulateDirectoryTreeParallel(
        string rootPath,
        out long totalSize,
        out int totalFiles,
        CancellationToken token)
    {
        totalSize = 0;
        totalFiles = 0;
        if (token.IsCancellationRequested)
            return;

        string longRoot = SecurityManager.ToLongPath(rootPath);
        uint rootAttrs = NativeMethods.GetFileAttributesW(longRoot);
        if (rootAttrs == NativeMethods.INVALID_FILE_ATTRIBUTES ||
            (rootAttrs & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            return;
        }

        var dirQueue = new ConcurrentQueue<string>();
        dirQueue.Enqueue(longRoot.TrimEnd('\\'));
        int pendingDirs = 1;
        long sharedBytes = 0;
        int sharedFiles = 0;

        int maxWorkers = Math.Clamp(ForceDeleteEngine.GetOptimalParallelism(rootPath), 2, 16);
        using var doneEvent = new ManualResetEventSlim(false);

        int spawned = 1;
        Action workerBody = () =>
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(DirectoryQueryBufferSize);
            long localBytes = 0;
            int localFiles = 0;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (dirQueue.TryDequeue(out string? currentLongDir))
                    {
                        ScanSingleDirectoryNt(
                            currentLongDir,
                            buffer,
                            dirQueue,
                            ref pendingDirs,
                            ref spawned,
                            maxWorkers,
                            ref localBytes,
                            ref localFiles,
                            token,
                            out bool spawnMore);

                        if (Interlocked.Decrement(ref pendingDirs) == 0)
                        {
                            doneEvent.Set();
                            break;
                        }
                    }
                    else if (Volatile.Read(ref pendingDirs) == 0)
                    {
                        break;
                    }
                    else
                    {
                        Thread.SpinWait(16);
                        if (dirQueue.IsEmpty && Volatile.Read(ref pendingDirs) > 0)
                            Thread.Yield();
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                if (localBytes != 0)
                    Interlocked.Add(ref sharedBytes, localBytes);
                if (localFiles != 0)
                    Interlocked.Add(ref sharedFiles, localFiles);
            }
        };

        var tasks = new Task[maxWorkers - 1];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(workerBody);
        }
        workerBody();
        doneEvent.Wait(token);
        Task.WaitAll(tasks);

        totalSize = Volatile.Read(ref sharedBytes);
        totalFiles = Volatile.Read(ref sharedFiles);
    }

    private static unsafe void ScanSingleDirectoryNt(
        string longDir,
        byte[] buffer,
        ConcurrentQueue<string> dirQueue,
        ref int pendingDirs,
        ref int spawned,
        int maxWorkers,
        ref long localBytes,
        ref int localFiles,
        CancellationToken token,
        out bool spawnMore)
    {
        spawnMore = false;
        IntPtr hDir = NativeMethods.CreateFileW(
            longDir,
            NativeMethods.FILE_LIST_DIRECTORY | NativeMethods.SYNCHRONIZE,
            NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (hDir == IntPtr.Zero || hDir == NativeMethods.INVALID_HANDLE_VALUE)
            return;

        try
        {
            bool restart = true;
            fixed (byte* pBuf = buffer)
            {
                while (!token.IsCancellationRequested)
                {
                    int status = NativeMethods.NtQueryDirectoryFile(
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
                    if (status != NativeMethods.STATUS_SUCCESS)
                        break;

                    byte* entry = pBuf;
                    while (true)
                    {
                        uint nextOffset = *(uint*)entry;
                        long endOfFile = *(long*)(entry + 40);
                        uint attrs = *(uint*)(entry + 56);
                        uint nameByteLen = *(uint*)(entry + 60);
                        char* namePtr = (char*)(entry + NativeMethods.FileFullDirInfoNameOffset);
                        int charLen = (int)(nameByteLen >> 1);

                        bool isDot = (charLen == 1 && namePtr[0] == '.') ||
                                     (charLen == 2 && namePtr[0] == '.' && namePtr[1] == '.');

                        if (!isDot && charLen > 0)
                        {
                            if ((attrs & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0)
                            {
                                if ((attrs & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) == 0)
                                {
                                    string childLongDir = ConcatLongChild(longDir, namePtr, charLen);
                                    Interlocked.Increment(ref pendingDirs);
                                    dirQueue.Enqueue(childLongDir);
                                }
                            }
                            else
                            {
                                // Zero string allocation for files!
                                localFiles++;
                                if (endOfFile > 0)
                                    localBytes += endOfFile;
                            }
                        }

                        if (nextOffset == 0)
                            break;
                        entry += nextOffset;
                    }
                }
            }
        }
        finally
        {
            NativeMethods.CloseHandle(hDir);
        }
    }

    internal static unsafe string ConcatLongChild(string parentDir, char* childName, int childLen)
    {
        bool hasSep = parentDir.Length > 0 && parentDir[^1] == '\\';
        int totalLen = parentDir.Length + (hasSep ? 0 : 1) + childLen;
        IntPtr nameAddr = (IntPtr)childName;
        return string.Create(totalLen, (parentDir, hasSep, nameAddr, childLen), static (dst, st) =>
        {
            st.parentDir.AsSpan().CopyTo(dst);
            int pos = st.parentDir.Length;
            if (!st.hasSep)
                dst[pos++] = '\\';
            unsafe
            {
                new ReadOnlySpan<char>((char*)st.nameAddr, st.childLen).CopyTo(dst[pos..]);
            }
        });
    }

    private static TargetFileType ClassifyExtension(string ext)
    {
        return ext.ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".svg" or ".ico" => TargetFileType.Image,
            ".txt" or ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".csv" or ".json" or ".xml" or ".md" => TargetFileType.Document,
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => TargetFileType.Archive,
            ".exe" or ".dll" or ".sys" or ".msi" => TargetFileType.Executable,
            _ => TargetFileType.Generic
        };
    }
}
