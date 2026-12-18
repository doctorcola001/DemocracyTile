using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DemocracyCT.Services;

public sealed class ProgramRule
{
    public string Path { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string Name => System.IO.Path.GetFileName(Path);
    public bool Running { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int Mode { get => Running ? 1 : 0; set { if (value >= 0) Running = value == 1; } }
}

public sealed class ProgramFilter : IDisposable
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int length);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private readonly ProgramRule[] _rules;
    private readonly System.Threading.Timer? _timer;
    private volatile bool _running;

    public ProgramFilter(IEnumerable<ProgramRule> rules)
    {
        _rules = rules.Where(r => r != null && !string.IsNullOrWhiteSpace(r.Path) && Path.IsPathFullyQualified(r.Path) && r.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (_rules.Any(r => r.Running))
        {
            Refresh();
            _timer = new System.Threading.Timer(_ => Refresh(), null, 500, 500);
        }
    }

    // Keep process enumeration off the low-level keyboard hook.
    private void Refresh()
    {
        foreach (var rule in _rules.Where(r => r.Running))
        {
            var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(rule.Path));
            try
            {
                if (!processes.Any(p => Matches(rule, ImagePath(p.Id)))) continue;
                _running = true;
                return;
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        _running = false;
    }

    public static string? ImagePath(int pid)
    {
        var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle == IntPtr.Zero) return null;
        try
        {
            int length = 1024;
            var path = new StringBuilder(length);
            return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    private static bool Matches(ProgramRule rule, string? path) => string.Equals(rule.Path, path, StringComparison.OrdinalIgnoreCase);
    public bool IsBlocked()
    {
        if (_rules.Length == 0) return false;
        if (_running) return true;
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        var path = ImagePath(pid);
        return _rules.Any(rule => Matches(rule, path));
    }

    public void Dispose() => _timer?.Dispose();
}
