using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DemocracyCT.Models;
using DemocracyCT.Services;

namespace DemocracyCT;

public partial class SequenceEditorWindow : Window
{
    private readonly List<(string Name, IReadOnlyList<StratagemDirection> Sequence)> _otherItems;
    private readonly SoundService _sound;
    private readonly ObservableCollection<ArrowStepViewModel> _arrows = new();

    public List<StratagemDirection> ResultSequence { get; private set; } = new();
    public int ResultCooldownSeconds { get; private set; }

    public SequenceEditorWindow(
        StratagemItemViewModel target,
        IEnumerable<StratagemItemViewModel> allItems,
        SoundService sound)
    {
        InitializeComponent();

        _sound = sound;
        _otherItems = allItems
            .Where(i => i.Id != target.Id)
            .Select(i => (i.DisplayName, (IReadOnlyList<StratagemDirection>)i.Sequence))
            .ToList();

        if (target.IsGroup) CooldownCheckBox.Visibility = Visibility.Collapsed;
        AppNameText.Text = target.DisplayName;
        PreviewArrows.ItemsSource = _arrows;

        foreach (var dir in target.Sequence)
        {
            _arrows.Add(new ArrowStepViewModel(dir));
        }

        if (target.CooldownSeconds > 0)
        {
            CooldownCheckBox.IsChecked = true;
            CooldownSecondsBox.Text = target.CooldownSeconds.ToString();
            CooldownConfigPanel.Visibility = Visibility.Visible;
        }
        else
        {
            CooldownCheckBox.IsChecked = false;
            CooldownSecondsBox.Text = "30";
            CooldownConfigPanel.Visibility = Visibility.Collapsed;
        }

        RefreshValidation();
    }

    private void AppendDirection(StratagemDirection dir)
    {
        if (_arrows.Count >= SequenceGenerator.MaxLength)
        {
            _sound.PlayError();
            ValidationText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xB8, 0x4D));
            ValidationText.Text = $"最多支持 {SequenceGenerator.MaxLength} 个键，可按 Backspace 删除后重新录入。";
            return;
        }

        _arrows.Add(new ArrowStepViewModel(dir));
        _sound.PlayStep(_arrows.Count - 1);
        RefreshValidation();
    }

    private void RemoveLast()
    {
        if (_arrows.Count > 0)
        {
            _arrows.RemoveAt(_arrows.Count - 1);
            RefreshValidation();
        }
    }

    private void RefreshValidation()
    {
        PlaceholderText.Visibility = _arrows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_arrows.Count == 0)
        {
            SaveBtn.IsEnabled = false;
            ValidationText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x98, 0xA3, 0xB3));
            ValidationText.Text = $"请录入 1～{SequenceGenerator.MaxLength} 个方向键。";
            return;
        }

        var candidate = _arrows.Select(a => a.Direction).ToList();
        string? conflictName = FindConflictName(candidate);

        if (conflictName != null)
        {
            SaveBtn.IsEnabled = false;
            ValidationText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x5C, 0x5C));
            ValidationText.Text = $"⚠ 与「{conflictName}」的序列存在前缀冲突，请调整后保存。";
            return;
        }

        SaveBtn.IsEnabled = true;
        ValidationText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x38, 0xE5, 0x7A));
        ValidationText.Text = $"✓ 序列有效（{_arrows.Count}/{SequenceGenerator.MaxLength} 键），按 Enter 或点击保存生效。";
    }

    private string? FindConflictName(IReadOnlyList<StratagemDirection> candidate)
    {
        foreach (var (name, seq) in _otherItems)
        {
            if (SequenceGenerator.HasPrefixConflict(candidate, new[] { seq }))
            {
                return name;
            }
        }
        return null;
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // 当光标在冷却秒数输入框里时，允许正常数字输入与退格，只拦截 Enter / Escape
        if (CooldownSecondsBox.IsKeyboardFocusWithin)
        {
            if (e.Key == Key.Enter && SaveBtn.IsEnabled)
            {
                ConfirmSave();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
                e.Handled = true;
            }
            return;
        }

        switch (e.Key)
        {
            case Key.Up:
            case Key.W:
                AppendDirection(StratagemDirection.Up);
                e.Handled = true;
                break;
            case Key.Down:
            case Key.S:
                AppendDirection(StratagemDirection.Down);
                e.Handled = true;
                break;
            case Key.Left:
            case Key.A:
                AppendDirection(StratagemDirection.Left);
                e.Handled = true;
                break;
            case Key.Right:
            case Key.D:
                AppendDirection(StratagemDirection.Right);
                e.Handled = true;
                break;
            case Key.Back:
                RemoveLast();
                e.Handled = true;
                break;
            case Key.Delete:
                _arrows.Clear();
                RefreshValidation();
                e.Handled = true;
                break;
            case Key.Enter:
                if (SaveBtn.IsEnabled)
                {
                    ConfirmSave();
                }
                e.Handled = true;
                break;
            case Key.Escape:
                DialogResult = false;
                Close();
                e.Handled = true;
                break;
        }
    }

    private void DirBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn &&
            btn.Tag is string tag &&
            Enum.TryParse<StratagemDirection>(tag, out var dir))
        {
            AppendDirection(dir);
        }
    }

    private void BackspaceBtn_Click(object sender, RoutedEventArgs e) => RemoveLast();

    private void ClearBtn_Click(object sender, RoutedEventArgs e)
    {
        _arrows.Clear();
        RefreshValidation();
    }

    private void RandomBtn_Click(object sender, RoutedEventArgs e)
    {
        var seq = SequenceGenerator.Generate(_otherItems.Select(o => o.Sequence));
        _arrows.Clear();
        foreach (var d in seq)
        {
            _arrows.Add(new ArrowStepViewModel(d));
        }
        _sound.PlayStep(0);
        RefreshValidation();
    }

    private void CooldownCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (CooldownConfigPanel == null) return;
        CooldownConfigPanel.Visibility = CooldownCheckBox.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void CooldownSecondsBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (CooldownSecondsBox == null) return;
        string digits = new string(CooldownSecondsBox.Text.Where(char.IsDigit).ToArray());
        if (digits != CooldownSecondsBox.Text)
        {
            CooldownSecondsBox.Text = digits;
            CooldownSecondsBox.CaretIndex = digits.Length;
            return;
        }

        if (int.TryParse(digits, out int val) && val > 300)
        {
            CooldownSecondsBox.Text = "300";
            CooldownSecondsBox.CaretIndex = 3;
        }
    }

    private void CooldownPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
        {
            CooldownCheckBox.IsChecked = true;
            CooldownSecondsBox.Text = tag;
        }
    }

    private void SaveBtn_Click(object sender, RoutedEventArgs e) => ConfirmSave();

    private void ConfirmSave()
    {
        if (!SaveBtn.IsEnabled) return;
        ResultSequence = _arrows.Select(a => a.Direction).ToList();

        if (CooldownCheckBox.IsChecked == true && int.TryParse(CooldownSecondsBox.Text, out int secs))
        {
            ResultCooldownSeconds = Math.Clamp(secs, 1, 300);
        }
        else
        {
            ResultCooldownSeconds = 0;
        }

        DialogResult = true;
        Close();
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}
