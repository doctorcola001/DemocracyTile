using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows;
using DemocracyCT.Services;
using Microsoft.Win32;

namespace DemocracyCT;

public partial class SettingsWindow : Window
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string NameInRun = "DemocracyTilePortable";
    private static string Command => $"\"{Environment.ProcessPath}\"";
    private readonly AppSettingsService _settings;
    private readonly bool _registered;
    private readonly ObservableCollection<ProgramRule> _rules = [];
    public bool ShowCareer { get; private set; }
    public event Action<double, double, double, double, double>? PreviewHud;

    private void Career_Click(object sender, RoutedEventArgs e)
    {
        ShowCareer = true;
        DialogResult = false;
    }

    private void Programs_Expanded(object sender, RoutedEventArgs e)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
                if (ProgramFilter.ImagePath(process.Id) is string path && IsExe(path)) paths.Add(path);
        }
        Programs.ItemsSource = paths.Select(p => new ProgramRule { Path = p }).OrderBy(r => r.Name).ToList();
        Programs.SelectedIndex = 0;
    }

    private void AddProgram_Click(object sender, RoutedEventArgs e)
    {
        if (Programs.SelectedItem is ProgramRule rule) AddPaths([rule.Path]);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "应用程序 (*.exe)|*.exe", Multiselect = true };
        if (dialog.ShowDialog(this) == true) AddPaths(dialog.FileNames);
    }

    private static bool IsExe(string path) => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path);
    private void AddPaths(string[] paths)
    {
        int previous = _rules.Count;
        foreach (var path in paths.Where(IsExe))
            if (!_rules.Any(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase)))
                _rules.Add(new ProgramRule { Path = System.IO.Path.GetFullPath(path) });
        RuleHint.Text = previous == _rules.Count ? "请选择尚未添加的 EXE 文件。" : "已添加。请为每个程序选择禁用条件，再保存。";
    }

    private void Exe_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }
    private void Exe_Drop(object sender, System.Windows.DragEventArgs e)
    {
        Exe_DragOver(sender, e);
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] paths) AddPaths(paths);
    }
    private void RemoveRule_Click(object sender, RoutedEventArgs e) => _rules.Remove((ProgramRule)((FrameworkElement)sender).DataContext);

    public SettingsWindow(AppSettingsService settings)
    {
        InitializeComponent();
        _settings = settings;
        foreach (var rule in settings.Data.Blocklist ?? []) _rules.Add(new ProgramRule { Path = rule.Path, Running = rule.Running });
        Rules.ItemsSource = _rules;
        Through.IsChecked = settings.Data.ClickThrough;
        Zoom.Value = settings.Data.HudScale * 100;
        Curve.Value = settings.Data.Curvature;
        Gray.Value = settings.Data.HudGray * 100;
        MaterialOpacity.Value = settings.Data.HudOpacity * 100;
        Frost.Value = settings.Data.HudFrost * 100;
        foreach (var slider in new[] { Zoom, Curve, Gray, MaterialOpacity, Frost })
            slider.ValueChanged += (_, _) => PreviewHud?.Invoke(Zoom.Value / 100, Curve.Value, Gray.Value / 100, MaterialOpacity.Value / 100, Frost.Value / 100);
        _trigger = settings.Data.Trigger;
        FinishRecording();
        Deactivated += (_, _) => FinishRecording();
        Wasd.IsChecked = settings.Data.GlobalWasd;
        Sound.IsChecked = settings.Data.Sound;
        PinWindow.IsChecked = settings.Data.AlwaysOnTop;
        KeepIcons.IsChecked = settings.Data.KeepIconsWhenCollapsed;
        using var key = Registry.CurrentUser.OpenSubKey(Run);
        _registered = string.Equals(key?.GetValue(NameInRun) as string, Command, StringComparison.OrdinalIgnoreCase);
        Startup.IsChecked = _registered;
    }

    private string _trigger;
    private bool _recording;

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        _recording = true;
        Trigger.Content = "请按键…";
    }

    private void FinishRecording()
    {
        _recording = false;
        Trigger.Content = _trigger;
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _trigger = "Ctrl";
        FinishRecording();
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!_recording) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key != Key.Escape)
        {
            if (!GlobalKeyboardHook.CanBind(key))
            {
                Trigger.Content = "请换一个键…";
                return;
            }
            _trigger = GlobalKeyboardHook.KeyName(key);
        }
        FinishRecording();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var data = _settings.Data;
        var old = (data.Trigger, data.GlobalWasd, data.Sound, data.AlwaysOnTop, data.ClickThrough, data.KeepIconsWhenCollapsed, data.HudScale, data.Curvature, data.Blocklist, data.HudGray, data.HudOpacity, data.HudFrost);
        try
        {
            if (Startup.IsChecked != _registered)
            {
                using var key = Registry.CurrentUser.CreateSubKey(Run);
                if (Startup.IsChecked == true) key.SetValue(NameInRun, Command);
                else key.DeleteValue(NameInRun, false);
            }
            data.Trigger = _trigger;
            data.GlobalWasd = Wasd.IsChecked == true;
            data.Sound = Sound.IsChecked == true;
            data.AlwaysOnTop = PinWindow.IsChecked == true;
            data.ClickThrough = Through.IsChecked == true;
            data.KeepIconsWhenCollapsed = KeepIcons.IsChecked == true;
            data.HudScale = Zoom.Value / 100;
            data.Curvature = Curve.Value;
            data.HudGray = Gray.Value / 100;
            data.HudOpacity = MaterialOpacity.Value / 100;
            data.HudFrost = Frost.Value / 100;
            data.Blocklist = _rules.ToList();
            _settings.Save();
            DialogResult = true;
        }
        catch (Exception ex)
        {
            (data.Trigger, data.GlobalWasd, data.Sound, data.AlwaysOnTop, data.ClickThrough, data.KeepIconsWhenCollapsed, data.HudScale, data.Curvature, data.Blocklist, data.HudGray, data.HudOpacity, data.HudFrost) = old;
            System.Windows.MessageBox.Show(this, ex.Message, "设置未完全保存");
        }
    }
}
