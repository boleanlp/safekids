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

    public static (int code, string output) Run(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        Log.Write($"run {file} {args} -> {p.ExitCode} {output.Trim()}");
        return (p.ExitCode, output);
    }
}
