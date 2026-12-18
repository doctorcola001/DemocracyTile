using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DemocracyCT;

public partial class MainWindow
{
    private bool _panelManuallyExpanded;
    private bool _panelOpen;
    private int _panelAnimationVersion;
    private System.Windows.Point? _headerPress;

    private void UpdatePanelVisibility()
    {
        bool open = _isCtrlActive || _panelManuallyExpanded;
        if (open == _panelOpen) return;
        _panelOpen = open;
        int version = ++_panelAnimationVersion;
        const double offset = -420;
        double slope = Math.Tan(PanelCurve.AngleY * Math.PI / 180);
        bool wasCollapsed = PanelViewport.Visibility != Visibility.Visible;
        if (open && wasCollapsed)
        {
            RefreshCards();
            PanelViewport.Visibility = Visibility.Visible;
            // Allocate the expanded transparent window before sliding its contents into view.
            UpdateLayout();
        }
        double fromX = wasCollapsed ? offset : PanelSlide.X;
        double fromY = wasCollapsed ? offset * slope : PanelSlide.Y;
        double fromOpacity = wasCollapsed ? 0 : PanelMotion.Opacity;
        double toX = open ? 0 : offset;
        double toY = open ? 0 : offset * slope;
        double toOpacity = open ? 1 : 0;

        // Snapshot before removing old clocks. Final base values make the panel visible even
        // after animation clocks expire; rapid toggles start at the current visual position.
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
            if (_isClosing || version != _panelAnimationVersion) return;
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
