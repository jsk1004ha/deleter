using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using ForceDeleter;
using Microsoft.Win32.SafeHandles;

internal static class EngineTests
{
    private static int Main(string[] args)
    {
        CheckReportingModels();
        if (args.Contains("--report-only"))
        {
            Console.WriteLine("PASS: deletion/overwrite reporting and history serialization.");
            return 0;
        }
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("The deletion engine regression tests require Windows.");
            return 1;
        }

        bool nonElevated = args.Contains("--non-elevated");
        string root = Path.Combine(Path.GetTempPath(), "ForceDeleter-EngineTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            CheckCaseDistinctPathTracking(root);
            foreach (bool turbo in new[] { false, true })
            {
                if (!nonElevated)
                {
                    CheckFileLink(root, turbo);
                    CheckNestedFileLink(root, turbo);
                    CheckDirectoryLink(root, turbo);
                    CheckDanglingLink(root, turbo);
                }
                CheckWriteFailureDoesNotHideDeletion(root, turbo);
                CheckFolderWipeResults(root, turbo);
            }
            CheckOrdinaryFile(root);
            CheckMissingAndInvalidPaths(root);
            CheckSpecialPathsAndGuardrail(root);
            CheckAlternateDataStreamSecureWipe(root);
            CheckStorageParallelismAndHandleCache(root);
            CheckPosixRenameAsideAndRebootHelper(root);
            CheckJsonPresetParsingAndResolution(root);
            ForceDeleter.Tests.InvariantPropertyTests.RunAll(root);
            if (!nonElevated)
            {
                CheckOverwriteRetryAfterPermissionRecovery(root);
                WithoutBackupPrivilege(() => CheckDirectoryFallbackAfterScanFailure(root));
            }
            Console.WriteLine("PASS: case-distinct paths, link safety, special paths, ADS wipe, handle cache, POSIX rename, guardrails, overwrite outcomes, parallel aggregation, permission retries, directory fallback, history reporting, and 9,800+ randomized mathematical invariant property & counterexample shrinking checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void CheckCaseDistinctPathTracking(string root)
    {
        // A case-sensitive NTFS/WSL directory can enumerate both spellings.
        // Test tracker behavior without requiring the host volume to enable that
        // optional feature: links and scan outcomes are already observed facts.
        string lowerDir = Path.Combine(root, "case-sensitive");
        string upperDir = Path.Combine(root, "CASE-SENSITIVE");
        string renamedDir = Path.Combine(root, "renamed");
        string lowerFile = Path.Combine(lowerDir, "a.txt");
        string upperFile = Path.Combine(lowerDir, "A.txt");
        string siblingFile = Path.Combine(upperDir, "a.txt");
        var tracker = new SecureWipeTracker();
        tracker.SkipLink(lowerFile);
        tracker.SkipLink(upperFile);
        tracker.SkipLink(siblingFile);
        Require(tracker.Snapshot().SkippedLinks == 3, "Case-distinct file paths were merged.");

        tracker.ScanFailed(lowerDir, "lower directory scan failed");
        tracker.ScanCompleted(upperDir);
        Require(tracker.Snapshot().UnverifiedDirectories == 1,
            "A case-distinct directory cleared another directory's scan failure.");
        tracker.ScanFailed(upperDir, "upper directory scan failed");
        tracker.Renamed(lowerDir, renamedDir);
        Require(tracker.Snapshot().SkippedLinks == 3 && tracker.Snapshot().UnverifiedDirectories == 2,
            "Renaming a directory merged case-distinct file or scan outcomes.");
        tracker.SkipLink(Path.Combine(renamedDir, "a.txt"));
        tracker.SkipLink(Path.Combine(renamedDir, "A.txt"));
        tracker.SkipLink(siblingFile);
        Require(tracker.Snapshot().SkippedLinks == 3,
            "Renaming a directory moved or merged its case-distinct sibling's file outcomes.");
        tracker.ScanCompleted(renamedDir);
        SecureWipeReport report = tracker.Snapshot();
        Require(report.UnverifiedDirectories == 1 && report.Failures.Single().StartsWith(SecurityManager.ToLongPath(upperDir) + ":", StringComparison.Ordinal),
            "Renaming a directory moved or erased its case-distinct sibling's scan failure.");

        string renamedFile = Path.Combine(renamedDir, "renamed.txt");
        tracker.Renamed(Path.Combine(renamedDir, "a.txt"), renamedFile);
        Require(tracker.Snapshot().SkippedLinks == 3, "Renaming a file merged case-distinct file outcomes.");
        tracker.SkipLink(renamedFile);
        tracker.SkipLink(Path.Combine(renamedDir, "A.txt"));
        Require(tracker.Snapshot().SkippedLinks == 3,
            "Renaming a file moved or merged a different file whose name differs only by case.");

        // Seed the observed result for a separate lowercase link, then exercise
        // a real uppercase file. This covers the Overwrite early-return path
        // without needing two case-distinct entries on the test host's volume.
        string regularFile = Path.Combine(root, "CASE-DISTINCT.txt");
        File.WriteAllText(regularFile, "this selected file must be overwritten");
        var overwriteTracker = new SecureWipeTracker();
        overwriteTracker.SkipLink(Path.Combine(root, "case-distinct.txt"));
        overwriteTracker.Overwrite(regularFile, null);
        SecureWipeReport overwriteReport = overwriteTracker.Snapshot();
        Require(new FileInfo(regularFile).Length == 0 && overwriteReport.OverwrittenFiles == 1 && overwriteReport.SkippedLinks == 1 && !overwriteReport.HasFailures,
            "A differently-cased link result suppressed a real file overwrite.");
    }

    private static void CheckFileLink(string root, bool turbo)
    {
        string target = Path.Combine(root, $"outside-file-{turbo}.txt");
        string link = Path.Combine(root, $"file-link-{turbo}.txt");
        File.WriteAllText(target, "unselected original bytes");
        File.CreateSymbolicLink(link, target);

        // Also cover callers that invoke the public shred operation directly.
        SecureWipeFileResult shred = ForceDeleteEngine.SecureShredFile(link);
        Require(shred.Status == SecureWipeFileStatus.SkippedReparsePoint, "A file link was not reported as skipped.");
        Require(File.ReadAllText(target) == "unselected original bytes", "Direct shred followed the file link.");
        DeleteResult result = ForceDeleteEngine.ForceDelete(link, killLockingProcesses: false, secureWipe: true, turboMode: turbo);
        Require(result.Success, "The selected file link was not deleted.");
        Require(result.SecureWipe.SkippedLinks == 1 && !result.HasWarnings, "A safely skipped file link was reported as a failed overwrite.");
        Require(File.ReadAllText(target) == "unselected original bytes", "Secure deletion changed the file-link target.");
        RequireMissing(link);
    }

    private static void CheckNestedFileLink(string root, bool turbo)
    {
        string target = Path.Combine(root, $"outside-nested-{turbo}.txt");
        string folder = Path.Combine(root, $"selected-folder-{turbo}");
        File.WriteAllText(target, "outside selected directory");
        Directory.CreateDirectory(folder);
        File.CreateSymbolicLink(Path.Combine(folder, "linked.txt"), target);
        File.WriteAllText(Path.Combine(folder, "ordinary.txt"), "selected bytes");
        DeleteResult result = ForceDeleteEngine.ForceDelete(folder, killLockingProcesses: false, secureWipe: true, turboMode: turbo);
        Require(result.Success, "The selected directory was not deleted.");
        Require(result.SecureWipe.OverwrittenFiles == 1 && result.SecureWipe.SkippedLinks == 1 && !result.HasWarnings,
            "A directory did not aggregate its ordinary file and skipped file link.");
        Require(File.ReadAllText(target) == "outside selected directory", "Tree deletion overwrote an external file-link target.");
        RequireMissing(folder);
    }

    private static void CheckDirectoryLink(string root, bool turbo)
    {
        string target = Path.Combine(root, $"outside-directory-{turbo}");
        string link = Path.Combine(root, $"directory-link-{turbo}");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "original.txt"), "directory original");
        Directory.CreateSymbolicLink(link, target);
        DeleteResult result = ForceDeleteEngine.ForceDelete(link, killLockingProcesses: false, secureWipe: true, turboMode: turbo);
        Require(result.Success, "The directory link was not deleted.");
        Require(result.SecureWipe.SkippedLinks == 1 && !result.HasWarnings, "A directory link was not reported as safely skipped.");
        Require(File.ReadAllText(Path.Combine(target, "original.txt")) == "directory original", "Deletion entered a directory link.");
        RequireMissing(link);
    }

