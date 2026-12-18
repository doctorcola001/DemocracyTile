using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DemocracyCT;
using DemocracyCT.Models;
using DemocracyCT.Services;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using MenuItem = System.Windows.Controls.MenuItem;
using D = DemocracyCT.Models.StratagemDirection;
using V = DemocracyCT.Models.StratagemItemViewModel;

class Verify
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static List<string> Results = [];
    static void Check(bool ok, string name) { if (!ok) throw new Exception(name); Results.Add("PASS " + name); }
    static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    static void FinishAnimations()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame); Pump();
    }
    static object Field(object obj, string name) => obj.GetType().GetField(name, Private)!.GetValue(obj)!;
    static object Invoke(object obj, string name, params object[] values) => obj.GetType().GetMethod(name, Private)!.Invoke(obj, values)!;
    static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
    static void Render(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(element);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path); encoder.Save(file);
    }

    [STAThread] static int Main(string[] args)
    {
        string output = args[0]; Directory.CreateDirectory(output);
        try
        {
            Run(output, args.Contains("--preview"));
            File.WriteAllLines(Path.Combine(output, "checks.txt"), Results);
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(output, "checks.txt"), string.Join("\n", Results) + "\nFAIL " + error);
            return 1;
        }
    }

    static void Run(string output, bool preview)
    {
        var settings = new AppSettingsService();
        settings.Data.HasSeenWelcomeGuide = true; settings.Data.Sound = false; settings.Save();
        var vault = new VaultService();
        StratagemRecord Row(string name, D direction, string group = null) => new()
        {
            DisplayName = name, GroupId = group, OriginalPath = "Z:\\missing-test-" + name + ".exe",
            Sequence = [direction, D.Down, D.Up, D.Right]
        };
        var group = Row("常用软件", D.Up); group.IsGroup = true; group.OriginalPath = "";
        var first = Row("浏览器", D.Left, group.Id); var second = Row("编辑器", D.Right, group.Id);
        vault.SaveRecords([group, first, second, Row("资源管理器", D.Left), Row("音乐播放器", D.Right)]);
        var app = new App(); app.InitializeComponent(); app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var hud = new MainWindow(); hud.Show(); Pump();
        var items = (IEnumerable<V>)Field(hud, "_items"); var card = items.Single(i => i.Id == first.Id);
        var list = (ItemsControl)hud.FindName("StratagemList");
        ((GlobalKeyboardHook)Field(hud, "_keyboardHook")).Dispose();
        Check(!hud.Topmost && list.Items.Count == 3, "default unpinned and groups collapsed");
        var viewport = (FrameworkElement)hud.FindName("PanelViewport");
        Check(viewport.Visibility == Visibility.Collapsed, "application panel starts collapsed");
        typeof(MainWindow).GetField("_panelManuallyExpanded", Private)!.SetValue(hud, true);
        Invoke(hud, "UpdatePanelVisibility"); Pump();
        Check(viewport.Visibility == Visibility.Visible, "manual title expansion opens application panel");
        FinishAnimations();
        Check(viewport.ActualHeight > 0 && ((FrameworkElement)hud.FindName("PanelMotion")).Opacity == 1 &&
            Math.Abs(((TranslateTransform)hud.FindName("PanelSlide")).X) < .01, "expanded panel ends visible at its resting position");
        Check(((SolidColorBrush)hud.Background).Color.A == 0 && hud.Clip == null,
            "window itself stays transparent and has no custom WPF clip");
        var vmGroup = items.Single(i => i.Id == group.Id);
        Invoke(hud, "ExpandGroup_Click", new Button { DataContext = vmGroup }, new RoutedEventArgs());
        Pump(); Check(list.Items.Count == 5, "expand group");
        var edit = Descendants<Button>(list).Single(b => b.Name == "EditCode" && b.DataContext == card);
        bool clicked = false;
        hud.Dispatcher.BeginInvoke(() =>
        {
            var editor = app.Windows.OfType<SequenceEditorWindow>().Single();
            var arrows = (System.Collections.ObjectModel.ObservableCollection<ArrowStepViewModel>)Field(editor, "_arrows");
            arrows.Clear(); arrows.Add(new ArrowStepViewModel(D.Down)); arrows.Add(new ArrowStepViewModel(D.Up));
            Invoke(editor, "RefreshValidation");
            clicked = ((Button)editor.FindName("SaveBtn")).IsEnabled;
            Invoke(editor, "ConfirmSave");
        });
        edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
        Check(clicked && vault.LoadRecords().Single(i => i.Id == first.Id).Sequence.SequenceEqual(new[] { D.Down, D.Up }), "grouped member edit button persists command");
        var border = Descendants<Border>(list).Single(b => b.Name == "ItemCard" && b.DataContext == card);
        border.ContextMenu.PlacementTarget = border;
        Invoke(hud, "CardMenu_Opened", border.ContextMenu, new RoutedEventArgs());
        var menuItem = border.ContextMenu.Items.OfType<MenuItem>().Single(m => (string)m.Header == "编辑战略配备命令");
        Check(ReferenceEquals(typeof(MainWindow).GetMethod("GetItemFromMenu", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [menuItem]), card), "member context menu resolves target");
        Invoke(hud, "ApplyHudAppearance", 1d, 0d, .2d, .8d, .5d); Pump(); Render((FrameworkElement)hud.Content, Path.Combine(output, "hud-flat.png"));
        double width = hud.ActualWidth;
        Invoke(hud, "ApplyHudAppearance", 1.5d, 0d, .2d, .8d, .5d); Pump();
        Check(Math.Abs(hud.ActualWidth / width - 1.5) < .02, "whole HUD scales together");
        Invoke(hud, "ApplyHudAppearance", 1d, 1d, .2d, .8d, .5d); Pump();
        Check(((SkewTransform)hud.FindName("PanelCurve")).AngleY == 8, "curvature preview");
        Render((FrameworkElement)hud.Content, Path.Combine(output, "hud-curved.png"));
        Invoke(hud, "ApplyHudAppearance", 1d, 0d, .2d, .8d, .5d); Pump();
        var dialog = new SettingsWindow(settings); dialog.Show(); Pump();
        Render(dialog, Path.Combine(output, "settings.png"));
        Invoke(dialog, "AddPaths", new object[] { new[] { Environment.ProcessPath!, Environment.ProcessPath! } });
        var rules = (System.Collections.ObjectModel.ObservableCollection<ProgramRule>)Field(dialog, "_rules");
        Check(rules.Count == 1, "blacklist EXE add deduplicates");
        var filter = new ProgramFilter([new ProgramRule { Path = Environment.ProcessPath!, Running = true }]);
        Check(filter.IsBlocked(), "running rule blocks process without requiring focus"); filter.Dispose();
        using var foreground = new ProgramFilter([new ProgramRule { Path = Environment.ProcessPath!, Running = false }]);
        dialog.Activate(); Pump();
        GetWindowThreadProcessId(GetForegroundWindow(), out var foregroundId);
        string foregroundPath = ProgramFilter.ImagePath(foregroundId);
        Check(foregroundPath != null, "foreground executable can be identified");
        using var actualForeground = new ProgramFilter([new ProgramRule { Path = foregroundPath, Running = false }]);
        Check(actualForeground.IsBlocked(), "focused rule blocks foreground executable");
        Check(string.Equals(foregroundPath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) == foreground.IsBlocked(), "focused rule ignores other running programs");
        using var absent = new ProgramFilter([new ProgramRule { Path = "Z:\\missing-test-no-process.exe", Running = true }]);
        Check(!absent.IsBlocked(), "absent process does not block");
        bool blocked = true; int active = 0; int directions = 0; int cancellations = 0;
        using var hook = new GlobalKeyboardHook(_ => true, () => true) { IsBlocked = () => blocked };
        hook.CtrlStateChanged += state => { if (state) active++; };
        hook.DirectionPressed += _ => directions++;
        hook.Cancelled += () => cancellations++;
        IntPtr buffer = Marshal.AllocHGlobal(32);
        try
        {
            IntPtr Key(int vk, bool down)
            {
                for (int i = 0; i < 32; i += 4) Marshal.WriteInt32(buffer, i, 0);
                Marshal.WriteInt32(buffer, vk);
                return (IntPtr)Invoke(hook, "HookCallback", 0, new IntPtr(down ? 0x100 : 0x101), buffer);
            }
            Key(0xA2, true); var handled = Key(0x26, true); Key(0xA2, false);
            Check(active == 0 && directions == 0 && handled == IntPtr.Zero, "blocked hook does not activate or intercept arrows");
            hook.SetTrigger("PageUp");
            blocked = false;
            Check(Key(0x21, true) == (IntPtr)1, "PageUp trigger press is intercepted");
            Check(Key(0x21, true) == (IntPtr)1, "PageUp repeat is intercepted");
            Check(Key(0x26, true) == (IntPtr)1 && directions == 1, "direction input survives a swallowed PageUp trigger");
            Key(0x26, false);
            Check(Key(0x21, false) == (IntPtr)1, "PageUp release is intercepted");
            directions = 0;
            blocked = true;
            Check(Key(0x21, true) == IntPtr.Zero && Key(0x21, false) == IntPtr.Zero, "blocked PageUp remains available to foreground application");
            hook.SetTrigger("Ctrl");
            blocked = false;
            Key(0xA2, true); Key(0xA3, true); Key(0xA2, false);
            Check((bool)Field(hook, "_isCtrlActive"), "remaining Ctrl keeps the call held after other Ctrl releases");
            Key(0xA3, false);
            Check(!(bool)Field(hook, "_isCtrlActive"), "call ends after both Ctrl keys release");
            active = 0;
            blocked = false; Key(0xA2, true); Check(active == 1, "unblocked trigger activates");
            blocked = true; hook.CheckSuppression(); Key(0xA2, false);
            Check(cancellations == 1 && directions == 0, "new block cancels without deploy on release");
        }
        finally { Marshal.FreeHGlobal(buffer); }
        dialog.Close();
        Invoke(hud, "OnCtrlStateChanged", true); Pump();
        foreach (var d in vmGroup.Sequence) { Invoke(hud, "OnDirectionPressed", d); Pump(); }
        var visible = (System.Windows.Controls.ItemsControl)hud.FindName("StratagemList");
        Check(visible.Items.Cast<V>().Contains(vmGroup) && visible.Items.Cast<V>().All(i => i == vmGroup || i.GroupId == vmGroup.Id), "selected collection keeps its heading and members only");
        foreach (var d in card.Sequence) { Invoke(hud, "OnDirectionPressed", d); Pump(); }
        Check(visible.Items.Cast<V>().SequenceEqual(new[] { vmGroup, card }), "armed member hides unrelated collection members");
        Check(ReferenceEquals(Field(hud, "_armedStratagem"), card), "two-stage call after member edit");
        Invoke(hud, "CancelCall"); Pump();
        Check(Field(hud, "_armedStratagem") == null, "cancel discards armed card");
        Check(((FrameworkElement)hud.FindName("CtrlBanner")).Visibility == Visibility.Collapsed, "call has no bottom input prompt");
        FinishAnimations();
        Check(viewport.Visibility == Visibility.Collapsed, "panel collapses after its slide-out animation");
        foreach (bool open in new[] { true, false, true })
        {
            typeof(MainWindow).GetField("_panelManuallyExpanded", Private)!.SetValue(hud, open);
            Invoke(hud, "UpdatePanelVisibility");
        }
        FinishAnimations();
        Check(viewport.Visibility == Visibility.Visible && ((FrameworkElement)hud.FindName("PanelMotion")).Opacity == 1,
            "rapid reopen is not hidden by an obsolete close animation");
        if (preview)
        {
            var close = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
            close.Tick += (_, _) => { close.Stop(); hud.Close(); app.Shutdown(); }; close.Start();
            hud.ShowInTaskbar = true;
            var handle = new System.Windows.Interop.WindowInteropHelper(hud).Handle;
            SetWindowLong(handle, -20, GetWindowLong(handle, -20) & ~0x80);
            hud.Activate();
            Dispatcher.Run();
        }
        else { hud.Close(); app.Shutdown(); }
    }
}
