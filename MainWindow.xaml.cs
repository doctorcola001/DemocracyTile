using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DemocracyCT.Models;
using DemocracyCT.Services;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace DemocracyCT;

public partial class MainWindow : Window
{
    private readonly VaultService _vault = new();
    private readonly SoundService _sound = new();
    private readonly CareerStatsService _careerStats = new();
    private readonly AppSettingsService _settings = new();
    private readonly ObservableCollection<StratagemItemViewModel> _items = new();
    private readonly List<StratagemDirection> _inputBuffer = new();
    private readonly Stopwatch _comboStopwatch = new();
    private readonly DispatcherTimer _cooldownTimer = new();
    private long _lastCooldownTickMs;

    private GlobalKeyboardHook? _keyboardHook;
    private ProgramFilter? _programFilter;
    private readonly DispatcherTimer _suppressionTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayClickThroughItem;
    private DeployToastWindow? _activeToast;
    private CareerBoardWindow? _careerBoard;

    private bool _isCtrlActive;
    private bool _isClickThrough;
    private bool _isWindowFocused;
    private bool _isMinimizedToTray;
    private bool _hasShownMinimizeTip;
    private int _autoHideVersion;
    private bool _isClosing;
    private bool _isRestoringAsync;
    private bool _restoreCompleted;
    private bool _isEditingSequence;
    private bool _globalWasdLocked;
    private long _lastDeployTick;
    private StratagemItemViewModel? _armedStratagem;
    private double? _armedElapsedSeconds;

