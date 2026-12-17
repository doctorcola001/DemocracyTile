using System.Diagnostics;
using System.Runtime.InteropServices;
using DemocracyCT.Models;

namespace DemocracyCT.Services;

/// <summary>
/// 全局底层键盘钩子（WH_KEYBOARD_LL）：
/// - 按下任意 Ctrl 立即进入战略配备呼叫状态；
/// - 方向键（↑↓←→）在按住 Ctrl 时全局生效并拦截；
/// - WASD 仅在按住 Ctrl 且磁贴获得焦点时生效并拦截，避免与浏览器/编辑器的 Ctrl+W/A/S/D 冲突。
/// </summary>
public sealed class GlobalKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const int VK_CONTROL = 0x11;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;

    private const int VK_LEFT = 0x25;
    private const int VK_UP = 0x26;
    private const int VK_RIGHT = 0x27;
    private const int VK_DOWN = 0x28;

    private const int VK_W = 0x57;
    private const int VK_A = 0x41;
    private const int VK_S = 0x53;
    private const int VK_D = 0x44;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private readonly LowLevelKeyboardProc _proc;
    private readonly Func<long, bool> _canUseWasd;
    private readonly Func<bool> _hasStratagems;
    private readonly HashSet<int> _heldKeys = new();

    private IntPtr _hookId = IntPtr.Zero;
    private bool _leftCtrlDown;
    private bool _rightCtrlDown;
    private bool _isCtrlActive;
    private long _ctrlDownTick;

    public event Action<bool>? CtrlStateChanged;
    public event Action<StratagemDirection>? DirectionPressed;

    public GlobalKeyboardHook(Func<long, bool> canUseWasd, Func<bool> hasStratagems)
    {
        _canUseWasd = canUseWasd;
        _hasStratagems = hasStratagems;
        _proc = HookCallback;
    }

    public void Start()
    {
        if (_hookId != IntPtr.Zero)
        {
            return;
        }

        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(curModule?.ModuleName), 0);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            bool isKeyDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            bool isKeyUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;

            if (isKeyDown || isKeyUp)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                int vk = (int)info.vkCode;

                if (vk == VK_LCONTROL || vk == VK_RCONTROL)
                {
                    if (vk == VK_LCONTROL) _leftCtrlDown = isKeyDown;
                    if (vk == VK_RCONTROL) _rightCtrlDown = isKeyDown;

                    UpdateCtrlState(_leftCtrlDown || _rightCtrlDown);
                    return CallNextHookEx(_hookId, nCode, wParam, lParam);
                }

                // 防止切到管理员窗口漏掉 KeyUp 导致状态卡死
                if (_isCtrlActive && (GetAsyncKeyState(VK_CONTROL) & 0x8000) == 0)
                {
                    _leftCtrlDown = false;
                    _rightCtrlDown = false;
                    UpdateCtrlState(false);
                }

                if (isKeyUp)
                {
                    _heldKeys.Remove(vk);
                }

                if (_isCtrlActive && _hasStratagems())
                {
                    bool isArrowKey = vk is VK_UP or VK_DOWN or VK_LEFT or VK_RIGHT;
                    bool isWasdKey = vk is VK_W or VK_A or VK_S or VK_D;
                    long ctrlHeldMs = Environment.TickCount64 - _ctrlDownTick;

                    if (isArrowKey || (isWasdKey && _canUseWasd(ctrlHeldMs)))
                    {
                        if (isKeyDown)
                        {
                            // 过滤长按连发，确保单次按下只输入一个箭头
                            if (_heldKeys.Add(vk))
                            {
                                var dir = MapDirection(vk);
                                if (dir.HasValue)
                                {
                                    DirectionPressed?.Invoke(dir.Value);
                                }
                            }
                        }

                        // 拦截按键，防止传递给底层应用
                        return (IntPtr)1;
                    }
                }
            }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private void UpdateCtrlState(bool active)
    {
        if (_isCtrlActive == active)
        {
            return;
        }

        _isCtrlActive = active;
        if (active)
        {
            _ctrlDownTick = Environment.TickCount64;
        }
        else
        {
            _heldKeys.Clear();
        }
        CtrlStateChanged?.Invoke(active);
    }

    private static StratagemDirection? MapDirection(int vk) => vk switch
    {
        VK_UP or VK_W => StratagemDirection.Up,
        VK_DOWN or VK_S => StratagemDirection.Down,
        VK_LEFT or VK_A => StratagemDirection.Left,
        VK_RIGHT or VK_D => StratagemDirection.Right,
        _ => null
    };

    public void Dispose()
    {
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }
}
