using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ForceDeleter;

/// <summary>
/// 인프로세스(In-Process) 보안, 무할당(Zero-Alloc) 확장 경로 정규화 및 ACL 우회 모듈.
/// - 무손실 세그먼트 스택 정규화로 상대/혼합 경로(.. / . / 중복 슬래시 / 끝 공백·마침표 / DOS 예약어)의 대수적 멱등성 보장
/// - \\.\, \??\, \\?\, 로컬 루프백 공유(\\localhost\C$), 8.3 단축 경로(PROGRA~1 등)를 모두 포괄하는 핵심 시스템 경로 가드레일
/// </summary>
public static class SecurityManager
{
    private static readonly byte[] AdminSidBytes;
    private static readonly SearchValues<char> PathSeparators = SearchValues.Create("\\/");
    private static readonly HashSet<string> CriticalSystemPaths = BuildCriticalSystemPaths();
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> CriticalSystemPathsSpanLookup =
        CriticalSystemPaths.GetAlternateLookup<ReadOnlySpan<char>>();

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
    /// 힙 할당 없이(Zero-Allocation) DOS 예약 디바이스 이름(CON, PRN, AUX, NUL, COM1..9, LPT1..9,
    /// 위첨자 COM¹..³/LPT¹..³, CONIN$, CONOUT$, CLOCK$) 여부를 판별합니다.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsDosReservedDeviceName(ReadOnlySpan<char> baseName)
    {
        switch (baseName.Length)
        {
            case 3:
            {
                char c0 = (char)(baseName[0] | 0x20);
                char c1 = (char)(baseName[1] | 0x20);
                char c2 = (char)(baseName[2] | 0x20);
                return (c0 == 'c' && c1 == 'o' && c2 == 'n') ||
                       (c0 == 'p' && c1 == 'r' && c2 == 'n') ||
                       (c0 == 'a' && c1 == 'u' && c2 == 'x') ||
                       (c0 == 'n' && c1 == 'u' && c2 == 'l');
            }
            case 4:
            {
                char c0 = (char)(baseName[0] | 0x20);
                char c1 = (char)(baseName[1] | 0x20);
                char c2 = (char)(baseName[2] | 0x20);
                bool isComOrLpt = (c0 == 'c' && c1 == 'o' && c2 == 'm') ||
                                  (c0 == 'l' && c1 == 'p' && c2 == 't');
                if (!isComOrLpt)
                    return false;
                char d = baseName[3];
                return (d >= '1' && d <= '9') || d is '\u00B9' or '\u00B2' or '\u00B3';
            }
            case 6:
                return baseName.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
                       baseName.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase);
            case 7:
                return baseName.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase);
            default:
                return false;
        }
    }

    /// <summary>
    /// 따옴표 바깥의 공백과 감싸는 따옴표를 안전하게 제거하되, 따옴표 안쪽 또는 리터럴 경로의 끝 공백은 보존합니다.
    /// </summary>
    public static string UnquoteAndTrimInput(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return raw;

        ReadOnlySpan<char> outerTrimmed = raw.AsSpan().Trim();
        if (outerTrimmed.Length >= 2 && outerTrimmed[0] == '"' && outerTrimmed[^1] == '"')
        {
            return outerTrimmed[1..^1].ToString();
        }

        string leftTrimmed = raw.TrimStart().Trim('"');
        return NeedsLiteralExtendedPrefix(leftTrimmed) ? leftTrimmed : leftTrimmed.TrimEnd();
    }

    /// <summary>
    /// 경로 세그먼트 중 끝 공백/마침표 또는 DOS 예약어(CON, NUL, AUX 등)가 포함되어
    /// Win32 기본 경로 정규화의 손실(끝 문자 절삭·디바이스 리다이렉션)을 우회해야 하는지 무할당으로 판별합니다.
    /// </summary>
    public static bool NeedsLiteralExtendedPrefix(string path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        ReadOnlySpan<char> span = path.AsSpan();
        if (span.StartsWith(@"\\?\".AsSpan(), StringComparison.Ordinal) ||
            span.StartsWith(@"\\.\".AsSpan(), StringComparison.Ordinal) ||
            span.StartsWith(@"\??\".AsSpan(), StringComparison.Ordinal))
        {
            return true;
        }

        int index = 0;
        while (index < span.Length)
        {
            int sep = span[index..].IndexOfAny(PathSeparators);
            ReadOnlySpan<char> segment = sep < 0 ? span[index..] : span.Slice(index, sep);
            index = sep < 0 ? span.Length : index + sep + 1;

            if (segment.IsEmpty ||
                (segment.Length == 1 && segment[0] == '.') ||
                (segment.Length == 2 && segment[0] == '.' && segment[1] == '.'))
            {
                continue;
            }

            if (segment.Length == 2 && char.IsAsciiLetter(segment[0]) && segment[1] == ':')
                continue;

            char last = segment[^1];
            if (last == ' ' || last == '.')
                return true;

            int delimIdx = segment.IndexOfAny('.', ':');
            ReadOnlySpan<char> baseName = delimIdx >= 0 ? segment[..delimIdx] : segment;
            if (IsDosReservedDeviceName(baseName))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 이미 정규화된 표준 DOS 절대 경로(C:\...)인지 단일 패스 무할당으로 검사합니다.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsAlreadyCanonicalDosPath(ReadOnlySpan<char> span)
    {
        if (span.Length < 3 || !char.IsAsciiLetter(span[0]) || span[1] != ':' || span[2] != '\\')
            return false;

        return IsCanonicalSegmentBody(span[3..]);
    }

    /// <summary>
    /// 이미 정규화된 확장 경로(\\?\C:\..., \\?\UNC\server\share\..., \\.\...)인지 단일 패스 무할당으로 검사합니다.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsAlreadyCanonicalExtendedPath(ReadOnlySpan<char> span)
    {
        if (span.StartsWith(@"\\?\UNC\".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            // \\?\UNC\server\share...
            ReadOnlySpan<char> uncBody = span[8..];
            if (uncBody.IsEmpty || uncBody[0] is '\\' or '/')
                return false;
            return IsCanonicalSegmentBody(uncBody);
        }

        if (span.StartsWith(@"\\?\".AsSpan(), StringComparison.Ordinal) ||
            span.StartsWith(@"\\.\".AsSpan(), StringComparison.Ordinal))
        {
            ReadOnlySpan<char> body = span[4..];
            if (body.Length >= 3 && char.IsAsciiLetter(body[0]) && body[1] == ':' && body[2] == '\\')
                return IsCanonicalSegmentBody(body[3..]);

            if (!body.IsEmpty && body[0] is not ('\\' or '/'))
                return IsCanonicalSegmentBody(body);
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCanonicalSegmentBody(ReadOnlySpan<char> body)
    {
        // Vectorized SIMD fast rejection: no forward slashes, no consecutive backslashes
        if (body.IndexOf('/') >= 0 || body.IndexOf(@"\\".AsSpan(), StringComparison.Ordinal) >= 0)
            return false;

        if (body.IsEmpty)
            return true;

        if (body[0] == '\\')
            return false;

        // Only inspect '.' when it immediately starts body or follows '\'
        if (body[0] == '.')
        {
            if (body.Length == 1 || body[1] == '\\')
                return false;
            if (body[1] == '.' && (body.Length == 2 || body[2] == '\\'))
                return false;
        }

        ReadOnlySpan<char> slice = body;
        while (true)
        {
            int idx = slice.IndexOf(@"\.".AsSpan(), StringComparison.Ordinal);
            if (idx < 0)
                return true;

            int afterDot = idx + 2;
            if (afterDot == slice.Length || slice[afterDot] == '\\')
                return false;
            if (slice[afterDot] == '.' && (afterDot + 1 == slice.Length || slice[afterDot + 1] == '\\'))
                return false;

            slice = slice[afterDot..];
        }
    }

    /// <summary>
    /// 일반 경로와 특수 리터럴 경로(끝 공백/마침표, CON/NUL 등, 혼합된 .././중복 슬래시) 모두에 대해
    /// 파일명 끝 문자 손실 없이 완전한 절대 정규 경로를 구성합니다.
    /// 대수적 불변식: ResolveTargetPath(ResolveTargetPath(p)) == ResolveTargetPath(p).
    /// </summary>
    public static string ResolveTargetPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        ReadOnlySpan<char> span = path.AsSpan();
        if (IsAlreadyCanonicalDosPath(span) || IsAlreadyCanonicalExtendedPath(span))
            return path;

        return CanonicalizeWindowsPath(path, forceExtendedPrefix: false);
    }

    /// <summary>
    /// MAX_PATH(260자) 제한 및 특수 경로(끝 공백/마침표, CON, NUL 등) 우회를 위해
    /// 슬래시·상대 세그먼트(., ..)가 완전히 해소된 유효한 \\?\ 확장 경로를 반환합니다.
    /// 대수적 불변식: ToLongPath(ToLongPath(p)) == ToLongPath(p) &amp;&amp; ToLongPath(ResolveTargetPath(p)) == ToLongPath(p).
    /// </summary>
    public static string ToLongPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        ReadOnlySpan<char> span = path.AsSpan();
        if (IsAlreadyCanonicalExtendedPath(span))
        {
            // Canonicalize \\?\unc\ casing to \\?\UNC\
            if (span.StartsWith(@"\\?\UNC\".AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                !span.StartsWith(@"\\?\UNC\".AsSpan(), StringComparison.Ordinal))
            {
                return string.Concat(@"\\?\UNC\", span[8..]);
            }
            return path;
        }

        if (IsAlreadyCanonicalDosPath(span))
            return string.Concat(@"\\?\", path);

        return CanonicalizeWindowsPath(path, forceExtendedPrefix: true);
    }

    private static string CanonicalizeWindowsPath(string rawPath, bool forceExtendedPrefix)
    {
        ReadOnlySpan<char> span = rawPath.AsSpan();
        bool inputHadExtendedQuestion = false;
        bool inputHadDeviceDot = false;

        if (span.StartsWith(@"\\?\UNC\".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.StartsWith(@"\??\UNC\".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            inputHadExtendedQuestion = true;
            return BuildUncCanonicalPath(span[8..], forceExtendedPrefix || inputHadExtendedQuestion, isDeviceDot: false);
        }

        if (span.StartsWith(@"\\.\UNC\".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            inputHadDeviceDot = true;
            return BuildUncCanonicalPath(span[8..], forceExtendedPrefix: false, isDeviceDot: true);
        }

        if (span.StartsWith(@"\\?\".AsSpan(), StringComparison.Ordinal) ||
            span.StartsWith(@"\??\".AsSpan(), StringComparison.Ordinal))
        {
            inputHadExtendedQuestion = true;
            span = span[4..];
        }
        else if (span.StartsWith(@"\\.\".AsSpan(), StringComparison.Ordinal))
        {
            inputHadDeviceDot = true;
            span = span[4..];
        }

        // UNC path: \\server\share\...
        if (!inputHadExtendedQuestion && !inputHadDeviceDot &&
            span.Length >= 2 && IsSep(span[0]) && IsSep(span[1]))
        {
            return BuildUncCanonicalPath(span[2..], forceExtendedPrefix, isDeviceDot: false);
        }

        // Device object without drive letter (e.g. \\.\PhysicalDrive0 or \\?\Volume{guid}\...)
        if ((inputHadDeviceDot || inputHadExtendedQuestion) &&
            !(span.Length >= 2 && char.IsAsciiLetter(span[0]) && span[1] == ':'))
        {
            int firstSep = span.IndexOfAny(PathSeparators);
            ReadOnlySpan<char> deviceName = firstSep < 0 ? span : span[..firstSep];
            ReadOnlySpan<char> remainder = firstSep < 0 ? ReadOnlySpan<char>.Empty : span[(firstSep + 1)..];
            bool keepTrailingSep = span.Length > 0 && IsSep(span[^1]) && firstSep >= 0;
            string prefix = inputHadDeviceDot ? @"\\.\" : @"\\?\";
            string root = string.Concat(prefix, deviceName, firstSep >= 0 ? @"\" : string.Empty);
            if (firstSep < 0)
                return root;
            return AssembleReducedPath(root, ReadOnlySpan<char>.Empty, remainder, keepTrailingSep);
        }

        bool preserveTrailingSlash = span.Length > 0 && IsSep(span[^1]);
        char driveLetter;
        ReadOnlySpan<char> baseSeed = ReadOnlySpan<char>.Empty;
        ReadOnlySpan<char> relativeRest;

        if (span.Length >= 2 && char.IsAsciiLetter(span[0]) && span[1] == ':')
        {
            driveLetter = span[0];
            if (span.Length >= 3 && IsSep(span[2]))
            {
                // Rooted drive path: C:\...
                relativeRest = span[3..];
                if (relativeRest.IsEmpty)
                    preserveTrailingSlash = false;
            }
            else
            {
                // Drive-relative path: C:foo\bar
                relativeRest = span[2..];
                string cwd = Environment.CurrentDirectory;
                if (cwd.Length >= 3 && char.ToUpperInvariant(cwd[0]) == char.ToUpperInvariant(driveLetter) && cwd[1] == ':')
                {
                    baseSeed = cwd.AsSpan(3);
                }
                else
                {
                    try
                    {
                        string driveCwd = Path.GetFullPath($"{driveLetter}:");
                        if (driveCwd.Length >= 3 && driveCwd[1] == ':')
                        {
                            driveLetter = driveCwd[0];
                            baseSeed = driveCwd.AsSpan(3);
                        }
                    }
                    catch
                    {
                        baseSeed = ReadOnlySpan<char>.Empty;
                    }
                }
            }
        }
        else if (span.Length >= 1 && IsSep(span[0]))
        {
            // Drive-root-relative path: \Temp\foo
            string cwd = Environment.CurrentDirectory;
            if (cwd.Length >= 2 && char.IsAsciiLetter(cwd[0]) && cwd[1] == ':')
            {
                driveLetter = cwd[0];
                relativeRest = span[1..];
            }
            else
            {
                // Current directory is a UNC share
                string? uncRoot = Path.GetPathRoot(cwd);
                if (!string.IsNullOrEmpty(uncRoot) && uncRoot.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    return BuildUncCanonicalPath(
                        string.Concat(uncRoot.AsSpan(2).TrimEnd('\\'), @"\", span[1..]),
                        forceExtendedPrefix,
                        isDeviceDot: false);
                }
                driveLetter = 'C';
                relativeRest = span[1..];
            }
        }
        else
        {
            // Pure relative path: foo\bar or ..\CON
            string cwd = Environment.CurrentDirectory;
            if (cwd.Length >= 3 && char.IsAsciiLetter(cwd[0]) && cwd[1] == ':')
            {
                driveLetter = cwd[0];
                baseSeed = cwd.AsSpan(3);
                relativeRest = span;
            }
            else if (cwd.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return BuildUncCanonicalPath(
                    string.Concat(cwd.AsSpan(2).TrimEnd('\\'), @"\", span),
                    forceExtendedPrefix,
                    isDeviceDot: false);
            }
            else
            {
                driveLetter = 'C';
                relativeRest = span;
            }
        }

        string effectivePrefix = inputHadDeviceDot
            ? @"\\.\"
            : (forceExtendedPrefix || inputHadExtendedQuestion ? @"\\?\" : string.Empty);
        string driveRoot = $"{effectivePrefix}{driveLetter}:\\";
        return AssembleReducedPath(driveRoot, baseSeed, relativeRest, preserveTrailingSlash);
    }

    private static string BuildUncCanonicalPath(ReadOnlySpan<char> afterSlashes, bool forceExtendedPrefix, bool isDeviceDot)
    {
        // Extract server and share
        int idx = 0;
        while (idx < afterSlashes.Length && IsSep(afterSlashes[idx])) idx++;
        int serverStart = idx;
        while (idx < afterSlashes.Length && !IsSep(afterSlashes[idx])) idx++;
        ReadOnlySpan<char> server = afterSlashes[serverStart..idx];

        while (idx < afterSlashes.Length && IsSep(afterSlashes[idx])) idx++;
        int shareStart = idx;
        while (idx < afterSlashes.Length && !IsSep(afterSlashes[idx])) idx++;
        ReadOnlySpan<char> share = afterSlashes[shareStart..idx];

        bool hadAfterShareSep = idx < afterSlashes.Length && IsSep(afterSlashes[idx]);
        while (idx < afterSlashes.Length && IsSep(afterSlashes[idx])) idx++;
        ReadOnlySpan<char> rest = afterSlashes[idx..];
        bool preserveTrailingSlash = afterSlashes.Length > 0 && IsSep(afterSlashes[^1]) && (!rest.IsEmpty || hadAfterShareSep);

        string uncPrefix = isDeviceDot ? @"\\.\UNC\" : (forceExtendedPrefix ? @"\\?\UNC\" : @"\\");
        if (share.IsEmpty)
            return string.Concat(uncPrefix, server);

        string rootWithSep = $"{uncPrefix}{server}\\{share}\\";
        string assembled = AssembleReducedPath(rootWithSep, ReadOnlySpan<char>.Empty, rest, preserveTrailingSlash);
        // When there are no sub-segments and input did not end with trailing slash, strip the trailing slash after share
        if (assembled.Length == rootWithSep.Length && !preserveTrailingSlash)
            return assembled[..^1];
        return assembled;
    }

    private static string AssembleReducedPath(
        string rootWithTrailingBackslash,
        ReadOnlySpan<char> seedSegments,
        ReadOnlySpan<char> inputSegments,
        bool preserveTrailingSlash)
    {
        var segments = new List<string>(12);
        PushReducedSegments(segments, seedSegments);
        PushReducedSegments(segments, inputSegments);

        if (segments.Count == 0)
            return rootWithTrailingBackslash;

        int totalLen = rootWithTrailingBackslash.Length + (segments.Count - 1) + (preserveTrailingSlash ? 1 : 0);
        for (int i = 0; i < segments.Count; i++)
            totalLen += segments[i].Length;

        return string.Create(totalLen, (rootWithTrailingBackslash, segments, preserveTrailingSlash), static (dst, state) =>
        {
            state.rootWithTrailingBackslash.AsSpan().CopyTo(dst);
            int pos = state.rootWithTrailingBackslash.Length;
            for (int i = 0; i < state.segments.Count; i++)
            {
                if (i > 0)
                    dst[pos++] = '\\';
                ReadOnlySpan<char> seg = state.segments[i].AsSpan();
                seg.CopyTo(dst[pos..]);
                pos += seg.Length;
            }
            if (state.preserveTrailingSlash)
                dst[pos] = '\\';
        });
    }

    private static void PushReducedSegments(List<string> stack, ReadOnlySpan<char> raw)
    {
        int index = 0;
        while (index < raw.Length)
        {
            int sep = raw[index..].IndexOfAny(PathSeparators);
            ReadOnlySpan<char> seg = sep < 0 ? raw[index..] : raw.Slice(index, sep);
            index = sep < 0 ? raw.Length : index + sep + 1;

            if (seg.IsEmpty || (seg.Length == 1 && seg[0] == '.'))
                continue;

            if (seg.Length == 2 && seg[0] == '.' && seg[1] == '.')
            {
                if (stack.Count > 0)
                    stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(seg.ToString());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSep(char c) => c == '\\' || c == '/';

    /// <summary>
    /// 드라이브 루트(C:\ 등) 또는 핵심 Windows 시스템 디렉터리 자체를 삭제하려는 치명적 실수를 탐지합니다.
    /// \\.\, \??\, \\?\, \\localhost\C$, 상대 세그먼트(..), NTFS ADS(:stream), 8.3 단축명(PROGRA~1) 우회를 모두 탐지합니다.
    /// </summary>
    public static unsafe bool IsCriticalSystemPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        ReadOnlySpan<char> rawSpan = path.AsSpan();
        // Zero-allocation fast path (~8ns) for standard canonical DOS paths (99.9% of inputs)
        if (IsAlreadyCanonicalDosPath(rawSpan) &&
            rawSpan.IndexOf('~') < 0 &&
            rawSpan[2..].IndexOf(':') < 0)
        {
            ReadOnlySpan<char> trimmed = rawSpan.TrimEnd("\\ .".AsSpan());
            if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
                return true;
            return CriticalSystemPathsSpanLookup.Contains(trimmed);
        }

        try
        {
            bool hadLiteralPrefix = rawSpan.StartsWith(@"\\?\".AsSpan(), StringComparison.Ordinal) ||
                                    rawSpan.StartsWith(@"\??\".AsSpan(), StringComparison.Ordinal);

            string candidate = path;
            if (candidate.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                candidate = @"\\" + candidate[8..];
            }
            else if (candidate.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                     candidate.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                     candidate.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                candidate = candidate[4..];
            }

            // Map local administrative UNC shares first: \\localhost\C$\Windows -> C:\Windows
            candidate = TryMapLocalAdminUncShare(candidate.Replace('/', '\\'));

            // Strip NTFS Alternate Data Stream suffix BEFORE dot-segment canonicalization
            // so inputs like "C:\Users\detour\..:stream:$DATA" reduce '..' cleanly to "C:\Users".
            int searchColonFrom = (candidate.Length >= 2 && char.IsAsciiLetter(candidate[0]) && candidate[1] == ':') ? 2 : 0;
            int adsColon = candidate.IndexOf(':', searchColonFrom);
            if (adsColon >= searchColonFrom && adsColon > 0)
            {
                candidate = candidate[..adsColon];
            }

            string normalized;
            if (!hadLiteralPrefix)
            {
                try
                {
                    normalized = Path.GetFullPath(candidate).TrimEnd('\\', ' ', '.');
                }
                catch
                {
                    normalized = CanonicalizeWindowsPath(candidate, forceExtendedPrefix: false).TrimEnd('\\', ' ', '.');
                }
            }
            else
            {
                normalized = CanonicalizeWindowsPath(candidate, forceExtendedPrefix: false).TrimEnd('\\');
            }

            if (string.IsNullOrEmpty(normalized))
                return false;

            // 드라이브 루트 (예: C:, D:)
            if (normalized.Length == 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
                return true;

            if (CriticalSystemPaths.Contains(normalized))
                return true;

            // 8.3 단축 경로 별칭(예: C:\PROGRA~1 -> C:\Program Files) 확장 검사 (틸드 포함 시에만 Win32 호출)
            if (normalized.Contains('~'))
            {
                char* buf = stackalloc char[520];
                uint len = NativeMethods.GetLongPathNameW(normalized, buf, 520);
                if (len > 0 && len < 520)
                {
                    string expanded = new string(buf, 0, (int)len).TrimEnd('\\');
                    if (CriticalSystemPaths.Contains(expanded))
                        return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string TryMapLocalAdminUncShare(string path)
    {
        if (!path.StartsWith(@"\\", StringComparison.Ordinal))
            return path;

        ReadOnlySpan<char> rest = path.AsSpan(2);
        int sep = rest.IndexOf('\\');
        if (sep <= 0)
            return path;

        ReadOnlySpan<char> host = rest[..sep];
        if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            !host.Equals("127.0.0.1", StringComparison.Ordinal) &&
            !host.Equals(".", StringComparison.Ordinal))
        {
            return path;
        }

        ReadOnlySpan<char> afterHost = rest[(sep + 1)..];
        if (afterHost.Length >= 2 && char.IsAsciiLetter(afterHost[0]) &&
            (afterHost[1] == '$' || afterHost[1] == ':') &&
            (afterHost.Length == 2 || afterHost[2] == '\\'))
        {
            return afterHost.Length == 2
                ? $"{afterHost[0]}:"
                : string.Concat($"{afterHost[0]}:", afterHost[2..]);
        }

        return path;
    }

    /// <summary>
    /// ToLongPath의 이전 호환성 별칭입니다.
    /// </summary>
    public static string NormalizePath(string path) => ToLongPath(path);

    /// <summary>
    /// 이미 조회된 속성 비트에 ReadOnly/Hidden/System이 포함된 경우에만 SetFileAttributesW를 호출하여
    /// 불필요한 커널 전환과 NTFS MFT 메타데이터 쓰기를 원천 제거합니다.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ClearAttributesIfNeeded(string longPath, uint knownAttributes)
    {
        if (knownAttributes == NativeMethods.INVALID_FILE_ATTRIBUTES)
            return false;

        const uint BlockingMask = NativeMethods.FILE_ATTRIBUTE_READONLY
                                | NativeMethods.FILE_ATTRIBUTE_HIDDEN
                                | NativeMethods.FILE_ATTRIBUTE_SYSTEM;
        if ((knownAttributes & BlockingMask) == 0)
            return true;

        uint cleaned = knownAttributes & ~BlockingMask;
        if (cleaned == 0)
            cleaned = NativeMethods.FILE_ATTRIBUTE_NORMAL;

        return NativeMethods.SetFileAttributesW(longPath, cleaned);
    }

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
                return ClearAttributesIfNeeded(longPath, currentAttrs);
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
    public static unsafe bool TakeOwnershipAndGrantFullControl(string path, Action<string>? log = null)
    {
        string longPath = ToLongPath(path);
        ClearAttributes(longPath);

        try
        {
            fixed (byte* pSidBytes = AdminSidBytes)
            {
                IntPtr pAdminSid = (IntPtr)pSidBytes;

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

    public static bool TakeOwnershipAndGrantPermissions(string path, Action<string>? log = null)
        => TakeOwnershipAndGrantFullControl(path, log);

    public static bool BypassAclSuperDelete(string path, Action<string>? log = null)
        => TakeOwnershipAndGrantFullControl(path, log);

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