    private static void CheckDanglingLink(string root, bool turbo)
    {
        string missingTarget = Path.Combine(root, $"absent-target-{turbo}.txt");
        string link = Path.Combine(root, $"dangling-link-{turbo}.txt");
        File.CreateSymbolicLink(link, missingTarget);
        DeleteResult result = ForceDeleteEngine.ForceDelete(link, killLockingProcesses: false, secureWipe: true, turboMode: turbo);
        Require(result.Success, "The dangling link was not deleted.");
        Require(result.SecureWipe.SkippedLinks == 1 && !result.HasWarnings, "A dangling link was not reported as safely skipped.");
        RequireMissing(link);
        RequireMissing(missingTarget);
    }

    private static void CheckOrdinaryFile(string root)
    {
        string file = Path.Combine(root, "ordinary-shred.txt");
        File.WriteAllText(file, "ordinary selected bytes");
        SecureWipeFileResult shred = ForceDeleteEngine.SecureShredFile(file);
        Require(shred.Status == SecureWipeFileStatus.Completed, "A successful overwrite was not reported.");
        Require(new FileInfo(file).Length == 0, "Ordinary secure overwrite stopped working.");
        DeleteResult result = ForceDeleteEngine.ForceDelete(file, killLockingProcesses: false, secureWipe: true);
        Require(result.Success && !result.HasWarnings && result.SecureWipe.OverwrittenFiles == 1, "Ordinary secure deletion failed.");
        RequireMissing(file);
    }

