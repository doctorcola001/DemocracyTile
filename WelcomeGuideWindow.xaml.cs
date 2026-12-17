using System.Windows;
using System.Windows.Input;

namespace DemocracyCT;

public partial class WelcomeGuideWindow : Window
{
    public bool DontShowAgain => DontShowAgainCheck.IsChecked == true;

    public WelcomeGuideWindow(bool isManualOpen = false)
    {
        InitializeComponent();
        if (isManualOpen)
        {
            DontShowAgainCheck.Visibility = Visibility.Collapsed;
        }
    }

    private void ConfirmBtn_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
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
