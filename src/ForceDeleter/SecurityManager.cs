using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ForceDeleter;

/// <summary>
/// 인프로세스(In-Process) 보안 및 ACL 우회 모듈.
/// 기존 takeown.exe / icacls.exe 외부 프로세스(Process.Start) 호출을 완전히 제거하고,
/// Win32 advapi32.dll (SetNamedSecurityInfoW) 및 Native NULL DACL 주입으로 마이크로초 단위로 권한을 획득합니다.
/// </summary>
public static class SecurityManager
{
    private static readonly byte[] AdminSidBytes;
    private static readonly HashSet<string> DosReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> CriticalSystemPaths = BuildCriticalSystemPaths();

    static SecurityManager()
    {
        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        AdminSidBytes = new byte[adminSid.BinaryLength];
        adminSid.GetBinaryForm(AdminSidBytes, 0);
    }

    private static HashSet<string> BuildCriticalSystemPaths()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void AddNormalized(HashSet<string> target, string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;

            try
            {
                string full = Path.GetFullPath(raw).TrimEnd('\\', '/');
                if (!string.IsNullOrEmpty(full))
                    target.Add(full);
            }
            catch
            {
                // Ignored
            }
        }

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(winDir))
            winDir = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";

        string sysDrive = Path.GetPathRoot(winDir) ?? @"C:\";
        AddNormalized(set, winDir);
        AddNormalized(set, Path.Combine(winDir, "System32"));
        AddNormalized(set, Path.Combine(winDir, "SysWOW64"));
        AddNormalized(set, Path.Combine(winDir, "WinSxS"));
        AddNormalized(set, Path.Combine(winDir, "Boot"));
        AddNormalized(set, Path.Combine(winDir, "Fonts"));
        AddNormalized(set, Path.Combine(winDir, "SystemApps"));

        AddNormalized(set, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddNormalized(set, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        AddNormalized(set, Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        AddNormalized(set, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        AddNormalized(set, Path.Combine(sysDrive, "Users"));
        AddNormalized(set, Path.Combine(sysDrive, "Boot"));
        AddNormalized(set, Path.Combine(sysDrive, "Recovery"));
        AddNormalized(set, Path.Combine(sysDrive, "EFI"));
        AddNormalized(set, Path.Combine(sysDrive, "System Volume Information"));
        AddNormalized(set, Path.Combine(sysDrive, "$Recycle.Bin"));

        return set;
    }

    /// <summary>
    /// 경로 세그먼트 중 끝 공백/마침표 또는 DOS 예약어(CON, NUL, AUX 등)가 포함되어
    /// Path.GetFullPath 정규화를 우회해야 하는지 판별합니다.
    /// </summary>
    public static bool NeedsLiteralExtendedPrefix(string path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        ReadOnlySpan<char> span = path.AsSpan();
        if (span.StartsWith(@"\\?\".AsSpan(), StringComparison.Ordinal) ||
            span.StartsWith(@"\\.\".AsSpan(), StringComparison.Ordinal))
        {
            return true;
        }

        int index = 0;
        while (index < span.Length)
        {
            int sep = span[index..].IndexOfAny('\\', '/');
            ReadOnlySpan<char> segment = sep < 0 ? span[index..] : span.Slice(index, sep);
            index = sep < 0 ? span.Length : index + sep + 1;

            if (segment.IsEmpty || segment.SequenceEqual(".") || segment.SequenceEqual(".."))
                continue;

            // 드라이브 문자("C:") 제외
            if (segment.Length == 2 && segment[1] == ':')
                continue;

            char last = segment[^1];
            if (last == ' ' || last == '.')
                return true;

            int dotIdx = segment.IndexOf('.');
            ReadOnlySpan<char> baseName = dotIdx >= 0 ? segment[..dotIdx] : segment;
            if (baseName.Length is >= 3 and <= 4 && DosReservedDeviceNames.Contains(baseName.ToString()))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 일반 경로는 Path.GetFullPath로 정규화하되, 끝 공백/마침표 또는 DOS 예약어(CON, NUL 등)가 포함된 경로는
    /// 정규화 과정에서 파일명이 잘려나가지 않도록 원형을 보존해 절대 경로를 구성합니다.
    /// </summary>
    public static string ResolveTargetPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;

        if (!NeedsLiteralExtendedPrefix(path))
            return Path.GetFullPath(path);

        string slashed = path.Replace('/', '\\');

        // 이미 드라이브 루트(C:\...) 또는 UNC(\\server\share...)인 경우 Path.GetFullPath를 우회하여 원형 유지
        if ((slashed.Length >= 3 && char.IsLetter(slashed[0]) && slashed[1] == ':' && slashed[2] == '\\') ||
            slashed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return slashed;
        }

        // 상대 경로인 경우 현재 디렉터리와 결합
        string baseDir = Environment.CurrentDirectory.TrimEnd('\\');
        return string.Concat(baseDir, "\\", slashed.TrimStart('\\'));
    }

    /// <summary>
    /// 드라이브 루트(C:\ 등) 또는 핵심 Windows 시스템 디렉터리 자체를 삭제하려는 치명적 실수를 탐지합니다.
    /// 일반 하위 작업 폴더나 임시 폴더는 차단하지 않습니다.
    /// </summary>
    public static bool IsCriticalSystemPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            string normalized = ResolveTargetPath(path);
            if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                normalized = @"\\" + normalized[8..];
            else if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal))
                normalized = normalized[4..];

            normalized = normalized.Replace('/', '\\').TrimEnd('\\');
            if (string.IsNullOrEmpty(normalized))
                return false;

            // 드라이브 루트 (예: C:\, D:\)
            if (normalized.Length == 2 && char.IsLetter(normalized[0]) && normalized[1] == ':')
                return true;

            return CriticalSystemPaths.Contains(normalized);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// MAX_PATH(260자) 제한 및 특수 경로(끝 공백/마침표, CON, NUL 등) 우회를 위해 \\?\ 접두사를 부여합니다.
    /// </summary>
    public static string ToLongPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;

        string fullPath = ResolveTargetPath(path);
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            return fullPath;

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + fullPath.Substring(2);
        }

        return @"\\?\" + fullPath;
    }

    /// <summary>
    /// ToLongPath의 이전 호환성 별칭입니다.
    /// </summary>
    public static string NormalizePath(string path) => ToLongPath(path);

    /// <summary>
    /// ReadOnly, Hidden, System 속성을 즉시 제거하여 일반 파일 속성(FILE_ATTRIBUTE_NORMAL)으로 정규화합니다.
    /// </summary>
    public static bool ClearAttributes(string path)
    {
        try
        {
            string longPath = ToLongPath(path);
            uint currentAttrs = NativeMethods.GetFileAttributesW(longPath);

            if (currentAttrs != NativeMethods.INVALID_FILE_ATTRIBUTES)
            {
                return NativeMethods.SetFileAttributesW(longPath, NativeMethods.FILE_ATTRIBUTE_NORMAL);
            }
        }
        catch
        {
            // 속성 조회 실패 시 무시
        }

        return false;
    }

    /// <summary>
    /// ClearAttributes의 이전 호환성 별칭입니다.
    /// </summary>
    public static bool StripAttributes(string path, Action<string>? log = null)
    {
        bool result = ClearAttributes(path);
        if (result && log != null)
        {
            log($"[+] Reset file attributes to NORMAL: {Path.GetFileName(path)}");
        }
        return result;
    }

    /// <summary>
    /// 외부 프로세스(takeown.exe / icacls.exe)를 띄우지 않고,
    /// 인프로세스 Win32 SetNamedSecurityInfoW 호출로 소유자(Administrators) 변경 및 NULL DACL(모든 권한 허용)을 즉시 적용합니다.
    /// </summary>
    public static bool TakeOwnershipAndGrantFullControl(string path, Action<string>? log = null)
    {
        string longPath = ToLongPath(path);
        ClearAttributes(longPath);

        try
        {
            GCHandle pinnedSid = GCHandle.Alloc(AdminSidBytes, GCHandleType.Pinned);
            try
            {
                IntPtr pAdminSid = pinnedSid.AddrOfPinnedObject();

                // 1) 소유자(Owner)를 Builtin Administrators로 즉시 변경 (SeTakeOwnershipPrivilege / SeRestorePrivilege 활용)
                uint ownerResult = NativeMethods.SetNamedSecurityInfoW(
                    longPath,
                    NativeMethods.SE_FILE_OBJECT,
                    NativeMethods.OWNER_SECURITY_INFORMATION,
                    pAdminSid,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero);

                if (ownerResult == 0)
                {
                    log?.Invoke($"[+] Set ownership to Administrators for {Path.GetFileName(path)}");
                }

                // 2) NULL DACL 주입 (pDacl = IntPtr.Zero): 모든 거부(DENY) ACE를 무력화하고 전면 접근 허용
                uint daclResult = NativeMethods.SetNamedSecurityInfoW(
                    longPath,
                    NativeMethods.SE_FILE_OBJECT,
                    NativeMethods.DACL_SECURITY_INFORMATION | NativeMethods.PROTECTED_DACL_SECURITY_INFORMATION,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero);

                if (daclResult == 0)
                {
                    log?.Invoke($"[✓ SuperDelete] Applied in-process NULL DACL for {Path.GetFileName(path)}");
                    return true;
                }
            }
            finally
            {
                pinnedSid.Free();
            }

            // 3) NULL DACL이 특정 파일시스템 정책에 의해 거부될 경우 관리형 .NET ACL로 Administrators / Everyone FullControl 부여
            GrantManagedFullControl(path);
            log?.Invoke($"[+] Granted FullControl via managed ACL for {Path.GetFileName(path)}");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[!] TakeOwnershipAndGrantFullControl error: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 이전 호환성을 위한 TakeOwnershipAndGrantPermissions 메서드입니다.
    /// </summary>
    public static bool TakeOwnershipAndGrantPermissions(string path, Action<string>? log = null)
    {
        return TakeOwnershipAndGrantFullControl(path, log);
    }

    /// <summary>
    /// 이전 호환성을 위한 BypassAclSuperDelete 메서드입니다.
    /// </summary>
    public static bool BypassAclSuperDelete(string path, Action<string>? log = null)
    {
        return TakeOwnershipAndGrantFullControl(path, log);
    }

    private static void GrantManagedFullControl(string path)
    {
        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

        if (Directory.Exists(path))
        {
            var dirInfo = new DirectoryInfo(path);
            var security = new DirectorySecurity();
            security.SetOwner(adminSid);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                worldSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dirInfo.SetAccessControl(security);
        }
        else if (File.Exists(path))
        {
            var fileInfo = new FileInfo(path);
            var security = new FileSecurity();
            security.SetOwner(adminSid);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                worldSid,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            fileInfo.SetAccessControl(security);
        }
    }
}