    public MainWindow()
    {
        InitializeComponent();

        // 默认停靠在屏幕左上角（经典游戏 HUD 位置）
        Left = 24;
        Top = 24;

        LoadPersistedItems();

        Loaded += MainWindow_Loaded;
        Activated += (_, _) =>
        {
            _isWindowFocused = true;
            UpdateBannerVisual();
        };
        Deactivated += (_, _) =>
        {
            _isWindowFocused = false;
            UpdateBannerVisual();
        };

        SystemEvents.SessionEnding += OnSessionEnding;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        WindowHelper.ConfigureAsHudToolWindow(this);
        if (_settings.Data is { WindowX: int x, WindowY: int y }) WindowHelper.RestorePosition(this, x, y);
        SetupTrayIcon();

        _keyboardHook = new GlobalKeyboardHook(
            canUseWasd: CanUseWasd,
            hasStratagems: () => !_isEditingSequence && !_isRestoringAsync && _items.Count > 0);
        _keyboardHook.IsBlocked = () => _isEditingSequence || (_programFilter?.IsBlocked() ?? false);
        _keyboardHook.Cancelled += CancelCall;
        _suppressionTimer.Tick += (_, _) => _keyboardHook?.CheckSuppression();
        _suppressionTimer.Start();
        _keyboardHook.CtrlStateChanged += OnCtrlStateChanged;
        _keyboardHook.DirectionPressed += OnDirectionPressed;
        ApplySettings();
        _keyboardHook.Start();

        _cooldownTimer.Interval = TimeSpan.FromMilliseconds(33);
        _cooldownTimer.Tick += CooldownTimer_Tick;

        // 首次启动弹出功能介绍
        if (!_settings.Data.HasSeenWelcomeGuide)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => ShowWelcomeGuide(isManualOpen: false));
        }
    }

    private void CooldownTimer_Tick(object? sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        double delta = _lastCooldownTickMs > 0 ? (now - _lastCooldownTickMs) / 1000.0 : 0.033;
        _lastCooldownTickMs = now;

        bool anyCooling = false;
        bool shouldPlaySoftTick = false;

        foreach (var item in _items)
        {
            if (item.IsOnCooldown)
            {
                if (item.TickCooldown(delta))
                {
                    shouldPlaySoftTick = true;
                }
                if (item.IsOnCooldown)
                {
                    anyCooling = true;
                }
                else
                {
                    // 冷却结束恢复可用状态
                    item.UpdateMatchState(_inputBuffer, _isCtrlActive && item.GroupId == _activeGroup?.Id);
                }
            }
        }

        if (shouldPlaySoftTick)
        {
            _sound.PlayCooldownTick();
        }

        if (!anyCooling)
        {
            _cooldownTimer.Stop();
            _lastCooldownTickMs = 0;
        }
    }

    private void EnsureCooldownTimerRunning()
    {
        if (!_cooldownTimer.IsEnabled)
        {
            _lastCooldownTickMs = Environment.TickCount64;
            _cooldownTimer.Start();
        }
    }

    private void ShowWelcomeGuide(bool isManualOpen)
    {
        _isEditingSequence = true;
        try
        {
            var guide = new WelcomeGuideWindow(isManualOpen);
            guide.ShowDialog();
            if (!isManualOpen && guide.DontShowAgain)
            {
                try { _settings.MarkWelcomeGuideSeen(); }
                catch (Exception ex) { ShowTemporaryBanner(ex.Message, true); }
            }
        }
        finally
        {
            _isEditingSequence = false;
        }
    }

    private bool CanUseWasd(long ctrlHeldMs)
    {
        if (_activeGroup != null || _isWindowFocused || _globalWasdLocked || _inputBuffer.Count > 0)
        {
            return true;
        }

        // 刚投放完应用后的 8 秒连搓窗口期内，无视焦点 0ms 接管 WASD
        if (_lastDeployTick > 0 && (Environment.TickCount64 - _lastDeployTick) <= 8000)
        {
            return true;
        }

        // 任意窗口长按 Ctrl >= 220ms 自动进入全局 WASD 搓球（秒按 Ctrl+S/W/A 不冲突）
        return ctrlHeldMs >= 220;
    }

    private void LoadPersistedItems()
    {
        var records = _vault.LoadRecords();
        foreach (var record in records)
        {
            var icon = record.IsGroup ? null : IconExtractor.ExtractLargeIcon(_vault.GetActiveFilePath(record));
            _items.Add(new StratagemItemViewModel(record, icon));
        }

        RefreshLayoutState();
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = CreateSuperEarthTrayIcon(),
            Text = "DemocracyTile - 民主磁贴",
            Visible = true
        };

        var menu = new Forms.ContextMenuStrip();

        var showItem = new Forms.ToolStripMenuItem("显示 / 还原磁贴");
        showItem.Click += (_, _) => Dispatcher.Invoke(RestoreFromTray);

        _trayClickThroughItem = new Forms.ToolStripMenuItem("鼠标穿透模式")
        {
            CheckOnClick = true
        };
        _trayClickThroughItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            _settings.Data.ClickThrough = _trayClickThroughItem.Checked;
            ToggleClickThrough(_settings.Data.ClickThrough);
            try { _settings.Save(); } catch (Exception ex) { ShowTemporaryBanner(ex.Message, true); }
        });

        var resetPosItem = new Forms.ToolStripMenuItem("重置磁贴位置到左上角");
        resetPosItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            Left = 24;
            Top = 24;
            RememberPosition();
        });

        var openVaultItem = new Forms.ToolStripMenuItem("打开配置目录");
        openVaultItem.Click += (_, _) =>
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = VaultService.Config,
                UseShellExecute = true
            });
        };

        var careerItem = new Forms.ToolStripMenuItem("★ 生涯计分板");
        careerItem.Click += (_, _) => Dispatcher.Invoke(OpenCareerBoard);

        var guideItem = new Forms.ToolStripMenuItem("? 查看功能介绍");
        guideItem.Click += (_, _) => Dispatcher.Invoke(() => ShowWelcomeGuide(isManualOpen: true));

        var exitItem = new Forms.ToolStripMenuItem("关闭并返还所有快捷方式");
        exitItem.Click += (_, _) => Dispatcher.Invoke(Close);

        menu.Items.Add(showItem);
        menu.Items.Add("设置…", null, (_, _) => OpenSettings());
        menu.Items.Add(careerItem);
        menu.Items.Add(guideItem);
        menu.Items.Add(_trayClickThroughItem);
        menu.Items.Add(resetPosItem);
        menu.Items.Add(openVaultItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
    }

    private static Icon CreateSuperEarthTrayIcon()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && System.IO.File.Exists(exePath))
            {
                var extracted = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (extracted != null)
                {
                    return extracted;
                }
            }
        }
        catch
        {
            // 提取失败时回退手绘图标
        }

        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.Clear(System.Drawing.Color.FromArgb(18, 22, 28));
        using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 232, 31), 3f);
        g.DrawRectangle(pen, 2, 2, 27, 27);
        using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 232, 31));
        var arrow = new[]
        {
            new System.Drawing.Point(16, 6),
            new System.Drawing.Point(25, 16),
            new System.Drawing.Point(20, 16),
            new System.Drawing.Point(20, 26),
            new System.Drawing.Point(12, 26),
            new System.Drawing.Point(12, 16),
            new System.Drawing.Point(7, 16)
        };
        g.FillPolygon(brush, arrow);
        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    #region 键盘钩子与序列匹配

    private void OnCtrlStateChanged(bool active)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosing || (active && (_isEditingSequence || (_programFilter?.IsBlocked() ?? false)))) return;
            if (active == _isCtrlActive) return;
            _isCtrlActive = active;
            if (active) _panelManuallyExpanded = false;
            UpdateTopmost();
            if (active && _items.Count > 0)
            {
                _armedStratagem = null;
                _armedElapsedSeconds = null;
                _autoHideVersion++;

                // 若当前已最小化到托盘，按住 Ctrl 时自动临时浮现（不抢前台焦点）
                if (_isMinimizedToTray && Visibility != Visibility.Visible)
                {
                    bool prevShowActivated = ShowActivated;
                    ShowActivated = false;
                    Show();
                    ShowActivated = prevShowActivated;
                }

                _sound.PlayCtrlOpen();
            }
            else if (!active)
            {
                _inputBuffer.Clear();
                _comboStopwatch.Reset();

                if (_activeGroup != null)
                {
                    _activeGroup = null;
                    foreach (var card in _items) card.UpdateMatchState([], false);
                }
                if (_armedStratagem != null)
                {
                    var readyItem = _armedStratagem;
                    var elapsed = _armedElapsedSeconds;
                    _armedStratagem = null;
                    _armedElapsedSeconds = null;
                    if (!(_programFilter?.IsBlocked() ?? false) && !_isEditingSequence) LaunchArmedStratagem(readyItem, elapsed);
                    ScheduleAutoHideIfMinimized(delayMs: 1800);
                }
                else
                {
                    foreach (var item in _items)
                    {
                        item.UpdateMatchState(_inputBuffer, false);
                    }
                    ScheduleAutoHideIfMinimized(delayMs: 240);
                }
            }
            UpdatePanelVisibility();
            if (active || _panelOpen) RefreshCards();
            UpdateBannerVisual();
        });
    }

    private void OnDirectionPressed(StratagemDirection direction)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosing || _isEditingSequence || (_programFilter?.IsBlocked() ?? false) || !_isCtrlActive || _items.Count == 0 || _armedStratagem != null)
            {
                return;
            }

            if (!_comboStopwatch.IsRunning)
            {
                _comboStopwatch.Restart();
            }

            _inputBuffer.Add(direction);

            // 检查是否还有未在冷却中的候选应用匹配当前输入前缀
            var candidates = Members(_activeGroup?.Id)
                .Where(item => !item.IsOnCooldown && MatchesPrefix(item.Sequence, _inputBuffer))
                .ToList();

            if (candidates.Count == 0)
            {
                // 输错：闪红、播放错误音并重置输入缓冲与计时器，方便立刻重搓
                _sound.PlayError();
                _inputBuffer.Clear();
                _comboStopwatch.Reset();
                RefreshCards();
                FlashErrorFeedback();
                return;
            }

            foreach (var item in Members(_activeGroup?.Id))
            {
                item.UpdateMatchState(_inputBuffer, true);
            }

            RefreshCards();

            // 检查是否已完整命中某个战略配备：进入“已就绪待命，松开 CTRL 投掷”状态
            var exactMatch = candidates.FirstOrDefault(item => item.Sequence.Count == _inputBuffer.Count);
            if (exactMatch != null)
            {
                _sound.PlayStep(_inputBuffer.Count - 1);
                if (exactMatch.IsGroup)
                {
                    _inputBuffer.Clear();
                    foreach (var card in _items) card.UpdateMatchState([], false);
                    if (!Members(exactMatch.Id).Any())
                    {
                        _comboStopwatch.Reset();
                        RefreshCards();
                        ShowTemporaryBanner("空合集 · 右键编辑合集与成员", true);
                        return;
                    }
                    _activeGroup = exactMatch;
                    RefreshCards();
                    ListScrollViewer.ScrollToTop();
                    UpdateBannerVisual();
                    return;
                }
                _comboStopwatch.Stop();
                double elapsedSec = _comboStopwatch.Elapsed.TotalSeconds;
                _comboStopwatch.Reset();
                _inputBuffer.Clear();
                ArmStratagem(exactMatch, elapsedSec);
            }
            else
            {
                _sound.PlayStep(_inputBuffer.Count - 1);
            }
        });
    }

    private static bool MatchesPrefix(IReadOnlyList<StratagemDirection> sequence, IReadOnlyList<StratagemDirection> buffer)
    {
        if (buffer.Count > sequence.Count) return false;
        for (int i = 0; i < buffer.Count; i++)
        {
            if (sequence[i] != buffer[i]) return false;
        }
        return true;
    }

    private async void FlashErrorFeedback()
    {
        foreach (var item in _items)
        {
            item.IsCandidate = true;
            item.FlashError();
        }

        await Task.Delay(220);

        foreach (var item in _items)
        {
            item.UpdateMatchState(_inputBuffer, _isCtrlActive && item.GroupId == _activeGroup?.Id);
        }
    }

    /// <summary>
    /// 搓球完成：播放纯净升调启动长音，拉满进度条并结算耗时，提示用户松开 Ctrl 投掷呼叫。
    /// </summary>
    private void ArmStratagem(StratagemItemViewModel item, double elapsedSeconds)
    {
        _armedStratagem = item;
        _armedElapsedSeconds = elapsedSeconds;
        item.StatusText = "就绪 · 松开呼叫键启动";

        _ = Task.Delay(55).ContinueWith(_ => _sound.PlayDeploy());

        foreach (var entry in _items)
        {
            if (entry == item)
            {
                entry.IsCandidate = true;
                entry.IsActivated = true;
                entry.Progress = 1.0;
                entry.DeployTimeText = $"⚡ {elapsedSeconds:F2}s";
            }
            else
            {
                entry.IsCandidate = false;
                entry.Progress = 0.0;
            }
        }

        RefreshCards();
        UpdateBannerVisual();
    }

    /// <summary>
    /// 松开 Ctrl（或右键立即呼叫）：播放激光信标发射声的同时拉起目标应用。
    /// </summary>
    private async void LaunchArmedStratagem(StratagemItemViewModel item, double? elapsedSeconds)
    {
        if (item.IsGroup) return;
        _lastDeployTick = Environment.TickCount64;
        _sound.PlayLaser();
        item.IsCandidate = true;
        item.IsActivated = true;
        item.Progress = 1.0;
        item.DeployTimeText = elapsedSeconds.HasValue
            ? $"⚡ {elapsedSeconds.Value:F2}s"
            : "⚡ DEPLOY";

        item.StatusText = "正在启动";
        bool ok = _vault.LaunchRecord(item.ToRecord(), out string? error);
        if (!ok && !string.IsNullOrEmpty(error))
        {
            item.DeployTimeText = "FAILED";
            item.StatusText = "启动失败";
            ShowTemporaryBanner(error, isError: true);
        }
        else
        {
            ShowTemporaryBanner($"🚀 已投放支援：{item.DisplayName}", isError: false);

            // 真实搓球呼叫成功：计入生涯积分并在桌面中下方弹出滚动加分气泡
            if (elapsedSeconds.HasValue)
            {
                var record = _careerStats.RecordDeploy(item.DisplayName, item.Sequence.Count + (_items.FirstOrDefault(i => i.Id == item.GroupId)?.Sequence.Count ?? 0), elapsedSeconds.Value);
                ShowDeployToast(record.AppName, record.KeyCount, record.ElapsedSeconds, record.Score);
                _careerBoard?.RefreshView();
            }

            // 若开启了战备冷却，启动图标转圈倒计时
            if (item.CooldownSeconds > 0)
            {
                item.StartCooldown();
                EnsureCooldownTimerRunning();
            }
        }

        string capturedText = item.DeployTimeText;
        await Task.Delay(2000);

        // 若期间未重新进入待命状态，恢复默认显示
        if (_armedStratagem != item)
        {
            item.IsActivated = false;
            if (item.DeployTimeText == capturedText)
            {
                item.DeployTimeText = string.Empty;
            }
            foreach (var entry in _items)
            {
                entry.UpdateMatchState(_inputBuffer, _isCtrlActive && entry.GroupId == _activeGroup?.Id);
            }
        }
    }

    #endregion

    #region 拖放与移除

    private StratagemItemViewModel? _pendingDrag;
    private StratagemItemViewModel? _draggedItem;
    private double _dragStartY;

    private void Card_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_isCtrlActive || _items.Count < 2 || !StratagemList.CaptureMouse()) return;
        _pendingDrag = (StratagemItemViewModel)((FrameworkElement)sender).DataContext;
        _dragStartY = e.GetPosition(ListScrollViewer).Y;
        e.Handled = true;
    }

    private void List_MouseUp(object sender, MouseButtonEventArgs e) => StratagemList.ReleaseMouseCapture();
    private void List_LostCapture(object sender, System.Windows.Input.MouseEventArgs e) => _pendingDrag = null;

    private void List_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_pendingDrag == null || e.LeftButton != MouseButtonState.Pressed ||
            Math.Abs(e.GetPosition(ListScrollViewer).Y - _dragStartY) < SystemParameters.MinimumVerticalDragDistance) return;

        _draggedItem = _pendingDrag;
        StratagemList.ReleaseMouseCapture();
        try
        {
            System.Windows.DragDrop.DoDragDrop(StratagemList,
                new System.Windows.DataObject("DemocracyTile.Sort", _draggedItem.Id), System.Windows.DragDropEffects.Move);
        }
        finally
        {
            _draggedItem = null;
            DropOverlay.Visibility = Visibility.Collapsed;
            InsertLine.Visibility = Visibility.Collapsed;
        }
    }

    private int InsertionIndex(double y)
    {
        double edge = 0;
        int slot = 0;
        for (int i = 0; i < StratagemList.Items.Count; i++)
        {
            var card = (StratagemItemViewModel)StratagemList.Items[i];
            if (card.GroupId != _draggedItem!.GroupId) continue;
            var row = (FrameworkElement)StratagemList.ItemContainerGenerator.ContainerFromIndex(i);
            edge = row.TranslatePoint(default, ListScrollViewer).Y;
            if (y < edge + row.ActualHeight / 2) return MarkInsertion(slot, edge);
            slot++;
            edge += row.ActualHeight;
        }
        return MarkInsertion(slot, edge);
    }

    private int MarkInsertion(int index, double edge)
    {
        InsertLine.Margin = new Thickness(0, Math.Clamp(edge - 4, 0, Math.Max(0, ListScrollViewer.ActualHeight - 3)), 0, 0);
        InsertLine.Visibility = Visibility.Visible;
        return index;
    }

    private StratagemItemViewModel? DropGroup(System.Windows.DragEventArgs e)
    {
        if (_draggedItem?.IsGroup == true || !ListScrollViewer.IsVisible) return null;
        var point = e.GetPosition(ListScrollViewer);
        if (ListScrollViewer.InputHitTest(point) is not DependencyObject hit ||
            ItemsControl.ContainerFromElement(StratagemList, hit) is not FrameworkElement row ||
            row.DataContext is not StratagemItemViewModel { IsGroup: true } group ||
            group.Id == _draggedItem?.GroupId) return null;

        // Leave the upper and lower edges available for reordering existing cards.
        double top = row.TranslatePoint(default, ListScrollViewer).Y;
        double height = row.ActualHeight - 6;
        double edge = _draggedItem == null ? 0 : 10;
        if (point.Y < top + edge || point.Y > top + height - edge) return null;
        double start = Math.Max(0, top);
        DropOverlay.Margin = new Thickness(0, start, 0, 0);
        DropOverlay.Height = Math.Max(0, Math.Min(ListScrollViewer.ActualHeight, top + height) - start);
        DropHint.Text = $"松开加入「{group.DisplayName}」";
        return group;
    }

    private string? GroupConflict(StratagemItemViewModel card, StratagemItemViewModel group)
    {
        if (card.GroupId == group.Id) return $"「{card.DisplayName}」已在该合集内";
        return SequenceGenerator.HasPrefixConflict(card.Sequence, Members(group.Id).Select(i => i.Sequence))
            ? $"「{card.DisplayName}」指令冲突，请先修改代码" : null;
    }

    private void List_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (_draggedItem == null) return;
        double y = e.GetPosition(ListScrollViewer).Y;
        if (y < 20) ListScrollViewer.LineUp();
        else if (y > ListScrollViewer.ActualHeight - 20) ListScrollViewer.LineDown();
        bool grouping = DropGroup(e) != null;
        DropOverlay.Visibility = grouping ? Visibility.Visible : Visibility.Collapsed;
        if (grouping) InsertLine.Visibility = Visibility.Collapsed;
        else InsertionIndex(y);
        e.Effects = System.Windows.DragDropEffects.Move;
        e.Handled = true;
    }

    private void List_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (_draggedItem == null) return;
        DropOverlay.Visibility = Visibility.Collapsed;
        InsertLine.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void List_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (_draggedItem == null) return;
        e.Handled = true;
        e.Effects = System.Windows.DragDropEffects.Move;
        if (DropGroup(e) is { } group)
        {
            if (GroupConflict(_draggedItem, group) is string error)
            {
                ShowTemporaryBanner(error, true);
                e.Effects = System.Windows.DragDropEffects.None;
                return;
            }
            var previous = _draggedItem.GroupId;
            _draggedItem.GroupId = group.Id;
            if (PersistCurrentRecords())
            {
                RefreshLayoutState();
                ShowTemporaryBanner($"已加入「{group.DisplayName}」", false);
            }
            else
            {
                _draggedItem.GroupId = previous;
                e.Effects = System.Windows.DragDropEffects.None;
            }
            return;
        }
        var siblings = Members(_draggedItem.GroupId).ToList();
        int from = siblings.IndexOf(_draggedItem);
        int to = InsertionIndex(e.GetPosition(ListScrollViewer).Y);
        if (to > from) to--;
        if (from < 0 || from == to) return;
        from = _items.IndexOf(_draggedItem);
        to = _items.IndexOf(siblings[to]);
        _items.Move(from, to);
        if (!PersistCurrentRecords()) _items.Move(to, from);
        RefreshCards();
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        bool files = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop);
        e.Effects = files ? System.Windows.DragDropEffects.Move : System.Windows.DragDropEffects.None;
        if (files)
        {
            // 如果当前面板收起，拖入文件悬停时自动展开，避免用户以为不支持拖入
            if (!_panelOpen)
            {
                _panelManuallyExpanded = true;
                UpdatePanelVisibility();
            }

            bool onGroup = DropGroup(e) != null;
            DropOverlay.Visibility = onGroup ? Visibility.Visible : Visibility.Collapsed;
            FileDropOverlay.Visibility = onGroup ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            FileDropOverlay.Visibility = Visibility.Collapsed;
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        FileDropOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        FileDropOverlay.Visibility = Visibility.Collapsed;

        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] files || files.Length == 0)
        {
            return;
        }

        e.Handled = true;
        e.Effects = System.Windows.DragDropEffects.Copy;
        var group = DropGroup(e);
        int addedCount = 0;
        var moved = new Dictionary<StratagemItemViewModel, string?>();
        string? lastError = null;

        foreach (string file in files)
        {
            if (group != null && _items.FirstOrDefault(i => string.Equals(i.OriginalPath, file, StringComparison.OrdinalIgnoreCase)) is { } existing)
            {
                if (GroupConflict(existing, group) is string conflict) lastError = conflict;
                else
                {
                    moved.Add(existing, existing.GroupId);
                    existing.GroupId = group.Id;
                }
                continue;
            }
            var existingRecords = _items.Select(i => i.ToRecord());
            var record = _vault.CaptureShortcut(file, existingRecords, group?.Id, out string? error);
            if (record == null)
            {
                lastError = error;
                continue;
            }

            var icon = record.IsGroup ? null : IconExtractor.ExtractLargeIcon(_vault.GetActiveFilePath(record));
            _items.Add(new StratagemItemViewModel(record, icon));
            addedCount++;
        }

        if (addedCount + moved.Count > 0)
        {
            if (!PersistCurrentRecords())
            {
                foreach (var (card, previous) in moved) card.GroupId = previous;
                while (addedCount-- > 0)
                {
                    var card = _items[^1];
                    _items.RemoveAt(_items.Count - 1);
                    _vault.RestoreRecord(card.ToRecord(), out _, restoreDesktopPosition: true);
                }
                return;
            }
            RefreshLayoutState();
            _sound.PlayDock();
            if (group != null) ShowTemporaryBanner($"已将 {addedCount + moved.Count} 张卡片加入「{group.DisplayName}」", false);
        }

        if (!string.IsNullOrEmpty(lastError))
        {
            ShowTemporaryBanner(lastError, isError: true);
        }
    }

    private bool PersistCurrentRecords()
    {
        try
        {
            _vault.SaveRecords(_items.Select(i => i.ToRecord()));
            return true;
        }
        catch (Exception ex)
        {
            ShowTemporaryBanner("保存失败：" + ex.Message, true);
            return false;
        }
    }

    private async void RemoveSingleItem(StratagemItemViewModel item)
    {
        var rec = item.ToRecord();
        bool ok = await Task.Run(() => _vault.RestoreRecord(rec, out _, restoreDesktopPosition: true));
        if (!ok)
        {
            ShowTemporaryBanner($"返还「{item.DisplayName}」失败，请检查文件权限。", true);
            return;
        }

        int index = _items.IndexOf(item);
        if (index >= 0) _items.RemoveAt(index);
        if (_armedStratagem == item) _armedStratagem = null;
        PersistCurrentRecords();
        RefreshLayoutState();
        _sound.PlayDock();
    }

    #endregion

    #region UI 交互与状态刷新

    private void RefreshLayoutState()
    {
        RefreshCards();
        bool hasItems = _items.Count > 0;
        EmptyStatePanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        ListScrollViewer.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        SyncPanelCollapseMode();
        UpdateBannerVisual();
    }

    private int _bannerRevision;
    private void UpdateBannerVisual()
    {
        if (_isClosing) return;
        _bannerRevision++;
        // Command/ready state lives on the matching card, never in a second HUD prompt.
        CtrlBanner.Visibility = Visibility.Collapsed;
    }

    private async void ShowTemporaryBanner(string message, bool isError)
    {
        if (_isClosing) return;
        int revision = ++_bannerRevision;
        CtrlBanner.Visibility = Visibility.Visible;
        CtrlBannerText.Foreground = isError ? System.Windows.Media.Brushes.Salmon : System.Windows.Media.Brushes.LightYellow;
        CtrlBannerText.Text = message;
        await Task.Delay(2400);
        if (revision == _bannerRevision) UpdateBannerVisual();
    }

    private void CancelCall()
    {
        // Cancelling on a newly blocked foreground app must never deploy an armed card.
        Dispatcher.BeginInvoke(() =>
        {
            _armedStratagem = null;
            _armedElapsedSeconds = null;
            _activeGroup = null;
            _isCtrlActive = false;
            _panelManuallyExpanded = false;
            UpdatePanelVisibility();
            _inputBuffer.Clear();
            _comboStopwatch.Reset();
            foreach (var item in _items)
            {
                item.IsActivated = false;
                item.UpdateMatchState([], false);
            }
            RefreshCards();
            UpdateTopmost();
            UpdateBannerVisual();
            if (_isMinimizedToTray) Hide();
        });
    }

    private void ToggleClickThrough(bool enable)
    {
        _isClickThrough = enable;
        WindowHelper.SetClickThrough(this, enable);
        Opacity = enable ? 0.72 : 1.0;

        if (_trayClickThroughItem != null)
        {
            _trayClickThroughItem.Checked = enable;
        }


    }

    private void RememberPosition()
    {
        var origin = PointToScreen(default);
        _settings.Data.WindowX = (int)Math.Round(origin.X);
        _settings.Data.WindowY = (int)Math.Round(origin.Y);
        try { _settings.Save(); }
        catch (Exception ex) { ShowTemporaryBanner("位置保存失败：" + ex.Message, true); }
    }

    private void UpdateTopmost()
    {
        bool pinned = _settings.Data.AlwaysOnTop || _isCtrlActive;
        if (Topmost == pinned) return;
        Topmost = pinned;
        if (!pinned && !IsActive && IsVisible) WindowHelper.LowerWithoutActivation(this);
    }

    private void ShowDeployToast(string appName, int keyCount, double elapsedSeconds, int score)
    {
        try
        {
            if (_activeToast != null)
            {
                var old = _activeToast;
                _activeToast = null;
                old.BeginDismiss();
            }

            var toast = new DeployToastWindow(appName, keyCount, elapsedSeconds, score);
            toast.Closed += (_, _) =>
            {
                if (_activeToast == toast)
                {
                    _activeToast = null;
                }
            };
            _activeToast = toast;
            toast.Show();
        }
        catch
        {
            // 忽略气泡显示异常
        }
    }

    private void OpenCareerBoard()
    {
        if (_careerBoard != null)
        {
            _careerBoard.RefreshView();
            _careerBoard.Activate();
            return;
        }

        _careerBoard = new CareerBoardWindow(_careerStats)
        {
            Owner = this
        };
        _careerBoard.Closed += (_, _) => _careerBoard = null;
        _careerBoard.Show();
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void Header_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenSettings();
    }

    private void OpenSettings()
    {
        if (_isEditingSequence || _isCtrlActive) return;
        _isEditingSequence = true;
        bool career = false;
        try
        {
            var dialog = new SettingsWindow(_settings);
            dialog.PreviewHud += ApplyHudAppearance;
            if (IsVisible) dialog.Owner = this;
            dialog.ShowDialog();
            career = dialog.ShowCareer;
        }
        finally
        {
            _isEditingSequence = false;
            ApplySettings();
        }
        if (career) OpenCareerBoard();
    }

    private void ApplyHudAppearance(double scale, double curve, double gray, double opacity, double frost)
    {
        scale = double.IsFinite(scale) ? Math.Clamp(scale, .5, 1.8) : 1;
        curve = double.IsFinite(curve) ? Math.Clamp(curve, 0, 1) : 0;
        HudZoom.ScaleX = HudZoom.ScaleY = scale;
        HeaderCurve.AngleY = PanelCurve.AngleY = 8 * curve;
        gray = double.IsFinite(gray) ? Math.Clamp(gray, 0, 1) : .2;
        opacity = double.IsFinite(opacity) ? Math.Clamp(opacity, 0, 1) : .8;
        frost = double.IsFinite(frost) ? Math.Clamp(frost, 0, 1) : .5;
        // Draw material only on the two HUD surfaces. Native whole-window acrylic and
        // HWND regions break layered-window alpha/clipping on the user's Windows setup.
        System.Windows.Media.Color Tone(double value) => System.Windows.Media.Color.FromArgb(
            (byte)Math.Round(opacity * 255),
            (byte)Math.Round(Math.Clamp(value, 0, 1) * 255),
            (byte)Math.Round(Math.Clamp(value, 0, 1) * 255),
            (byte)Math.Round(Math.Clamp(value, 0, 1) * 255));
        var material = new LinearGradientBrush(Tone(gray + .07 * frost), Tone(gray - .035 * frost), 90);
        material.Freeze();
        Resources["Glass"] = material;
        HeaderSurface.Background = material;
        CtrlBanner.Background = material;
    }

    private void ApplySettings()
    {
        var data = _settings.Data;
        UpdateTopmost();
        if (_keyboardHook != null) data.Trigger = _keyboardHook.SetTrigger(data.Trigger);
        _sound.IsEnabled = data.Sound;
        _globalWasdLocked = data.GlobalWasd;
        _programFilter?.Dispose();
        _programFilter = new ProgramFilter(data.Blocklist ?? []);
        ApplyHudAppearance(data.HudScale, data.Curvature, data.HudGray, data.HudOpacity, data.HudFrost);
        ToggleClickThrough(data.ClickThrough);
        SyncPanelCollapseMode();
        UpdateBannerVisual();
    }

    private void MinimizeToTray()
    {
        _isMinimizedToTray = true;
        _autoHideVersion++;
        Hide();

        if (!_hasShownMinimizeTip && _trayIcon != null)
        {
            _hasShownMinimizeTip = true;
            _trayIcon.ShowBalloonTip(
                2200,
                "DemocracyTile 已最小化",
                $"按住 {_settings.Data.Trigger} 仍可随时临时呼出搓球，双击右下角托盘图标可还原常驻。",
                Forms.ToolTipIcon.Info);
        }
    }

    private void RestoreFromTray()
    {
        _isMinimizedToTray = false;
        _autoHideVersion++;
        if (_isClickThrough)
        {
            _settings.Data.ClickThrough = false;
            ToggleClickThrough(false);
            try { _settings.Save(); } catch (Exception ex) { ShowTemporaryBanner(ex.Message, true); }
        }
        Show();
        Activate();
    }

    private async void ScheduleAutoHideIfMinimized(int delayMs)
    {
        if (!_isMinimizedToTray) return;
        int version = ++_autoHideVersion;
        await Task.Delay(delayMs);

        if (_isMinimizedToTray && !_isCtrlActive && _armedStratagem == null && !_isClosing && _autoHideVersion == version)
        {
            Hide();
        }
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e)
    {
        MinimizeToTray();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private static StratagemItemViewModel? GetItemFromMenu(object sender)
    {
        if (sender is FrameworkElement { DataContext: StratagemItemViewModel card }) return card;
        if (sender is MenuItem item && ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu menu
            && menu.PlacementTarget is FrameworkElement { DataContext: StratagemItemViewModel target }) return target;
        return null;
    }

    private void MenuLaunch_Click(object sender, RoutedEventArgs e)
    {
        var vm = GetItemFromMenu(sender);
        if (vm != null)
        {
            LaunchArmedStratagem(vm, null);
        }
    }

    private void EditSequenceBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: StratagemItemViewModel vm })
        {
            OpenSequenceEditor(vm);
        }
    }

    private void MenuCustomSequence_Click(object sender, RoutedEventArgs e)
    {
        var vm = GetItemFromMenu(sender);
        if (vm != null)
        {
            OpenSequenceEditor(vm);
        }
    }

    private void OpenSequenceEditor(StratagemItemViewModel vm)
    {
        if (_isEditingSequence) return;
        _isCtrlActive = false;
        UpdateTopmost();
        _isEditingSequence = true;
        _inputBuffer.Clear();
        _comboStopwatch.Reset();
        _armedStratagem = null;

        try
        {
            var editor = new SequenceEditorWindow(vm, Members(vm.GroupId), _sound)
            {
                Owner = this
            };
            if (editor.ShowDialog() == true && editor.ResultSequence.Count > 0)
            {
                var previous = vm.Sequence.ToList();
                int previousCooldown = vm.CooldownSeconds;
                vm.UpdateSequence(editor.ResultSequence);
                vm.CooldownSeconds = editor.ResultCooldownSeconds;
                if (vm.CooldownSeconds == 0)
                {
                    vm.ClearCooldown();
                }
                if (!PersistCurrentRecords())
                {
                    vm.UpdateSequence(previous);
                    vm.CooldownSeconds = previousCooldown;
                }
                RefreshCards();
                _sound.PlayDock();
            }
        }
        finally
        {
            _isEditingSequence = false;
            UpdateBannerVisual();
        }
    }

    private void MenuRegenerate_Click(object sender, RoutedEventArgs e)
    {
        var vm = GetItemFromMenu(sender);
        if (vm == null || _isCtrlActive) return;

        var otherSequences = Members(vm.GroupId)
            .Where(i => i.Id != vm.Id)
            .Select(i => (IReadOnlyList<StratagemDirection>)i.Sequence);

        vm.UpdateSequence(SequenceGenerator.Generate(otherSequences));
        PersistCurrentRecords();
        _sound.PlayStep(3);
    }

    private void MenuRemoveOne_Click(object sender, RoutedEventArgs e)
    {
        var vm = GetItemFromMenu(sender);
        if (vm != null)
        {
            if (_isCtrlActive) return;
            if (vm.IsGroup) SaveGroup(vm, vm.DisplayName, null);
            else RemoveSingleItem(vm);
        }
    }

    #endregion

    protected override void OnClosing(CancelEventArgs e)
    {
        bool hasShortcuts = _items.Any(i => !i.IsGroup);
        if (!_restoreCompleted && hasShortcuts)
        {
            e.Cancel = true;
            if (!_isRestoringAsync)
            {
                BeginGracefulClosingRestore();
            }
            return;
        }

        base.OnClosing(e);
        if (e.Cancel) return;
        _isClosing = true;
        CleanupResources();
    }

    private async void BeginGracefulClosingRestore()
    {
        _isRestoringAsync = true;
        StopPanelAnimation();
        _cooldownTimer.Stop();
        _suppressionTimer.Stop();
        _keyboardHook?.Dispose();
        _keyboardHook = null;

        // 若处于最小化或鼠标穿透模式，先恢复可见以展示“正在恢复超级图标，坚持住...”
        _isMinimizedToTray = false;
        if (Visibility != Visibility.Visible) Show();
        if (_isClickThrough) ToggleClickThrough(false);
        if (!_panelOpen)
        {
            _panelManuallyExpanded = true;
            UpdatePanelVisibility();
        }

        ClosingOverlay.Visibility = Visibility.Visible;
        var shortcuts = _items.Where(i => !i.IsGroup).Select(i => i.ToRecord()).ToList();
        var groupsOnly = _items.Where(i => i.IsGroup).Select(i => i.ToRecord()).ToList();
        int total = shortcuts.Count;
        ClosingProgressText.Text = $"准备恢复 {total} 个超级图标";

        int dotStep = 0;
        var dotTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        dotTimer.Tick += (_, _) =>
        {
            dotStep = (dotStep % 3) + 1;
            ClosingTitleText.Text = "正在恢复超级图标，坚持住" + new string('.', dotStep);
        };
        dotTimer.Start();

        var remaining = new List<StratagemRecord>();
        var restoredForPosition = new List<StratagemRecord>();
        await Task.Run(() =>
        {
            for (int idx = 0; idx < shortcuts.Count; idx++)
            {
                var rec = shortcuts[idx];
                Dispatcher.Invoke(() =>
                {
                    ClosingProgressText.Text = $"正在恢复 ({idx + 1}/{total})：{rec.DisplayName}";
                });

                if (_vault.RestoreRecord(rec, out _, restoreDesktopPosition: false))
                {
                    if (rec.HasDesktopPosition) restoredForPosition.Add(rec);
                }
                else
                {
                    remaining.Add(rec);
                }
            }

            if (restoredForPosition.Count > 0)
            {
                Dispatcher.Invoke(() =>
                {
                    ClosingProgressText.Text = $"正在将 {restoredForPosition.Count} 个图标精准归位...";
                });

                foreach (var rec in restoredForPosition)
                {
                    _vault.RestoreDesktopPositionOnly(rec);
                }
            }

            // 仅保留未能恢复的快捷方式及用户创建的合集壳（下次打开依然保留合集分组）
            var toSave = new List<StratagemRecord>();
            toSave.AddRange(groupsOnly);
            toSave.AddRange(remaining);
            _vault.SaveRecords(toSave);
        });

        dotTimer.Stop();
        _restoreCompleted = true;
        _isRestoringAsync = false;
        Close();
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        if (!_restoreCompleted)
        {
            _vault.RestoreAll(_items.Select(i => i.ToRecord()));
            _restoreCompleted = true;
        }
        CleanupResources();
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        if (!_isClosing && !_restoreCompleted)
        {
            _vault.RestoreAll(_items.Select(i => i.ToRecord()));
            _restoreCompleted = true;
        }
    }

    private void CleanupResources()
    {
        SystemEvents.SessionEnding -= OnSessionEnding;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;

        StopPanelAnimation();
        _cooldownTimer.Stop();
        _suppressionTimer.Stop();
        _programFilter?.Dispose();
        _activeToast?.Close();
        _activeToast = null;
        _careerBoard?.Close();
        _careerBoard = null;

        _keyboardHook?.Dispose();
        _keyboardHook = null;

        _sound.Dispose();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }
}
