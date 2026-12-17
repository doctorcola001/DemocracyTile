using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DemocracyCT.Services;

/// <summary>
/// 通过 Win32 SysListView32 接口读取并还原 Windows 桌面图标的精确像素坐标 (X, Y)，
/// 支持 Wallpaper Engine / WorkerW 桌面层级以及多显示器负坐标（LVM_SETITEMPOSITION32）。
/// </summary>
public static class DesktopIconPositionService
{
    private const uint PROCESS_VM_OPERATION = 0x0008;
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_VM_WRITE = 0x0020;
    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RESERVE = 0x2000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint PAGE_READWRITE = 0x04;

    private const uint LVM_FIRST = 0x1000;
    private const uint LVM_GETITEMCOUNT = LVM_FIRST + 4;
    private const uint LVM_GETITEMPOSITION = LVM_FIRST + 16;
    private const uint LVM_SETITEMPOSITION32 = LVM_FIRST + 49;
    private const uint LVM_GETITEMTEXTW = LVM_FIRST + 115;
    private const uint LVIF_TEXT = 0x0001;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LVITEM64
    {
        public uint mask;
        public int iItem;
        public int iSubItem;
        public uint state;
        public uint stateMask;
        public IntPtr pszText;
        public int cchTextMax;
        public int iImage;
        public IntPtr lParam;
        public int iIndent;
        public int iGroupId;
        public uint cColumns;
        public IntPtr puColumns;
        public IntPtr piColFmt;
        public int iGroup;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, uint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, uint dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int nSize, out IntPtr lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int nSize, out IntPtr lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// 在隐藏/移走桌面快捷方式前调用：获取该图标在桌面上的原始坐标。
    /// </summary>
    public static bool TryCapturePosition(string filePath, out int x, out int y)
    {
        x = 0;
        y = 0;

        if (!IsDesktopFile(filePath))
        {
            return false;
        }

        var names = BuildCandidateIconNames(filePath);
        return TryFindAndOperate(names, setPosition: false, ref x, ref y);
    }

    /// <summary>
    /// 在取消隐藏/归还桌面快捷方式后调用：等待 Explorer 重新加载该图标并精准放回原坐标，
    /// 并在 160ms 后复核一次，防止 Windows Explorer 延迟网格重排把图标又挪走。
    /// </summary>
    public static bool TryRestorePosition(string filePath, int x, int y, int maxWaitMs = 1500)
    {
        var names = BuildCandidateIconNames(filePath);
        long deadline = Environment.TickCount64 + maxWaitMs;
        bool appliedOnce = false;

        while (Environment.TickCount64 <= deadline)
        {
            int tx = x;
            int ty = y;
            if (TryFindAndOperate(names, setPosition: true, ref tx, ref ty))
            {
                appliedOnce = true;
                break;
            }
            Thread.Sleep(70);
        }

        if (!appliedOnce)
        {
            return false;
        }

        // 等待 Explorer 内部布局稳定后再复核一次坐标，若被挪动则再次归位
        Thread.Sleep(160);
        int curX = 0, curY = 0;
        if (TryFindAndOperate(names, setPosition: false, ref curX, ref curY))
        {
            if (Math.Abs(curX - x) > 8 || Math.Abs(curY - y) > 8)
            {
                int fx = x, fy = y;
                TryFindAndOperate(names, setPosition: true, ref fx, ref fy);
            }
        }

        return true;
    }

    private static bool IsDesktopFile(string filePath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (string.IsNullOrEmpty(dir)) return false;

        string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string publicDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

        return string.Equals(dir, userDesktop, StringComparison.OrdinalIgnoreCase)
               || string.Equals(dir, publicDesktop, StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> BuildCandidateIconNames(string filePath)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string fileName = Path.GetFileName(filePath);
        string nameNoExt = Path.GetFileNameWithoutExtension(filePath);
        if (!string.IsNullOrWhiteSpace(nameNoExt)) set.Add(nameNoExt);
        if (!string.IsNullOrWhiteSpace(fileName)) set.Add(fileName);
        return set;
    }

    private static IntPtr GetDesktopListViewHandle()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            IntPtr defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
            {
                IntPtr lv = FindWindowEx(defView, IntPtr.Zero, "SysListView32", "FolderView");
                if (lv != IntPtr.Zero) return lv;
            }
        }

        IntPtr foundLv = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            IntPtr defView = FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
            {
                IntPtr lv = FindWindowEx(defView, IntPtr.Zero, "SysListView32", "FolderView");
                if (lv != IntPtr.Zero)
                {
                    foundLv = lv;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);

        return foundLv;
    }

    private static bool TryFindAndOperate(HashSet<string> targetNames, bool setPosition, ref int x, ref int y)
    {
        IntPtr listView = GetDesktopListViewHandle();
        if (listView == IntPtr.Zero) return false;

        int itemCount = (int)SendMessage(listView, LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero);
        if (itemCount <= 0) return false;

        GetWindowThreadProcessId(listView, out uint explorerPid);
        if (explorerPid == 0) return false;

        IntPtr hProcess = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, explorerPid);
        if (hProcess == IntPtr.Zero) return false;

        const int maxChars = 260;
        int lvItemSize = Marshal.SizeOf<LVITEM64>();
        int textBytes = maxChars * 2;
        int pointSize = Marshal.SizeOf<POINT>();
        uint totalBytes = (uint)(lvItemSize + textBytes + pointSize);

        IntPtr remoteMem = VirtualAllocEx(hProcess, IntPtr.Zero, totalBytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (remoteMem == IntPtr.Zero)
        {
            CloseHandle(hProcess);
            return false;
        }

        try
        {
            IntPtr remoteLvItem = remoteMem;
            IntPtr remoteText = IntPtr.Add(remoteMem, lvItemSize);
            IntPtr remotePoint = IntPtr.Add(remoteText, textBytes);

            byte[] textBuffer = new byte[textBytes];
            byte[] pointBuffer = new byte[pointSize];

            for (int i = 0; i < itemCount; i++)
            {
                var lvItem = new LVITEM64
                {
                    mask = LVIF_TEXT,
                    iItem = i,
                    iSubItem = 0,
                    pszText = remoteText,
                    cchTextMax = maxChars
                };

                byte[] lvBytes = StructToBytes(lvItem);
                if (!WriteProcessMemory(hProcess, remoteLvItem, lvBytes, lvBytes.Length, out _))
                {
                    continue;
                }

                int charsCopied = (int)SendMessage(listView, LVM_GETITEMTEXTW, (IntPtr)i, remoteLvItem);
                if (charsCopied <= 0) continue;

                if (!ReadProcessMemory(hProcess, remoteText, textBuffer, Math.Min(charsCopied * 2, textBytes), out _))
                {
                    continue;
                }

                string iconTitle = Encoding.Unicode.GetString(textBuffer, 0, Math.Min(charsCopied * 2, textBytes)).TrimEnd('\0');
                if (!targetNames.Contains(iconTitle))
                {
                    continue;
                }

                if (!setPosition)
                {
                    // 读取原始位置
                    SendMessage(listView, LVM_GETITEMPOSITION, (IntPtr)i, remotePoint);
                    if (ReadProcessMemory(hProcess, remotePoint, pointBuffer, pointSize, out _))
                    {
                        var pt = BytesToStruct<POINT>(pointBuffer);
                        x = pt.X;
                        y = pt.Y;
                        return true;
                    }
                    return false;
                }
                else
                {
                    // 还原原始位置（LVM_SETITEMPOSITION32 支持副屏负坐标）
                    var pt = new POINT { X = x, Y = y };
                    byte[] ptBytes = StructToBytes(pt);
                    if (WriteProcessMemory(hProcess, remotePoint, ptBytes, ptBytes.Length, out _))
                    {
                        SendMessage(listView, LVM_SETITEMPOSITION32, (IntPtr)i, remotePoint);
                        return true;
                    }
                    return false;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            VirtualFreeEx(hProcess, remoteMem, 0, MEM_RELEASE);
            CloseHandle(hProcess);
        }
    }

    private static byte[] StructToBytes<T>(T value) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        byte[] bytes = new byte[size];
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(value, ptr, false);
            Marshal.Copy(ptr, bytes, 0, size);
            return bytes;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static T BytesToStruct<T>(byte[] bytes) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(bytes, 0, ptr, size);
            return Marshal.PtrToStructure<T>(ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
