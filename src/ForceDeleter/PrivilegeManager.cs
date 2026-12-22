using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace ForceDeleter;

/// <summary>
/// Privilege escalation manager based on techniques from NanaRun (MinSudo).
/// Enables Windows privileges (SeDebug, SeTakeOwnership, SeBackup, etc.) and
/// caches duplicated NT AUTHORITY\SYSTEM / TrustedInstaller impersonation tokens
/// to avoid repeated SCM/service startup overhead during batch Tier 3 deletions.
/// </summary>
public static class PrivilegeManager
{
    private static readonly string[] RequiredPrivileges =
    [
        NativeMethods.SE_DEBUG_NAME,
        NativeMethods.SE_TAKE_OWNERSHIP_NAME,
        NativeMethods.SE_BACKUP_NAME,
        NativeMethods.SE_RESTORE_NAME,
        NativeMethods.SE_SECURITY_NAME,
        NativeMethods.SE_IMPERSONATE_NAME
    ];

    private const long CachedTokenTtlMs = 5 * 60 * 1000; // 5 minutes
    private static readonly object TokenLock = new();
    private static IntPtr _cachedToken = IntPtr.Zero;
    private static bool _cachedTokenIsTrustedInstaller;
    private static long _cachedTokenTick;
    private static int _privilegesPrimed;

