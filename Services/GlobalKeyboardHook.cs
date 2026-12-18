using System.Windows.Input;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DemocracyCT.Models;

namespace DemocracyCT.Services;

public sealed class GlobalKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private static readonly Dictionary<string, Key> ModifierNames = new()
    {
        ["左 Ctrl"] = Key.LeftCtrl, ["右 Ctrl"] = Key.RightCtrl,
        ["左 Shift"] = Key.LeftShift, ["右 Shift"] = Key.RightShift,
        ["左 Alt"] = Key.LeftAlt, ["右 Alt"] = Key.RightAlt
    };

    public static string KeyName(Key key) => ModifierNames.FirstOrDefault(pair => pair.Value == key).Key ?? key.ToString();

    public static bool CanBind(Key key) => key is not (Key.Escape or Key.System or Key.ImeProcessed or Key.DeadCharProcessed)
        && KeyInterop.VirtualKeyFromKey(key) is > 6 and < 255 and not (VK_LEFT or VK_UP or VK_RIGHT or VK_DOWN or VK_W or VK_A or VK_S or VK_D);

    private int[] _triggers = [0xA2, 0xA3];
    public string SetTrigger(string? name)
    {
        if (name != null && (ModifierNames.TryGetValue(name, out var key) || Enum.TryParse(name, out key))
            && Enum.IsDefined(key) && CanBind(key))
        {
            _triggers = [KeyInterop.VirtualKeyFromKey(key)];
            return KeyName(key);
        }
        _triggers = [0xA2, 0xA3];
        return "Ctrl";
    }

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

    private readonly LowLevelKeyboardProc _proc;
    private readonly Func<long, bool> _canUseWasd;
    private readonly Func<bool> _hasStratagems;
    private readonly HashSet<int> _heldKeys = new();

    private IntPtr _hookId = IntPtr.Zero;
    private bool _isCtrlActive;
    private bool _suppressed;
    private readonly HashSet<int> _capturedTriggers = new();
    private readonly HashSet<int> _downTriggers = new();
    public Func<bool> IsBlocked { get; set; } = () => false;
    public event Action? Cancelled;

    public void CheckSuppression()
    {
        if (!_isCtrlActive || !IsBlocked()) return;
        _suppressed = true;
        _isCtrlActive = false;
        _heldKeys.Clear();
        Cancelled?.Invoke();
    }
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

                CheckSuppression();
                if (_triggers.Contains(vk) || _capturedTriggers.Contains(vk))
                {
                    // Swallowed keys do not have a usable asynchronous key state.
                    // Track physical down/up events, including both default Ctrl keys.
                    if (isKeyDown) _downTriggers.Add(vk);
                    else _downTriggers.Remove(vk);
                    bool down = _downTriggers.Overlaps(_triggers);
                    if (!down) _suppressed = false;
                    else if (!_isCtrlActive && !_suppressed) _suppressed = IsBlocked();
                    bool captured = _capturedTriggers.Contains(vk);
                    if (isKeyDown && !_suppressed)
                    {
                        _capturedTriggers.Add(vk);
                        captured = true;
                    }
                    if (isKeyUp) _capturedTriggers.Remove(vk);
                    UpdateCtrlState(down && !_suppressed);
                    // Consume the entire summoned key press, including repeat and release.
                    // Blacklisted/settings key presses still pass through unchanged.
                    return captured ? (IntPtr)1 : CallNextHookEx(_hookId, nCode, wParam, lParam);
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
