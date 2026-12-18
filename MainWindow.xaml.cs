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

        StratagemList.ItemsSource = _items;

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
        WindowHelper.ConfigureAsHudToolWindow(this);
        SetupTrayIcon();
        LoadPersistedItems();

        _keyboardHook = new GlobalKeyboardHook(
            canUseWasd: CanUseWasd,
            hasStratagems: () => !_isEditingSequence && !_isRestoringAsync && _items.Count > 0);
        _keyboardHook.CtrlStateChanged += OnCtrlStateChanged;
        _keyboardHook.DirectionPressed += OnDirectionPressed;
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
                    item.UpdateMatchState(_inputBuffer, _isCtrlActive);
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
                _settings.MarkWelcomeGuideSeen();
            }
        }
        finally
        {
            _isEditingSequence = false;
        }
    }

    private bool CanUseWasd(long ctrlHeldMs)
    {
        if (_isWindowFocused || _globalWasdLocked || _inputBuffer.Count > 0)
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
            var icon = IconExtractor.ExtractLargeIcon(_vault.GetActiveFilePath(record));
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
            ToggleClickThrough(_trayClickThroughItem.Checked);
        });

        var resetPosItem = new Forms.ToolStripMenuItem("重置磁贴位置到左上角");
        resetPosItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            Left = 24;
            Top = 24;
        });

        var openVaultItem = new Forms.ToolStripMenuItem("打开暂存库文件夹 (Vault)");
        openVaultItem.Click += (_, _) =>
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _vault.VaultDirectory,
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
            _isCtrlActive = active;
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

                if (_armedStratagem != null)
                {
                    var readyItem = _armedStratagem;
                    var elapsed = _armedElapsedSeconds;
                    _armedStratagem = null;
                    _armedElapsedSeconds = null;
                    LaunchArmedStratagem(readyItem, elapsed);
                    ScheduleAutoHideIfMinimized(delayMs: 1800);
                }
                else
                {
                    foreach (var item in _items)
                    {
                        item.UpdateMatchState(_inputBuffer, false);
                    }
                    ScheduleAutoHideIfMinimized(delayMs: 120);
                }
            }
            UpdateBannerVisual();
        });
    }

    private void OnDirectionPressed(StratagemDirection direction)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isCtrlActive || _items.Count == 0 || _armedStratagem != null)
            {
                return;
            }

            if (_inputBuffer.Count == 0)
            {
                _comboStopwatch.Restart();
            }

            _inputBuffer.Add(direction);

            // 检查是否还有未在冷却中的候选应用匹配当前输入前缀
            var candidates = _items
                .Where(item => !item.IsOnCooldown && MatchesPrefix(item.Sequence, _inputBuffer))
                .ToList();

            if (candidates.Count == 0)
            {
                // 输错：闪红、播放错误音并重置输入缓冲与计时器，方便立刻重搓
                _sound.PlayError();
                _inputBuffer.Clear();
                _comboStopwatch.Reset();
                FlashErrorFeedback();
                return;
            }

            foreach (var item in _items)
            {
                item.UpdateMatchState(_inputBuffer, true);
            }

            // 检查是否已完整命中某个战略配备：进入“已就绪待命，松开 CTRL 投掷”状态
            var exactMatch = candidates.FirstOrDefault(item => item.Sequence.Count == _inputBuffer.Count);
            if (exactMatch != null)
            {
                _sound.PlayStep(_inputBuffer.Count - 1);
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
            item.UpdateMatchState(_inputBuffer, _isCtrlActive);
        }
    }

    /// <summary>
    /// 搓球完成：播放纯净升调启动长音，拉满进度条并结算耗时，提示用户松开 Ctrl 投掷呼叫。
    /// </summary>
    private void ArmStratagem(StratagemItemViewModel item, double elapsedSeconds)
    {
        _armedStratagem = item;
        _armedElapsedSeconds = elapsedSeconds;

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

        UpdateBannerVisual();
    }

    /// <summary>
    /// 松开 Ctrl（或右键立即呼叫）：播放激光信标发射声的同时拉起目标应用。
    /// </summary>
    private async void LaunchArmedStratagem(StratagemItemViewModel item, double? elapsedSeconds)
    {
        _lastDeployTick = Environment.TickCount64;
        _sound.PlayLaser();
        item.IsCandidate = true;
        item.IsActivated = true;
        item.Progress = 1.0;
        item.DeployTimeText = elapsedSeconds.HasValue
            ? $"⚡ {elapsedSeconds.Value:F2}s"
            : "⚡ DEPLOY";

        bool ok = _vault.LaunchRecord(item.ToRecord(), out string? error);
        if (!ok && !string.IsNullOrEmpty(error))
        {
            item.DeployTimeText = "FAILED";
            ShowTemporaryBanner(error, isError: true);
        }
        else
        {
            ShowTemporaryBanner($"🚀 已投放支援：{item.DisplayName}", isError: false);

            // 真实搓球呼叫成功：计入生涯积分并在桌面中下方弹出滚动加分气泡
            if (elapsedSeconds.HasValue)
            {
                var record = _careerStats.RecordDeploy(item.DisplayName, item.Sequence.Count, elapsedSeconds.Value);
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
                entry.UpdateMatchState(_inputBuffer, _isCtrlActive);
            }
        }
    }

    #endregion

    #region 拖放收纳与返还

    private void Window_DragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Move;
            DropOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Move
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;

        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] files || files.Length == 0)
        {
            return;
        }

        int addedCount = 0;
        string? lastError = null;

        foreach (string file in files)
        {
            var existingRecords = _items.Select(i => i.ToRecord());
            var record = _vault.CaptureShortcut(file, existingRecords, out string? error);
            if (record == null)
            {
                lastError = error;
                continue;
            }

            var icon = IconExtractor.ExtractLargeIcon(_vault.GetActiveFilePath(record));
            _items.Add(new StratagemItemViewModel(record, icon));
            addedCount++;
        }

        if (addedCount > 0)
        {
            PersistCurrentRecords();
            RefreshLayoutState();
            _sound.PlayDock();
        }

        if (!string.IsNullOrEmpty(lastError))
        {
            ShowTemporaryBanner(lastError, isError: true);
        }
    }

    private void PersistCurrentRecords()
    {
        _vault.SaveRecords(_items.Select(i => i.ToRecord()));
    }

    private void RestoreSingleItem(StratagemItemViewModel item)
    {
        if (!_vault.RestoreRecord(item.ToRecord(), out string? error))
        {
            if (!string.IsNullOrEmpty(error))
            {
                ShowTemporaryBanner(error, isError: true);
            }
            return;
        }

        _items.Remove(item);
        PersistCurrentRecords();
        RefreshLayoutState();
        _sound.PlayDock();
    }

    private void RestoreAllOnExit()
    {
        if (_items.Count == 0) return;
        _vault.RestoreAll(_items.Select(i => i.ToRecord()));
    }

    #endregion

    #region UI 交互与状态刷新

    private void RefreshLayoutState()
    {
        bool hasItems = _items.Count > 0;
        EmptyStatePanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        ListScrollViewer.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        FooterCountText.Text = $"已收纳 {_items.Count} 项 · 关闭自动返还";
        UpdateBannerVisual();
    }

    private void UpdateBannerVisual()
    {
        if (_armedStratagem != null)
        {
            CtrlBanner.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x38, 0xE5, 0x7A));
            CtrlBannerText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0B, 0x16, 0x10));
            CtrlBannerText.Text = $"▶ 已就绪 — 松开 CTRL 投掷呼叫 [{_armedStratagem.DisplayName}]";
            RootBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x38, 0xE5, 0x7A));
        }
        else if (_isCtrlActive && _items.Count > 0)
        {
            bool instantWasd = _isWindowFocused || _globalWasdLocked ||
                               (_lastDeployTick > 0 && Environment.TickCount64 - _lastDeployTick <= 8000);
            CtrlBanner.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xE8, 0x1F));
            CtrlBannerText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x11, 0x14, 0x18));
            CtrlBannerText.Text = instantWasd
                ? "⚡ 战略链路已连接 — 输入 WASD / 方向键"
                : "⚡ 战略链路已连接 — 输入 方向键（长按支持 WASD）";
            RootBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xE8, 0x1F));
        }
        else
        {
            CtrlBanner.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x22, 0xFF, 0xE8, 0x1F));
            CtrlBannerText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC8, 0xD0, 0xDC));
            CtrlBannerText.Text = _globalWasdLocked
                ? "全局 WASD 已锁定：按住 CTRL + WASD / 方向键呼叫"
                : "按住 CTRL + 方向键 / 长按 WASD 呼叫支援";
            RootBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x88, 0xFF, 0xE8, 0x1F));
        }
    }

    private async void ShowTemporaryBanner(string message, bool isError)
    {
        CtrlBanner.Background = isError
            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0xA8, 0x24, 0x24))
            : new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0xFF, 0xE8, 0x1F));
        CtrlBannerText.Foreground = isError
            ? System.Windows.Media.Brushes.White
            : System.Windows.Media.Brushes.Black;
        CtrlBannerText.Text = message;

        await Task.Delay(2400);
        UpdateBannerVisual();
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

        FooterModeText.Text = enable ? "穿透中（托盘可恢复）" : "右键单项可管理";
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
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

    private void WasdLockBtn_Click(object sender, RoutedEventArgs e)
    {
        _globalWasdLocked = !_globalWasdLocked;
        WasdLockBtn.Opacity = _globalWasdLocked ? 1.0 : 0.55;
        WasdLockBtn.Background = _globalWasdLocked
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xE8, 0x1F))
            : new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        WasdLockBtn.Foreground = _globalWasdLocked
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x11, 0x14, 0x18))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xDC, 0xE2, 0xEC));
        UpdateBannerVisual();
    }

    private void CareerBtn_Click(object sender, RoutedEventArgs e)
    {
        OpenCareerBoard();
    }

    private void ClickThroughBtn_Click(object sender, RoutedEventArgs e)
    {
        ToggleClickThrough(!_isClickThrough);
    }

    private void SoundBtn_Click(object sender, RoutedEventArgs e)
    {
        _sound.IsEnabled = !_sound.IsEnabled;
        SoundBtn.Content = _sound.IsEnabled ? "♪" : "×";
        SoundBtn.Opacity = _sound.IsEnabled ? 1.0 : 0.45;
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
                "按住 Ctrl 仍可随时临时呼出搓球，双击右下角托盘图标可还原常驻。",
                Forms.ToolTipIcon.Info);
        }
    }

    private void RestoreFromTray()
    {
        _isMinimizedToTray = false;
        _autoHideVersion++;
        if (_isClickThrough) ToggleClickThrough(false);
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
        if (sender is MenuItem menuItem &&
            menuItem.Parent is ContextMenu menu &&
            menu.PlacementTarget is FrameworkElement element &&
            element.Tag is StratagemItemViewModel vm)
        {
            return vm;
        }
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
        if (sender is FrameworkElement fe && fe.Tag is StratagemItemViewModel vm)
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
        _isEditingSequence = true;
        _inputBuffer.Clear();
        _comboStopwatch.Reset();
        _armedStratagem = null;

        try
        {
            var editor = new SequenceEditorWindow(vm, _items, _sound)
            {
                Owner = this
            };
            if (editor.ShowDialog() == true && editor.ResultSequence.Count > 0)
            {
                vm.UpdateSequence(editor.ResultSequence);
                vm.CooldownSeconds = editor.ResultCooldownSeconds;
                if (vm.CooldownSeconds == 0)
                {
                    vm.ClearCooldown();
                }
                PersistCurrentRecords();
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
        if (vm == null) return;

        var otherSequences = _items
            .Where(i => i.Id != vm.Id)
            .Select(i => (IReadOnlyList<StratagemDirection>)i.Sequence);

        vm.UpdateSequence(SequenceGenerator.Generate(otherSequences));
        PersistCurrentRecords();
        _sound.PlayStep(3);
    }

    private void MenuRestoreOne_Click(object sender, RoutedEventArgs e)
    {
        var vm = GetItemFromMenu(sender);
        if (vm != null)
        {
            RestoreSingleItem(vm);
        }
    }

    #endregion

    #region 退出与返还兜底

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_restoreCompleted && _items.Count > 0)
        {
            e.Cancel = true;
            if (!_isRestoringAsync)
            {
                BeginGracefulClosingRestore();
            }
            return;
        }

        _isClosing = true;
        CleanupAndRestore();
        base.OnClosing(e);
    }

    private async void BeginGracefulClosingRestore()
    {
        _isRestoringAsync = true;
        _cooldownTimer.Stop();
        _keyboardHook?.Dispose();
        _keyboardHook = null;

        // 若处于最小化或鼠标穿透模式，先恢复可见不透明以展示“正在恢复超级图标，坚持住...”
        _isMinimizedToTray = false;
        if (Visibility != Visibility.Visible)
        {
            Show();
        }
        if (_isClickThrough)
        {
            ToggleClickThrough(false);
        }

        ClosingOverlay.Visibility = Visibility.Visible;
        var recordsSnapshot = _items.Select(i => i.ToRecord()).ToList();
        int total = recordsSnapshot.Count;
        ClosingProgressText.Text = $"准备恢复 {total} 个超级图标";

        // 省略号动态跳动计时器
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
            // 第一阶段：先批量取消隐藏/归还文件，速度更快
            for (int idx = 0; idx < recordsSnapshot.Count; idx++)
            {
                var rec = recordsSnapshot[idx];
                Dispatcher.Invoke(() =>
                {
                    ClosingProgressText.Text = $"正在恢复 ({idx + 1}/{total})：{rec.DisplayName}";
                });

                if (_vault.RestoreRecord(rec, out _, restoreDesktopPosition: false))
                {
                    if (rec.HasDesktopPosition)
                    {
                        restoredForPosition.Add(rec);
                    }
                }
                else
                {
                    remaining.Add(rec);
                }
            }

            // 第二阶段：待桌面刷新出图标后，统一精准放回原始像素坐标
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

            _vault.SaveRecords(remaining);
        });

        dotTimer.Stop();
        _items.Clear();
        _restoreCompleted = true;
        _isRestoringAsync = false;
        Close();
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        CleanupAndRestore();
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        if (!_isClosing && !_restoreCompleted)
        {
            RestoreAllOnExit();
        }
    }

    private void CleanupAndRestore()
    {
        SystemEvents.SessionEnding -= OnSessionEnding;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;

        _cooldownTimer.Stop();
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

        if (!_restoreCompleted)
        {
            RestoreAllOnExit();
        }
    }

    #endregion
}
