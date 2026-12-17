using System.IO;
using System.Text.Json;

namespace DemocracyCT.Services;

public sealed class DeployHistoryEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string AppName { get; set; } = string.Empty;
    public int KeyCount { get; set; }
    public double ElapsedSeconds { get; set; }
    public int Score { get; set; }

    public string TimeDisplay => $"{ElapsedSeconds:F2}s";
    public string ScoreDisplay => $"+{Score:N0}";
    public string DateDisplay => Timestamp.ToString("MM-dd HH:mm");
}

public sealed class CareerStatsData
{
    public long TotalScore { get; set; }
    public int TotalDeploys { get; set; }
    public long TotalKeysPressed { get; set; }
    public double TotalComboSeconds { get; set; }
    public int BestSingleScore { get; set; }
    public double FastestTimeSeconds { get; set; }
    public string FastestAppName { get; set; } = string.Empty;
    public int FastestKeyCount { get; set; }
    public Dictionary<string, int> AppDeployCounts { get; set; } = new();
    public List<DeployHistoryEntry> RecentHistory { get; set; } = new();
}

/// <summary>
/// 生涯计分板数据服务与评分计算器（持久化在 %LocalAppData%\DemocracyCT\career_stats.json）。
/// </summary>
public sealed class CareerStatsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _statsPath;
    private readonly object _lock = new();

    public CareerStatsData Data { get; private set; }

    public CareerStatsService()
    {
        string baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DemocracyCT");
        Directory.CreateDirectory(baseDir);
        _statsPath = Path.Combine(baseDir, "career_stats.json");
        Data = Load();
    }

    /// <summary>
    /// 根据按键数量和耗时计算本次搓球得分：
    /// 基础分 = 按键数 × 50，速度奖 = round((按键数 / max(耗时, 0.12)) × 38)。
    /// </summary>
    public static int CalculateScore(int keyCount, double elapsedSeconds)
    {
        int safeKeys = Math.Max(1, keyCount);
        double safeTime = Math.Max(0.12, elapsedSeconds);
        int baseScore = safeKeys * 50;
        int speedBonus = (int)Math.Round((safeKeys / safeTime) * 38.0);
        return Math.Max(100, baseScore + speedBonus);
    }

    public static string GetRankTitle(long totalScore) => totalScore switch
    {
        < 1_000 => "CADET // 超级地球新兵",
        < 5_000 => "SPACE CADET // 太空新兵",
        < 15_000 => "SERGEANT // 民主中士",
        < 35_000 => "CHIEF // 战术军士长",
        < 75_000 => "HELLDIVER // 绝地潜兵",
        < 150_000 => "STAR MARSHAL // 星际元帅",
        < 300_000 => "SKULL ADMIRAL // 骷髅上将",
        _ => "SUPER PRIVATE // 超级地球传奇"
    };

    public DeployHistoryEntry RecordDeploy(string appName, int keyCount, double elapsedSeconds)
    {
        int score = CalculateScore(keyCount, elapsedSeconds);
        var entry = new DeployHistoryEntry
        {
            Timestamp = DateTime.Now,
            AppName = appName,
            KeyCount = keyCount,
            ElapsedSeconds = Math.Round(elapsedSeconds, 3),
            Score = score
        };

        lock (_lock)
        {
            Data.TotalScore += score;
            Data.TotalDeploys += 1;
            Data.TotalKeysPressed += keyCount;
            Data.TotalComboSeconds += elapsedSeconds;

            if (score > Data.BestSingleScore)
            {
                Data.BestSingleScore = score;
            }

            if (Data.FastestTimeSeconds <= 0 || elapsedSeconds < Data.FastestTimeSeconds)
            {
                Data.FastestTimeSeconds = Math.Round(elapsedSeconds, 3);
                Data.FastestAppName = appName;
                Data.FastestKeyCount = keyCount;
            }

            if (Data.AppDeployCounts.TryGetValue(appName, out int count))
            {
                Data.AppDeployCounts[appName] = count + 1;
            }
            else
            {
                Data.AppDeployCounts[appName] = 1;
            }

            Data.RecentHistory.Insert(0, entry);
            if (Data.RecentHistory.Count > 20)
            {
                Data.RecentHistory.RemoveRange(20, Data.RecentHistory.Count - 20);
            }

            SaveLocked();
        }

        return entry;
    }

    public void ResetAll()
    {
        lock (_lock)
        {
            Data = new CareerStatsData();
            SaveLocked();
        }
    }

    private CareerStatsData Load()
    {
        try
        {
            if (File.Exists(_statsPath))
            {
                string json = File.ReadAllText(_statsPath);
                return JsonSerializer.Deserialize<CareerStatsData>(json, JsonOptions) ?? new CareerStatsData();
            }
        }
        catch
        {
            // 忽略损坏文件
        }
        return new CareerStatsData();
    }

    private void SaveLocked()
    {
        try
        {
            string tmp = _statsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Data, JsonOptions));
            File.Move(tmp, _statsPath, overwrite: true);
        }
        catch
        {
            // 忽略写入异常
        }
    }
}
