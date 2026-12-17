using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DemocracyCT.Services;

namespace DemocracyCT;

public partial class DeployToastWindow : Window
{
    private readonly int _targetScore;
    private readonly Stopwatch _rollWatch = new();
    private const double RollDurationSeconds = 0.52;
    private bool _rolling;
    private bool _closing;

    public DeployToastWindow(string appName, int keyCount, double elapsedSeconds, int score)
    {
        InitializeComponent();

        _targetScore = score;
        AppNameText.Text = appName;
        KeysText.Text = $"{keyCount} 键";
        TimeText.Text = $"{elapsedSeconds:F2}s";
        ScoreText.Text = "+0";

        Loaded += DeployToastWindow_Loaded;
    }

    private void DeployToastWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // 设置为工具窗口 + 全鼠标穿透，绝不抢焦点、绝不挡点击
        WindowHelper.ConfigureAsHudToolWindow(this);
        WindowHelper.SetClickThrough(this, true);

        // 定位到主屏幕水平正中、垂直靠下
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - ActualWidth) / 2.0;
        Top = workArea.Bottom - ActualHeight - 76.0;

        PlayEntranceAndScoreRoll();
    }

    private async void PlayEntranceAndScoreRoll()
    {
        // 上浮淡入动画
        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        var slideUp = new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        ToastCard.BeginAnimation(OpacityProperty, fadeIn);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, slideUp);

        // 启动 60fps+ 丝滑快速滚动数字动画
        _rolling = true;
        _rollWatch.Restart();
        CompositionTarget.Rendering += OnRendering;

        // 展示 2.4 秒后优雅淡出
        await Task.Delay(2400);
        BeginDismiss();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_rolling) return;

        double t = Math.Clamp(_rollWatch.Elapsed.TotalSeconds / RollDurationSeconds, 0.0, 1.0);
        // 三次缓出曲线：开头飞速狂飙，接近目标值精准刹停
        double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
        int current = (int)Math.Round(_targetScore * eased);
        ScoreText.Text = $"+{current:N0}";

        if (t >= 1.0)
        {
            ScoreText.Text = $"+{_targetScore:N0}";
            StopRolling();
        }
    }

    private void StopRolling()
    {
        if (!_rolling) return;
        _rolling = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    public void BeginDismiss()
    {
        if (_closing) return;
        _closing = true;
        StopRolling();

        var fadeOut = new DoubleAnimation(ToastCard.Opacity, 0, TimeSpan.FromMilliseconds(240));
        fadeOut.Completed += (_, _) => Close();
        ToastCard.BeginAnimation(OpacityProperty, fadeOut);
    }

    protected override void OnClosed(EventArgs e)
    {
        StopRolling();
        base.OnClosed(e);
    }
}
