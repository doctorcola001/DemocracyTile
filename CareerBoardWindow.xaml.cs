using System.Windows;
using System.Windows.Input;
using DemocracyCT.Services;

namespace DemocracyCT;

public partial class CareerBoardWindow : Window
{
    private readonly CareerStatsService _stats;

    public CareerBoardWindow(CareerStatsService stats)
    {
        InitializeComponent();
        _stats = stats;
        RefreshView();
    }

    public void RefreshView()
    {
        var d = _stats.Data;
        RankText.Text = CareerStatsService.GetRankTitle(d.TotalScore);
        TotalScoreText.Text = d.TotalScore.ToString("N0");
        BestScoreText.Text = d.BestSingleScore > 0 ? $"+{d.BestSingleScore:N0}" : "0";
        TotalDeploysText.Text = $"{d.TotalDeploys:N0} 次";
        TotalKeysText.Text = $"{d.TotalKeysPressed:N0} 键";

        if (d.FastestTimeSeconds > 0)
        {
            FastestText.Text = $"{d.FastestTimeSeconds:F2}s";
            FastestDetailText.Text = $"{d.FastestAppName}（{d.FastestKeyCount}键）";
        }
        else
        {
            FastestText.Text = "--";
            FastestDetailText.Text = "暂无记录";
        }

        if (d.TotalDeploys > 0 && d.TotalComboSeconds > 0)
        {
            double keysPerSec = d.TotalKeysPressed / d.TotalComboSeconds;
            double avgSec = d.TotalComboSeconds / d.TotalDeploys;
            AvgSpeedText.Text = $"{keysPerSec:F1} 键/秒";
            AvgTimeText.Text = $"平均耗时 {avgSec:F2}s";
        }
        else
        {
            AvgSpeedText.Text = "--";
            AvgTimeText.Text = "平均耗时 --";
        }

        HistoryList.ItemsSource = null;
        HistoryList.ItemsSource = d.RecentHistory;
        bool hasHistory = d.RecentHistory.Count > 0;
        EmptyHistoryText.Visibility = hasHistory ? Visibility.Collapsed : Visibility.Visible;
        HistoryScroll.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResetBtn_Click(object sender, RoutedEventArgs e)
    {
        var result = System.Windows.MessageBox.Show(
            this,
            "确定要清空全部生涯积分与历史呼叫记录吗？此操作无法撤销。",
            "重置生涯计分板",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            _stats.ResetAll();
            RefreshView();
        }
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}
