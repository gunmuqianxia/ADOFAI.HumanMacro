using System;
using System.Runtime.InteropServices;
using System.Threading;
using HumanMacro.Core;

namespace HumanMacro
{
    // 低层键盘钩子：只采集真实（非注入）键盘的按下/松开。
    // 宏自身通过 keybd_event 发出的键带 LLKHF_INJECTED 标志，会被过滤掉，
    // 由 MacroHost.SendEvent 直接写入 KvBus（时间戳更精确，几千下/秒也不会丢事件）。
    internal static class KvHook
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
        private const uint WM_QUIT = 0x0012;
        private const uint LLKHF_INJECTED = 0x10;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern bool PostThreadMessage(uint idThread, uint msg, UIntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public UIntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        private static LowLevelKeyboardProc _proc; // 防止委托被 GC
        private static IntPtr _hook;
        private static Thread _thread;
        private static uint _threadId;
        private static volatile bool _running;
        private static volatile bool _failed;

        public static bool Active { get { return _hook != IntPtr.Zero; } }
        public static bool Failed { get { return _failed; } }

        public static void Start()
        {
            if (_running || _failed) return;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) { _failed = true; return; }
            _running = true;
            _proc = HookProc;
            _thread = new Thread(HookThread)
            {
                IsBackground = true,
                Name = "HumanMacro.KvHook",
                Priority = ThreadPriority.AboveNormal
            };
            _thread.Start();
        }

        private static void HookThread()
        {
            try
            {
                IntPtr hMod = GetModuleHandle(null);
                _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, hMod, 0);
                if (_hook == IntPtr.Zero)
                {
                    _failed = true;
                    _running = false;
                    return;
                }
                _threadId = GetCurrentThreadId();
                MSG msg;
                while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            catch (Exception)
            {
                _failed = true;
            }
            finally
            {
                if (_hook != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_hook);
                    _hook = IntPtr.Zero;
                }
                _running = false;
            }
        }

        private static IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                try
                {
                    int msg = wParam.ToInt32();
                    bool down = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
                    bool up = msg == WM_KEYUP || msg == WM_SYSKEYUP;
                    if (down || up)
                    {
                        int vk = Marshal.ReadInt32(lParam, 0);
                        int flags = Marshal.ReadInt32(lParam, 8);
                        if ((flags & LLKHF_INJECTED) == 0)
                            KvBus.Enqueue(KvBus.Timestamp(), vk, down, 1);
                    }
                }
                catch (Exception) { }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        public static void Stop()
        {
            if (_thread == null) return;
            try
            {
                if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception) { }
            try { _thread.Join(300); } catch (Exception) { }
            _thread = null;
            _threadId = 0;
        }
    }
}