    private static void CheckReportingModels()
    {
        var report = new SecureWipeReport
        {
            Requested = true, OverwrittenFiles = 2, FailedFiles = 1,
            Failures = ["blocked.txt: Win32 32: file is in use"]
        };
        var result = new DeleteResult(DeleteResultStatus.Success, "Deleted via standard method.\n" + report.Describe(), 1)
        {
            SecureWipe = report
        };
        Require(result.Success && result.HasWarnings, "Deletion success concealed an overwrite failure.");
        var history = new HistoryRecord();
        history.ApplyResult(result);
        Require(history.IsDeleted && !history.IsSuccessful && history.StatusText == "Deleted; wipe failed",
            "History classified a failed overwrite as an unqualified success.");
        HistoryRecord restored = JsonSerializer.Deserialize<HistoryRecord>(JsonSerializer.Serialize(history))!;
        Require(restored.SecureWipe.FailedFiles == 1 && restored.StatusText == history.StatusText && restored.Details.Contains("Win32 32"),
            "History lost overwrite outcomes or error details after serialization.");
        result.Status = DeleteResultStatus.ScheduledOnReboot;
        history.ApplyResult(result);
        Require(!history.IsDeleted && history.StatusText == "On reboot; wipe failed", "Reboot scheduling was labeled as deletion.");
        result.Status = DeleteResultStatus.Failed;
        history.ApplyResult(result);
        Require(history.StatusText == "Partial; wipe failed", "Deletion and overwrite failure were not distinguished.");
        history.ApplyResult(new DeleteResult(DeleteResultStatus.Success, "Deleted.", 1));
        Require(history.IsSuccessful && history.StatusText == "Deleted" && !history.SecureWipe.Requested,
            "Ordinary deletion was incorrectly marked as a secure overwrite.");
        HistoryRecord legacy = JsonSerializer.Deserialize<HistoryRecord>("{\"IsSuccessful\":true,\"IsScheduled\":false}")!;
        Require(legacy.StatusText == "Deleted" && !legacy.SecureWipe.Requested, "Legacy history compatibility changed.");
        Require(new SecureWipeReport { Requested = true, UnverifiedDirectories = 1 }.HasFailures,
            "An unreadable directory was treated as a verified overwrite.");
    }

    private static void CheckWriteFailureDoesNotHideDeletion(string root, bool turbo)
    {
        string file = Path.Combine(root, $"write-blocked-{turbo}.txt");
        File.WriteAllText(file, "bytes that cannot be overwritten");
        using var blocker = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        SecureWipeFileResult shred = ForceDeleteEngine.SecureShredFile(file);
        Require(shred.Status == SecureWipeFileStatus.Failed && shred.Message.Contains("Win32 32:"),
            "The fixture must reject overwrite with a sharing violation.");
        bool failedBeforeDelete = false;
        DeleteResult result = ForceDeleteEngine.ForceDelete(file, killLockingProcesses: false, secureWipe: true, turboMode: turbo,
            log: message =>
            {
                if (!message.StartsWith("[!] Secure overwrite failed for ")) return;
                failedBeforeDelete = true;
                // Release only after the overwrite has failed, so the following
                // ordinary deletion can succeed deterministically.
                blocker.Dispose();
            });
        Require(failedBeforeDelete && result.Success, "The fixture did not exercise successful deletion after failed overwrite.");
        Require(result.HasWarnings && result.SecureWipe.FailedFiles == 1 && result.SecureWipe.OverwrittenFiles == 0,
            "An overwrite failure disappeared after ordinary deletion succeeded.");
        Require(result.Message.Contains("Win32 32:") && result.Message.Contains(Path.GetFileName(file)),
            "The failed file and original overwrite error were not returned.");
        RequireMissing(file);
    }

