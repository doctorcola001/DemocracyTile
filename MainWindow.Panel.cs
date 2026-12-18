using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DemocracyCT;

public partial class MainWindow
{
    private const double ExpandedPanelWidth = 395;
    private const double CompactPanelWidth = 128;

    public static readonly DependencyProperty IsCompactIconsOnlyProperty = DependencyProperty.Register(
        nameof(IsCompactIconsOnly),
        typeof(bool),
        typeof(MainWindow),
        new PropertyMetadata(false));

    public bool IsCompactIconsOnly
    {
        get => (bool)GetValue(IsCompactIconsOnlyProperty);
        set => SetValue(IsCompactIconsOnlyProperty, value);
    }

    private bool _panelManuallyExpanded;
    private bool _panelOpen;
    private int _panelAnimationVersion;
    private System.Windows.Point? _headerPress;

    private void SyncPanelCollapseMode()
    {
        bool open = _isCtrlActive || _panelManuallyExpanded;
        bool compactMode = !open && _settings.Data.KeepIconsWhenCollapsed && _items.Count > 0;

        if (compactMode)
        {
            StopPanelAnimation();
            _panelOpen = false;
            IsCompactIconsOnly = true;
            PanelHost.Width = CompactPanelWidth;
            PanelSlide.X = 0;
            PanelSlide.Y = 0;
            PanelMotion.Opacity = 1;
            PanelMotion.IsHitTestVisible = true;
            if (PanelViewport.Visibility != Visibility.Visible)
            {
                RefreshCards();
                PanelViewport.Visibility = Visibility.Visible;
            }
            return;
        }

        IsCompactIconsOnly = false;
        PanelHost.Width = ExpandedPanelWidth;
        UpdatePanelVisibility(force: true);
    }

    private void UpdatePanelVisibility(bool force = false)
    {
        bool open = _isCtrlActive || _panelManuallyExpanded;

        // 保留图标方框模式：使用与整行收起一致的 180ms CubicEase 平滑宽度伸缩动效
        if (_settings.Data.KeepIconsWhenCollapsed && _items.Count > 0)
        {
            if (!force && open == _panelOpen && PanelViewport.Visibility == Visibility.Visible)
            {
                return;
            }

            _panelOpen = open;
            int version = ++_panelAnimationVersion;

            PanelSlide.BeginAnimation(TranslateTransform.XProperty, null);
            PanelSlide.BeginAnimation(TranslateTransform.YProperty, null);
            PanelMotion.BeginAnimation(OpacityProperty, null);
            PanelSlide.X = 0;
            PanelSlide.Y = 0;
            PanelMotion.Opacity = 1;
            PanelMotion.IsHitTestVisible = true;

            if (PanelViewport.Visibility != Visibility.Visible)
            {
                RefreshCards();
                PanelViewport.Visibility = Visibility.Visible;
                UpdateLayout();
            }

            // 展开时先显示名称与箭头，再平滑拉宽面板；半收起时先平滑缩窄，完成后再切为纯图标状态
            if (open)
            {
                IsCompactIconsOnly = false;
            }

            double fromWidth = PanelHost.ActualWidth > 0 ? PanelHost.ActualWidth : (open ? CompactPanelWidth : ExpandedPanelWidth);
            double toWidth = open ? ExpandedPanelWidth : CompactPanelWidth;

            PanelHost.BeginAnimation(FrameworkElement.WidthProperty, null);
            PanelHost.Width = toWidth;

            var widthAnim = new DoubleAnimation(fromWidth, toWidth, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn },
                FillBehavior = FillBehavior.Stop
            };
            widthAnim.Completed += (_, _) =>
            {
                if (_isClosing || version != _panelAnimationVersion) return;
                if (!open)
                {
                    IsCompactIconsOnly = true;
                }
            };
            PanelHost.BeginAnimation(FrameworkElement.WidthProperty, widthAnim);
            return;
        }

        // 整行收起模式：平滑左滑展开/隐藏
        PanelHost.BeginAnimation(FrameworkElement.WidthProperty, null);
        IsCompactIconsOnly = false;
        PanelHost.Width = ExpandedPanelWidth;

        if (!force && open == _panelOpen) return;
        _panelOpen = open;
        int slideVersion = ++_panelAnimationVersion;
        const double offset = -420;
        double slope = Math.Tan(PanelCurve.AngleY * Math.PI / 180);
        bool wasCollapsed = PanelViewport.Visibility != Visibility.Visible;
        if (open && wasCollapsed)
        {
            RefreshCards();
            PanelViewport.Visibility = Visibility.Visible;
            UpdateLayout();
        }
        double fromX = wasCollapsed ? offset : PanelSlide.X;
        double fromY = wasCollapsed ? offset * slope : PanelSlide.Y;
        double fromOpacity = wasCollapsed ? 0 : PanelMotion.Opacity;
        double toX = open ? 0 : offset;
        double toY = open ? 0 : offset * slope;
        double toOpacity = open ? 1 : 0;

        PanelSlide.BeginAnimation(TranslateTransform.XProperty, null);
        PanelSlide.BeginAnimation(TranslateTransform.YProperty, null);
        PanelMotion.BeginAnimation(OpacityProperty, null);
        PanelSlide.X = toX;
        PanelSlide.Y = toY;
        PanelMotion.Opacity = toOpacity;
        PanelMotion.IsHitTestVisible = open;
        var duration = TimeSpan.FromMilliseconds(180);
        var easing = new CubicEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn };
        DoubleAnimation Slide(double from, double to) => new(from, to, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        var x = Slide(fromX, toX);
        x.Completed += (_, _) =>
        {
            if (_isClosing || slideVersion != _panelAnimationVersion) return;
            if (!open)
            {
                PanelViewport.Visibility = Visibility.Collapsed;
                RefreshCards();
            }
        };
        PanelSlide.BeginAnimation(TranslateTransform.XProperty, x);
        PanelSlide.BeginAnimation(TranslateTransform.YProperty, Slide(fromY, toY));
        PanelMotion.BeginAnimation(OpacityProperty, Slide(fromOpacity, toOpacity));
    }

    private void StopPanelAnimation()
    {
        ++_panelAnimationVersion;
        PanelHost.BeginAnimation(FrameworkElement.WidthProperty, null);
        PanelSlide.BeginAnimation(TranslateTransform.XProperty, null);
        PanelSlide.BeginAnimation(TranslateTransform.YProperty, null);
        PanelMotion.BeginAnimation(OpacityProperty, null);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _headerPress = PointToScreen(e.GetPosition(this));
        Header.CaptureMouse();
        e.Handled = true;
    }

    private void Header_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_headerPress is not System.Windows.Point start || e.LeftButton != MouseButtonState.Pressed) return;
        var now = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        if (Math.Abs(now.X - start.X) < SystemParameters.MinimumHorizontalDragDistance * dpi.DpiScaleX &&
            Math.Abs(now.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance * dpi.DpiScaleY) return;
        _headerPress = null;
        Header.ReleaseMouseCapture();
        DragMove();
        RememberPosition();
        e.Handled = true;
    }

    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool clicked = _headerPress.HasValue;
        _headerPress = null;
        Header.ReleaseMouseCapture();
        if (clicked)
        {
            _panelManuallyExpanded = !_panelOpen;
            UpdatePanelVisibility();
        }
        e.Handled = true;
    }

    private void Header_LostCapture(object sender, System.Windows.Input.MouseEventArgs e) => _headerPress = null;
}
