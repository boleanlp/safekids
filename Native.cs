using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SafeKids;

/// Перехват клавиш, которыми можно уйти с экрана блокировки (Win, Alt+Tab, Alt+F4, Ctrl+Esc...).
public static class KeyboardHook
{
    const int WH_KEYBOARD_LL = 13;
    delegate IntPtr Proc(int nCode, IntPtr wParam, IntPtr lParam);
    static readonly Proc Callback = HookProc;
    static IntPtr hook = IntPtr.Zero;

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr extra; }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, Proc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int n, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);

    public static void Enable()
    {
        if (hook != IntPtr.Zero) return;
        hook = SetWindowsHookEx(WH_KEYBOARD_LL, Callback, GetModuleHandle(null), 0);
        if (hook == IntPtr.Zero) Log.Write("keyboard hook failed: " + Marshal.GetLastWin32Error());
    }

    public static void Disable()
    {
        if (hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
    }

    static IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            bool alt = (k.flags & 0x20) != 0;
            bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
            switch (k.vkCode)
            {
                case 0x5B: case 0x5C: case 0x5D: return (IntPtr)1;          // Win, Win, Menu
                case 0x09 when alt: return (IntPtr)1;                       // Alt+Tab
                case 0x1B when alt || ctrl: return (IntPtr)1;               // Alt/Ctrl+Esc
                case 0x73 when alt: return (IntPtr)1;                       // Alt+F4
            }
        }
        return CallNextHookEx(hook, nCode, wParam, lParam);
    }
}

public static class Sys
{
    const string PolicyKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\System";

    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

    /// Windows прямо сейчас выключается или перезагружается.
    public static bool ShuttingDown => GetSystemMetrics(0x2000 /*SM_SHUTTINGDOWN*/) != 0;

    /// Журнал программы ребёнка в его профиле Windows.
    public static string ChildLog(string user)
    {
        var profile = @"C:\Users\" + user;
        try
        {
            var sid = new System.Security.Principal.NTAccount(user).Translate(typeof(System.Security.Principal.SecurityIdentifier)).Value;
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
            if (k?.GetValue("ProfileImagePath") is string path && path.Length > 0) profile = path;
        }
        catch (Exception e) { Log.Write("profile: " + e.Message); }
        return Path.Combine(profile, "AppData", "Local", "SafeKids", "log.txt");
    }

    /// Отключает Диспетчер задач для текущего пользователя, пока экран заблокирован.
    public static void SetTaskManagerDisabled(bool disabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(PolicyKey);
            if (disabled) k.SetValue("DisableTaskMgr", 1, RegistryValueKind.DWord);
            else k.DeleteValue("DisableTaskMgr", false);
        }
        catch (Exception e) { Log.Write("taskmgr policy: " + e.Message); }
    }

    /// Снимает запрет Диспетчера задач у всех пользователей, чьи профили сейчас загружены (при удалении).
    public static void ClearTaskManagerPolicyForLoadedUsers()
    {
        try
        {
            foreach (var sid in Registry.Users.GetSubKeyNames())
            {
                try
                {
                    using var k = Registry.Users.OpenSubKey(sid + "\\" + PolicyKey, true);
                    k?.DeleteValue("DisableTaskMgr", false);
                }
                catch { }
            }
        }
        catch { }
    }

    public static (int code, string output) Run(string file, string args, bool quiet = false)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (!quiet) Log.Write($"run {file} {args} -> {p.ExitCode} {output.Trim()}");
        return (p.ExitCode, output);
    }
}

/// Сеансы Windows: какие пользователи сейчас вошли, и запуск программы блокировки в их сеансе (из службы SYSTEM).
public static class Sessions
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WTS_SESSION_INFO { public int SessionId; public string WinStationName; public int State; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr info, out int count);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr p);
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(int sessionId, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attrs, int impersonation, int type, out IntPtr newToken);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
    [DllImport("userenv.dll")] static extern bool DestroyEnvironmentBlock(IntPtr env);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessAsUserW(IntPtr token, string app, string cmd, IntPtr pa, IntPtr ta, bool inherit,
        uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    const int WTSActive = 0, WTSUserName = 5;

    public static List<(int session, string user)> Active()
    {
        var res = new List<(int, string)>();
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var info, out int count)) return res;
        try
        {
            int size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (int i = 0; i < count; i++)
            {
                var s = Marshal.PtrToStructure<WTS_SESSION_INFO>(info + i * size);
                if (s.State != WTSActive || s.SessionId == 0) continue;
                if (!WTSQuerySessionInformationW(IntPtr.Zero, s.SessionId, WTSUserName, out var buf, out _)) continue;
                var user = Marshal.PtrToStringUni(buf);
                WTSFreeMemory(buf);
                if (!string.IsNullOrEmpty(user)) res.Add((s.SessionId, user));
            }
        }
        finally { WTSFreeMemory(info); }
        return res;
    }

    public static string AgentMutexName(int session) => $@"Global\SafeKidsAgent-{session}";

    public static bool AgentRunning(int session)
    {
        // Нужны оба признака: процесс SafeKids в этом сеансе и его метка (mutex).
        bool process = System.Diagnostics.Process.GetProcessesByName("SafeKids").Any(p => p.SessionId == session);
        if (!process) return false;
        try
        {
            if (Mutex.TryOpenExisting(AgentMutexName(session), out var m)) { m.Dispose(); return true; }
            return false;
        }
        catch (UnauthorizedAccessException) { return true; } // существует, но доступ запрещён — значит запущена
    }

    public static bool Launch(int session, string exe, string args)
    {
        IntPtr token = IntPtr.Zero, primary = IntPtr.Zero, env = IntPtr.Zero;
        try
        {
            if (!WTSQueryUserToken(session, out token)) { Log.Write("WTSQueryUserToken: " + Marshal.GetLastWin32Error()); return false; }
            if (!DuplicateTokenEx(token, 0x02000000 /*MAXIMUM_ALLOWED*/, IntPtr.Zero, 2 /*Impersonation*/, 1 /*Primary*/, out primary)) return false;
            CreateEnvironmentBlock(out env, primary, false);
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            const uint CREATE_UNICODE_ENVIRONMENT = 0x400, CREATE_NO_WINDOW = 0x08000000;
            if (!CreateProcessAsUserW(primary, exe, $"\"{exe}\" {args}", IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW, env, Path.GetDirectoryName(exe), ref si, out var pi))
            {
                Log.Write("CreateProcessAsUser: " + Marshal.GetLastWin32Error());
                return false;
            }
            CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
            return true;
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            if (primary != IntPtr.Zero) CloseHandle(primary);
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }
}