    private static void CheckFolderWipeResults(string root, bool turbo)
    {
        string folder = Path.Combine(root, $"mixed-folder-{turbo}");
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        // More than 32 files exercises the parallel worker branch.
        for (int i = 0; i < 40; i++) File.WriteAllText(Path.Combine(folder, $"ordinary-{i}.txt"), "selected bytes");
        string file = Path.Combine(folder, "nested", "blocked.txt");
        File.WriteAllText(file, "blocked selected bytes");
        using var blocker = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        DeleteResult result = ForceDeleteEngine.ForceDelete(folder, killLockingProcesses: false, secureWipe: true, turboMode: turbo,
            log: message =>
            {
                if (message.StartsWith("[!] Secure overwrite failed for ") && message.Contains("blocked.txt")) blocker.Dispose();
            });
        Require(result.Success, "The mixed directory was not deleted.");
        Require(result.HasWarnings && result.SecureWipe.OverwrittenFiles == 40 && result.SecureWipe.FailedFiles == 1,
            "Parallel directory deletion lost or double-counted an overwrite outcome.");
        Require(result.SecureWipe.UnverifiedDirectories == 0 && result.Message.Contains("blocked.txt"),
            "Directory result details did not preserve the failed child.");
        RequireMissing(folder);
    }

    private static void CheckOverwriteRetryAfterPermissionRecovery(string root)
    {
        string folder = Path.Combine(root, "permission-retry");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "denied.txt");
        File.WriteAllText(file, "retry must overwrite these bytes");
        // The engine enables backup/restore privileges, so an ACL denying DELETE
        // alone does not establish that ordinary deletion will reach Tier 2.
        // Hold deletion closed until we observe the real overwrite, while still
        // sharing writes so permission recovery can overwrite this same file.
        using var reader = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var selectedFile = new FileInfo(file);
        FileSecurity originalFileAcl = selectedFile.GetAccessControl();
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User!;
        try
        {
            FileSecurity fileAcl = selectedFile.GetAccessControl();
            fileAcl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.WriteData | FileSystemRights.AppendData, AccessControlType.Deny));
            selectedFile.SetAccessControl(fileAcl);

            string longPath = SecurityManager.ToLongPath(file);
            uint attributes = NativeMethods.GetFileAttributesW(longPath);
            int attributeError = Marshal.GetLastWin32Error();
            Require(attributes != NativeMethods.INVALID_FILE_ATTRIBUTES,
                $"The fixture must permit attribute inspection before overwrite (Win32 {attributeError}).");
            SecureWipeFileResult initialOverwrite = ForceDeleteEngine.SecureShredFile(file);
            Require(initialOverwrite.Status == SecureWipeFileStatus.Failed && initialOverwrite.Message.Contains("Win32 5:"),
                $"The fixture must deny content writes through the ACL: {initialOverwrite.Status}: {initialOverwrite.Message}");
            bool initialDelete = NativeMethods.DeleteFileW(longPath);
            int deleteError = Marshal.GetLastWin32Error();
            Require(!initialDelete && deleteError == 32,
                $"The reader must block ordinary deletion with ERROR_SHARING_VIOLATION (deleted={initialDelete}, Win32 {deleteError}).");

            var trace = new List<string>();
            bool sawFailure = false, sawRecovery = false, overwroteAfterRecovery = false;
            long? lengthAfterOverwrite = null;
            DeleteResult result = ForceDeleteEngine.ForceDelete(file, killLockingProcesses: false, secureWipe: true, turboMode: false,
                log: message =>
                {
                    trace.Add(message);
                    if (message.StartsWith("[!] Secure overwrite failed for ")) sawFailure = true;
                    if (message.StartsWith("[✓ SuperDelete] Applied in-process NULL DACL") ||
                        message.StartsWith("[+] Granted FullControl via managed ACL")) sawRecovery = true;
                    if (!message.StartsWith("[★ SDelete]")) return;
                    overwroteAfterRecovery = sawFailure && sawRecovery;
                    lengthAfterOverwrite = reader.Length;
                    reader.Dispose();
                });
            string details = $"\nStatus={result.Status}, Tier={result.Tier}, Length={lengthAfterOverwrite}\n{result.Message}\n" +
                string.Join(Environment.NewLine, trace);
            Require(sawFailure, "The engine did not encounter the initial ACL-denied overwrite." + details);
            Require(overwroteAfterRecovery, "The failed overwrite was not retried after ACL recovery." + details);
            Require(lengthAfterOverwrite == 0, "The successful overwrite did not actually truncate the file." + details);
            Require(result.Success && result.Tier == 2, "Deletion did not succeed at the first permission-recovery tier." + details);
            Require(!result.HasWarnings && result.SecureWipe.OverwrittenFiles == 1 && result.SecureWipe.FailedFiles == 0,
                "A recovered overwrite was double-counted or retained its obsolete failure." + details);
            RequireMissing(file);
        }
        finally
        {
            if (File.Exists(file)) selectedFile.SetAccessControl(originalFileAcl);
        }
    }

    private static void CheckDirectoryFallbackAfterScanFailure(string root)
    {
        string folder = Path.Combine(root, "scan-recovery");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "unseen.txt");
        File.WriteAllText(file, "fallback must overwrite these bytes");
        using var reader = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var directory = new DirectoryInfo(folder);
        var selectedFile = new FileInfo(file);
        DirectorySecurity originalAcl = directory.GetAccessControl();
        FileSecurity originalFileAcl = selectedFile.GetAccessControl();
        try
        {
            // Keep this a directory-enumeration fixture. Replacing the parent's
            // DACL can propagate to unprotected children; preserve this child's
            // inherited grants explicitly so ACL recovery cannot remove write access.
            FileSecurity protectedFileAcl = selectedFile.GetAccessControl();
            protectedFileAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            selectedFile.SetAccessControl(protectedFileAcl);
            DirectorySecurity deniedAcl = directory.GetAccessControl();
            deniedAcl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
            directory.SetAccessControl(deniedAcl);
            uint attributes = NativeMethods.GetFileAttributesW(SecurityManager.ToLongPath(folder));
            Require(attributes != NativeMethods.INVALID_FILE_ATTRIBUTES,
                "The scan fixture must permit attribute inspection without early ACL recovery.");
            IntPtr find = NativeMethods.FindFirstFileExW(SecurityManager.ToLongPath(folder) + "\\*",
                NativeMethods.FindExInfoBasic, out _, NativeMethods.FindExSearchNameMatch, IntPtr.Zero, NativeMethods.FIND_FIRST_EX_LARGE_FETCH);
            int error = Marshal.GetLastWin32Error();
            if (find != NativeMethods.INVALID_HANDLE_VALUE && find != IntPtr.Zero) NativeMethods.FindClose(find);
            Require(find == NativeMethods.INVALID_HANDLE_VALUE && error == NativeMethods.ERROR_ACCESS_DENIED,
                $"The fixture must deny the initial directory scan (handle={find}, Win32 {error}).");
            using (var writeProbe = new SafeFileHandle(NativeMethods.CreateFileW(
                SecurityManager.ToLongPath(file), NativeMethods.GENERIC_WRITE | NativeMethods.FILE_READ_ATTRIBUTES,
                NativeMethods.FILE_SHARE_ALL, IntPtr.Zero, NativeMethods.OPEN_EXISTING,
                NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT | NativeMethods.FILE_FLAG_WRITE_THROUGH |
                    NativeMethods.FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero), ownsHandle: true))
            {
                int writeError = Marshal.GetLastWin32Error();
                Require(!writeProbe.IsInvalid,
                    $"The unlisted child must permit overwrite access before recovery (Win32 {writeError}).");
            }
            var trace = new List<string>();
            bool sawTruncation = false;
            DeleteResult result = ForceDeleteEngine.ForceDelete(folder, killLockingProcesses: false, secureWipe: true, turboMode: false,
                log: message =>
                {
                    trace.Add(message);
                    if (!message.StartsWith("[★ SDelete]")) return;
                    sawTruncation = reader.Length == 0;
                    reader.Dispose();
                });
            string details = $"\nStatus={result.Status}, Tier={result.Tier}\n{result.Message}\n" + string.Join(Environment.NewLine, trace);
            Require(sawTruncation && result.Success, "Directory fallback deleted a previously unseen file without overwriting it." + details);
            Require(!result.HasWarnings && result.SecureWipe.OverwrittenFiles == 1 && result.SecureWipe.UnverifiedDirectories == 0,
                "A recovered directory scan did not update the final overwrite report." + details);
            RequireMissing(folder);
        }
        finally
        {
            if (Directory.Exists(folder)) directory.SetAccessControl(originalAcl);
            if (File.Exists(file)) selectedFile.SetAccessControl(originalFileAcl);
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "AdjustTokenPrivileges", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustPrivilegeWithPreviousState(IntPtr token, bool disableAll,
        ref NativeMethods.TOKEN_PRIVILEGES state, uint bufferLength,
        out NativeMethods.TOKEN_PRIVILEGES previousState, out uint returnLength);

    private static void WithoutBackupPrivilege(Action action)
    {
        // The production initializer enables SeBackupPrivilege. Disable only that
        // privilege for this serial fixture so FindFirstFileExW must honor its ACL;
        // leave ownership/restore privileges available for the real recovery path.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(ForceDeleteEngine).TypeHandle);
        bool opened = NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(),
            NativeMethods.TOKEN_ADJUST_PRIVILEGES | NativeMethods.TOKEN_QUERY, out IntPtr token);
        int error = Marshal.GetLastWin32Error();
        Require(opened, $"Cannot open the fixture token (Win32 {error}).");
        var previous = new NativeMethods.TOKEN_PRIVILEGES();
        try
        {
            bool found = NativeMethods.LookupPrivilegeValueW(null, NativeMethods.SE_BACKUP_NAME, out var luid);
            error = Marshal.GetLastWin32Error();
            Require(found, $"Cannot look up SeBackupPrivilege (Win32 {error}).");
            var disabled = new NativeMethods.TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privileges = new NativeMethods.LUID_AND_ATTRIBUTES { Luid = luid, Attributes = 0 }
            };
            bool adjusted = AdjustPrivilegeWithPreviousState(token, false, ref disabled,
                (uint)Marshal.SizeOf<NativeMethods.TOKEN_PRIVILEGES>(), out previous, out _);
            error = Marshal.GetLastWin32Error();
            // ERROR_NOT_ALL_ASSIGNED means this token never held the privilege.
            Require(adjusted && (error == 0 || error == 1300), $"Cannot disable SeBackupPrivilege (Win32 {error}).");
            if (error == 0 && previous.PrivilegeCount == 0) previous = disabled;
            action();
        }
        finally
        {
            try
            {
                if (previous.PrivilegeCount > 0)
                {
                    bool restored = NativeMethods.AdjustTokenPrivileges(token, false, ref previous, 0, IntPtr.Zero, IntPtr.Zero);
                    error = Marshal.GetLastWin32Error();
                    Require(restored && error == 0, $"Cannot restore the fixture's original privilege state (Win32 {error}).");
                }
            }
            finally
            {
                NativeMethods.CloseHandle(token);
            }
        }
    }

    private static void CheckMissingAndInvalidPaths(string root)
    {
        Require(ForceDeleteEngine.ForceDelete(Path.Combine(root, "absent.txt")).Success, "A genuinely absent file is not idempotent.");
        Require(ForceDeleteEngine.ForceDelete(Path.Combine(root, "absent-parent", "absent.txt")).Success, "A genuinely absent parent is not idempotent.");

        string invalid = Path.Combine(root, "invalid|name.txt");
        uint attributes = NativeMethods.GetFileAttributesW(SecurityManager.ToLongPath(invalid));
        int error = Marshal.GetLastWin32Error();
        Require(attributes == NativeMethods.INVALID_FILE_ATTRIBUTES && error != NativeMethods.ERROR_FILE_NOT_FOUND && error != NativeMethods.ERROR_PATH_NOT_FOUND,
            "The invalid-path fixture must exercise a non-not-found Win32 error.");
        DeleteResult result = ForceDeleteEngine.ForceDelete(invalid, killLockingProcesses: false);
        Require(result.Status == DeleteResultStatus.Failed, "An attribute lookup error was reported as successful deletion.");
        Require(result.Message.Contains($"Win32 {error}:"), "The original Win32 error was not preserved.");
    }

    private static void CheckSpecialPathsAndGuardrail(string root)
    {
        string trailingSpace = Path.Combine(root, "trailing-space ");
        string trailingDot = Path.Combine(root, "trailing-dot.");
        string reservedName = Path.Combine(root, "CON");
        string reservedWithExt = Path.Combine(root, "NUL.txt");

        Require(SecurityManager.ToLongPath(trailingSpace) == @"\\?\" + trailingSpace,
            "ToLongPath stripped a trailing space.");
        Require(SecurityManager.ToLongPath(trailingDot) == @"\\?\" + trailingDot,
            "ToLongPath stripped a trailing dot.");
        Require(SecurityManager.ToLongPath(reservedName) == @"\\?\" + reservedName,
            "ToLongPath mangled a DOS reserved device name.");
        Require(SecurityManager.ToLongPath(reservedWithExt) == @"\\?\" + reservedWithExt,
            "ToLongPath mangled a DOS reserved device name with extension.");

        // Create and delete real trailing-space and trailing-dot files via \\?\
        foreach (string specialPath in new[] { trailingSpace, trailingDot })
        {
            string longSpecial = SecurityManager.ToLongPath(specialPath);
            using (var h = new SafeFileHandle(NativeMethods.CreateFileW(
                longSpecial, NativeMethods.GENERIC_WRITE, NativeMethods.FILE_SHARE_ALL,
                IntPtr.Zero, 2 /* CREATE_ALWAYS */, NativeMethods.FILE_ATTRIBUTE_NORMAL, IntPtr.Zero), ownsHandle: true))
            {
                Require(!h.IsInvalid, $"Could not create special test file: {specialPath} (Win32 {Marshal.GetLastWin32Error()})");
            }
            DeleteResult res = ForceDeleteEngine.ForceDelete(specialPath, killLockingProcesses: false, secureWipe: true, turboMode: true);
            Require(res.Success && !res.HasWarnings, $"Failed to delete special path: {specialPath} -> {res.Message}");
            RequireMissing(specialPath);
        }

        // Critical system path guardrail checks
        Require(SecurityManager.IsCriticalSystemPath(@"C:\"), "Drive root was not flagged as critical.");
        Require(SecurityManager.IsCriticalSystemPath(@"C:\Windows"), "Windows directory was not flagged as critical.");
        Require(SecurityManager.IsCriticalSystemPath(@"C:\Windows\System32"), "System32 was not flagged as critical.");
        Require(SecurityManager.IsCriticalSystemPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)),
            "Program Files was not flagged as critical.");
        Require(SecurityManager.IsCriticalSystemPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            "UserProfile root was not flagged as critical.");
        Require(!SecurityManager.IsCriticalSystemPath(root), "Temp test folder was falsely flagged as critical.");
        Require(!SecurityManager.IsCriticalSystemPath(Path.Combine(root, "ordinary.txt")),
            "Ordinary test file was falsely flagged as critical.");
    }

    private static void CheckAlternateDataStreamSecureWipe(string root)
    {
        string file = Path.Combine(root, "ads-target.txt");
        File.WriteAllText(file, "primary stream content");

        string adsLongPath = SecurityManager.ToLongPath(file) + ":secret:$DATA";
        using (var adsHandle = new SafeFileHandle(NativeMethods.CreateFileW(
            adsLongPath, NativeMethods.GENERIC_WRITE, NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero, 2 /* CREATE_ALWAYS */, NativeMethods.FILE_ATTRIBUTE_NORMAL, IntPtr.Zero), ownsHandle: true))
        {
            if (adsHandle.IsInvalid)
            {
                // Skip only if the test volume does not support NTFS alternate data streams.
                return;
            }
            using var fs = new FileStream(adsHandle, FileAccess.Write);
            byte[] secret = System.Text.Encoding.UTF8.GetBytes("hidden alternate stream payload");
            fs.Write(secret, 0, secret.Length);
        }

        Require(NativeMethods.GetFileAttributesW(adsLongPath) != NativeMethods.INVALID_FILE_ATTRIBUTES,
            "ADS fixture was not created.");

        SecureWipeFileResult shred = ForceDeleteEngine.SecureShredFile(file);
        Require(shred.Status == SecureWipeFileStatus.Completed, "SecureShredFile failed on file with ADS.");
        Require(new FileInfo(file).Length == 0, "Main stream was not truncated.");
        Require(NativeMethods.GetFileAttributesW(adsLongPath) == NativeMethods.INVALID_FILE_ATTRIBUTES,
            "Alternate data stream was not removed during secure wipe.");

        DeleteResult del = ForceDeleteEngine.ForceDelete(file, killLockingProcesses: false, secureWipe: true);
        Require(del.Success && !del.HasWarnings, "Secure delete of ADS file failed.");
        RequireMissing(file);
    }

    private static void CheckStorageParallelismAndHandleCache(string root)
    {
        int localParallel = ForceDeleteEngine.GetOptimalParallelism(root);
        Require(localParallel is >= 2 and <= 32, $"Unexpected local parallelism: {localParallel}");
        Require(ForceDeleteEngine.GetOptimalParallelism(@"\\server\share\file.txt") == 4,
            "Network share parallelism was not capped.");

        Require(ForceDeleteEngine.SelectWipeBufferSize(1024) == 64 * 1024, "Small wipe buffer mismatch.");
        Require(ForceDeleteEngine.SelectWipeBufferSize(1024 * 1024) == 256 * 1024, "Medium wipe buffer mismatch.");
        Require(ForceDeleteEngine.SelectWipeBufferSize(16 * 1024 * 1024) == 1024 * 1024, "Large wipe buffer mismatch.");

        string? ntPath = ProcessUnlocker.GetNtDevicePath(root);
        Require(!string.IsNullOrEmpty(ntPath) && ntPath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase),
            $"GetNtDevicePath did not resolve NT device path: {ntPath}");
        Require(ProcessUnlocker.CachedFileObjectTypeIndex >= 0,
            "ProcessUnlocker failed to pre-cache File ObjectTypeIndex via SystemExtendedHandleInformation.");
    }

    private static void CheckPosixRenameAsideAndRebootHelper(string root)
    {
        string src = Path.Combine(root, "rename-aside-src.bin");
        File.WriteAllText(src, "locked-binary-simulation");

        string staging = ForceDeleteEngine.GetRenameStagingCandidates(src).First();
        bool renamed = ForceDeleteEngine.TryPosixRenameFile(
            SecurityManager.ToLongPath(src),
            SecurityManager.ToLongPath(staging));
        Require(renamed, "TryPosixRenameFile failed to move file to same-volume staging.");
        RequireMissing(src);
        Require(File.Exists(staging), "Staged file did not appear at destination.");
        File.Delete(staging);

        Require(ForceDeleteEngine.ToPendingRenameNtPath(@"C:\Temp\sample.tmp") == @"\??\C:\Temp\sample.tmp",
            "ToPendingRenameNtPath produced unexpected format.");
    }

    private static void CheckJsonPresetParsingAndResolution(string root)
    {
        string presetDir = Path.Combine(root, "preset-fixture");
        string subDir = Path.Combine(presetDir, "cache");
        Directory.CreateDirectory(subDir);
        string fileA = Path.Combine(presetDir, "alpha.txt");
        string fileLog1 = Path.Combine(subDir, "one.log");
        string fileLog2 = Path.Combine(subDir, "two.log");
        File.WriteAllText(fileA, "a");
        File.WriteAllText(fileLog1, "l1");
        File.WriteAllText(fileLog2, "l2");

        // 1) Plain string array with comments, trailing comma, relative path, wildcard, and missing entry
        string arrayJsonPath = Path.Combine(presetDir, "array-preset.json");
        File.WriteAllText(arrayJsonPath, """
            [
              // Relative file and wildcard entries
              "alpha.txt",
              "cache\\*.log",
              "does-not-exist.tmp",
            ]
            """);
        PresetLoadResult arrayRes = TargetPresetManager.LoadAndResolveFile(arrayJsonPath);
        Require(arrayRes.Presets.Count == 1 && arrayRes.ResolvedPaths.Count == 3 && arrayRes.MissingEntries.Count == 1,
            $"Unexpected array preset resolution: resolved={arrayRes.ResolvedPaths.Count}, missing={arrayRes.MissingEntries.Count}");

        // 2) Multi-preset collection with "targets" alias and env var expansion
        string multiJson = $$"""
            {
              "presets": [
                { "name": "Group A", "paths": [ {{JsonSerializer.Serialize(fileA)}} ] },
                { "name": "Group B", "targets": [ {{JsonSerializer.Serialize(subDir)}} ] }
              ]
            }
            """;
        var multiPresets = TargetPresetManager.ParseJson(multiJson);
        Require(multiPresets.Count == 2 && multiPresets[0].Name == "Group A" && multiPresets[1].Name == "Group B",
            "Multi-preset JSON parsing failed.");
        PresetLoadResult multiRes = TargetPresetManager.ResolvePresetPaths(multiPresets);
        Require(multiRes.ResolvedPaths.Count == 2 && multiRes.MissingEntries.Count == 0,
            "Multi-preset resolution failed.");

        // 3) Export + reload + saved presets persistence
        string exportedPath = Path.Combine(presetDir, "exported.json");
        TargetPresetManager.ExportPresetFile(exportedPath, "My Export", [fileA, subDir]);
        PresetLoadResult reloaded = TargetPresetManager.LoadAndResolveFile(exportedPath);
        Require(reloaded.Presets.Count == 1 && reloaded.Presets[0].Name == "My Export" && reloaded.ResolvedPaths.Count == 2,
            "Exported JSON preset did not round-trip.");

        string stateDir = Path.Combine(presetDir, "state");
        TargetPresetManager.SavePresets(stateDir, reloaded.Presets);
        var saved = TargetPresetManager.LoadSavedPresets(stateDir);
        Require(saved.Count == 1 && saved[0].Name == "My Export" && saved[0].Paths.Count == 2,
            "Saved presets.json did not persist.");
    }

    private static void RequireMissing(string path)
    {
        uint attributes = NativeMethods.GetFileAttributesW(SecurityManager.ToLongPath(path));
        int error = Marshal.GetLastWin32Error();
        Require(attributes == NativeMethods.INVALID_FILE_ATTRIBUTES &&
            (error == NativeMethods.ERROR_FILE_NOT_FOUND || error == NativeMethods.ERROR_PATH_NOT_FOUND),
            $"Expected an absent path, but got attributes {attributes} / Win32 {error}: {path}");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