    static PrivilegeManager()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ClearCachedToken();
    }

    /// <summary>
    /// Enables all critical privileges in the current process access token.
    /// </summary>
    public static bool EnableAllPrivileges(Action<string>? log = null)
    {
        if (!NativeMethods.OpenProcessToken(
                NativeMethods.GetCurrentProcess(),
                NativeMethods.TOKEN_ADJUST_PRIVILEGES | NativeMethods.TOKEN_QUERY,
                out IntPtr hToken))
        {
            log?.Invoke($"[!] OpenProcessToken failed: {Marshal.GetLastWin32Error()}");
            return false;
        }

        bool allSuccess = true;
        try
        {
            foreach (var privName in RequiredPrivileges)
            {
                if (EnablePrivilege(hToken, privName))
                {
                    log?.Invoke($"[+] Privilege enabled: {privName}");
                }
                else
                {
                    log?.Invoke($"[-] Failed to enable privilege: {privName}");
                    allSuccess = false;
                }
            }
        }
        finally
        {
            NativeMethods.CloseHandle(hToken);
        }

        if (allSuccess)
            Volatile.Write(ref _privilegesPrimed, 1);

        return allSuccess;
    }

    private static void EnsurePrivilegesPrimed(Action<string>? log)
    {
        if (Volatile.Read(ref _privilegesPrimed) == 0)
        {
            EnableAllPrivileges(log);
        }
    }

    private static bool EnablePrivilege(IntPtr hToken, string privilegeName)
    {
        if (!NativeMethods.LookupPrivilegeValueW(null, privilegeName, out NativeMethods.LUID luid))
        {
            return false;
        }

        var tp = new NativeMethods.TOKEN_PRIVILEGES
        {
            PrivilegeCount = 1,
            Privileges = new NativeMethods.LUID_AND_ATTRIBUTES
            {
                Luid = luid,
                Attributes = NativeMethods.SE_PRIVILEGE_ENABLED
            }
        };

        if (!NativeMethods.AdjustTokenPrivileges(
                hToken, false, ref tp,
                (uint)Marshal.SizeOf(tp), IntPtr.Zero, IntPtr.Zero))
        {
            return false;
        }

        return Marshal.GetLastWin32Error() == 0;
    }

    /// <summary>
    /// Impersonates NT AUTHORITY\SYSTEM token by finding lsass.exe or winlogon.exe.
    /// </summary>
    public static bool ImpersonateSystem(Action<string>? log = null)
    {
        EnsurePrivilegesPrimed(null);

        IntPtr hImpersonationToken = AcquireSystemToken(log);
        if (hImpersonationToken == IntPtr.Zero)
            return false;

        try
        {
            return NativeMethods.ImpersonateLoggedOnUser(hImpersonationToken);
        }
        finally
        {
            NativeMethods.CloseHandle(hImpersonationToken);
        }
    }

    /// <summary>
    /// Starts the TrustedInstaller service, steals its process token, and impersonates it.
    /// Technique directly ported from NanaRun/MinSudo.
    /// </summary>
    public static bool ImpersonateTrustedInstaller(Action<string>? log = null)
    {
        EnsurePrivilegesPrimed(null);

        IntPtr hImpersonationToken = AcquireTrustedInstallerToken(log);
        if (hImpersonationToken == IntPtr.Zero)
            return false;

        try
        {
            if (NativeMethods.ImpersonateLoggedOnUser(hImpersonationToken))
            {
                log?.Invoke("[✓] Successfully impersonating NT SERVICE\\TrustedInstaller!");
                return true;
            }
        }
        finally
        {
            NativeMethods.CloseHandle(hImpersonationToken);
        }

        log?.Invoke("[-] Failed to impersonate TrustedInstaller");
        return false;
    }

    /// <summary>
    /// Reverts thread impersonation back to the original process identity.
    /// </summary>
    public static void Revert()
    {
        NativeMethods.RevertToSelf();
    }

    /// <summary>
    /// Releases any cached impersonation token handle.
    /// </summary>
    public static void ClearCachedToken()
    {
        lock (TokenLock)
        {
            if (_cachedToken != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_cachedToken);
                _cachedToken = IntPtr.Zero;
                _cachedTokenIsTrustedInstaller = false;
                _cachedTokenTick = 0;
            }
        }
    }

    /// <summary>
    /// Executes an action with the highest possible privileges (TrustedInstaller -> SYSTEM -> Admin),
    /// reusing a cached impersonation token handle across batch operations.
    /// </summary>
    public static T RunWithHighestPrivileges<T>(Func<T> action, Action<string>? log = null)
    {
        EnsurePrivilegesPrimed(log);

        bool impersonated = false;
        try
        {
            impersonated = ImpersonateCachedOrAcquireHighest(log);
            return action();
        }
        finally
        {
            if (impersonated)
            {
                Revert();
            }
        }
    }

    public static void RunWithHighestPrivileges(Action action, Action<string>? log = null)
    {
        RunWithHighestPrivileges<bool>(() =>
        {
            action();
            return true;
        }, log);
    }

    private static bool ImpersonateCachedOrAcquireHighest(Action<string>? log)
    {
        lock (TokenLock)
        {
            if (_cachedToken != IntPtr.Zero &&
                (Environment.TickCount64 - _cachedTokenTick) < CachedTokenTtlMs)
            {
                if (NativeMethods.ImpersonateLoggedOnUser(_cachedToken))
                {
                    return true;
                }

                // Cached handle became invalid; dispose and re-acquire once below.
                NativeMethods.CloseHandle(_cachedToken);
                _cachedToken = IntPtr.Zero;
                _cachedTokenIsTrustedInstaller = false;
            }
        }

        // Acquire outside lock so slow SCM / service startup does not block unrelated calls unnecessarily,
        // then store and impersonate under lock to guarantee lifetime safety.
        bool isTi = true;
        IntPtr newToken = AcquireTrustedInstallerToken(log);
        if (newToken == IntPtr.Zero)
        {
            isTi = false;
            log?.Invoke("[i] Fallback to SYSTEM impersonation...");
            newToken = AcquireSystemToken(log);
        }

        if (newToken == IntPtr.Zero)
            return false;

        lock (TokenLock)
        {
            if (_cachedToken != IntPtr.Zero)
            {
                // Prefer keeping an existing TrustedInstaller token over a SYSTEM fallback.
                if (_cachedTokenIsTrustedInstaller && !isTi &&
                    NativeMethods.ImpersonateLoggedOnUser(_cachedToken))
                {
                    NativeMethods.CloseHandle(newToken);
                    return true;
                }

                NativeMethods.CloseHandle(_cachedToken);
            }

            _cachedToken = newToken;
            _cachedTokenIsTrustedInstaller = isTi;
            _cachedTokenTick = Environment.TickCount64;

            if (NativeMethods.ImpersonateLoggedOnUser(_cachedToken))
            {
                if (isTi)
                    log?.Invoke("[✓] Successfully impersonating NT SERVICE\\TrustedInstaller!");
                return true;
            }

            NativeMethods.CloseHandle(_cachedToken);
            _cachedToken = IntPtr.Zero;
            _cachedTokenIsTrustedInstaller = false;
            return false;
        }
    }

    private static IntPtr AcquireSystemToken(Action<string>? log)
    {
        string[] targetProcessNames = ["lsass", "winlogon"];
        foreach (var procName in targetProcessNames)
        {
            var processes = Process.GetProcessesByName(procName);
            foreach (var proc in processes)
            {
                using (proc)
                {
                    try
                    {
                        IntPtr hProc = NativeMethods.OpenProcess(
                            NativeMethods.PROCESS_QUERY_INFORMATION | NativeMethods.PROCESS_DUP_HANDLE,
                            false, (uint)proc.Id);

                        if (hProc == IntPtr.Zero || hProc == NativeMethods.INVALID_HANDLE_VALUE)
                            continue;

                        try
                        {
                            if (NativeMethods.OpenProcessToken(
                                    hProc,
                                    NativeMethods.TOKEN_DUPLICATE | NativeMethods.TOKEN_IMPERSONATE | NativeMethods.TOKEN_QUERY,
                                    out IntPtr hToken))
                            {
                                try
                                {
                                    if (NativeMethods.DuplicateTokenEx(
                                            hToken,
                                            NativeMethods.TOKEN_ALL_ACCESS,
                                            IntPtr.Zero,
                                            NativeMethods.SecurityImpersonation,
                                            NativeMethods.TokenImpersonation,
                                            out IntPtr hImpersonationToken))
                                    {
                                        log?.Invoke($"[+] Impersonated SYSTEM via {proc.ProcessName} (PID: {proc.Id})");
                                        return hImpersonationToken;
                                    }
                                }
                                finally
                                {
                                    NativeMethods.CloseHandle(hToken);
                                }
                            }
                        }
                        finally
                        {
                            NativeMethods.CloseHandle(hProc);
                        }
                    }
                    catch
                    {
                        // Continue searching
                    }
                }
            }
        }

        log?.Invoke("[-] Failed to impersonate SYSTEM");
        return IntPtr.Zero;
    }

    private static unsafe IntPtr AcquireTrustedInstallerToken(Action<string>? log)
    {
        IntPtr hSCM = NativeMethods.OpenSCManagerW(null, null, NativeMethods.SC_MANAGER_ALL_ACCESS);
        if (hSCM == IntPtr.Zero)
        {
            log?.Invoke($"[!] Failed to open SCM: {Marshal.GetLastWin32Error()}");
            return IntPtr.Zero;
        }

        IntPtr hService = IntPtr.Zero;
        try
        {
            hService = NativeMethods.OpenServiceW(hSCM, "TrustedInstaller",
                NativeMethods.SERVICE_START | NativeMethods.SERVICE_QUERY_STATUS);

            if (hService == IntPtr.Zero)
            {
                log?.Invoke($"[!] Failed to open TrustedInstaller service: {Marshal.GetLastWin32Error()}");
                return IntPtr.Zero;
            }

            // Start the service if not running
            NativeMethods.StartServiceW(hService, 0, IntPtr.Zero);

            // Wait for service to run and obtain its PID
            int attempts = 0;
            uint tiPid = 0;
            var status = new NativeMethods.SERVICE_STATUS_PROCESS();
            uint bufferSize = (uint)sizeof(NativeMethods.SERVICE_STATUS_PROCESS);

            while (attempts++ < 30) // Up to 3 seconds
            {
                if (NativeMethods.QueryServiceStatusEx(
                        hService, 0, (IntPtr)(&status),
                        bufferSize, out _))
                {
                    if (status.dwCurrentState == NativeMethods.SERVICE_RUNNING && status.dwProcessId != 0)
                    {
                        tiPid = status.dwProcessId;
                        break;
                    }
                }
                Thread.Sleep(100);
            }

            if (tiPid == 0)
            {
                var tiProcs = Process.GetProcessesByName("TrustedInstaller");
                try
                {
                    if (tiProcs.Length > 0)
                        tiPid = (uint)tiProcs[0].Id;
                }
                finally
                {
                    foreach (var p in tiProcs) p.Dispose();
                }
            }

            if (tiPid == 0)
            {
                log?.Invoke("[-] TrustedInstaller service failed to start");
                return IntPtr.Zero;
            }

            log?.Invoke($"[+] TrustedInstaller service running (PID: {tiPid})");

            IntPtr hProc = NativeMethods.OpenProcess(
                NativeMethods.PROCESS_QUERY_INFORMATION | NativeMethods.PROCESS_DUP_HANDLE,
                false, tiPid);

            if (hProc == IntPtr.Zero)
            {
                log?.Invoke($"[!] Failed to open TrustedInstaller process: {Marshal.GetLastWin32Error()}");
                return IntPtr.Zero;
            }

            try
            {
                if (NativeMethods.OpenProcessToken(
                        hProc,
                        NativeMethods.TOKEN_DUPLICATE | NativeMethods.TOKEN_IMPERSONATE | NativeMethods.TOKEN_QUERY,
                        out IntPtr hToken))
                {
                    try
                    {
                        if (NativeMethods.DuplicateTokenEx(
                                hToken,
                                NativeMethods.TOKEN_ALL_ACCESS,
                                IntPtr.Zero,
                                NativeMethods.SecurityImpersonation,
                                NativeMethods.TokenImpersonation,
                                out IntPtr hImpersonationToken))
                        {
                            return hImpersonationToken;
                        }
                    }
                    finally
                    {
                        NativeMethods.CloseHandle(hToken);
                    }
                }
            }
            finally
            {
                NativeMethods.CloseHandle(hProc);
            }
        }
        finally
        {
            if (hService != IntPtr.Zero)
                NativeMethods.CloseServiceHandle(hService);
            NativeMethods.CloseServiceHandle(hSCM);
        }

        return IntPtr.Zero;
    }
}
