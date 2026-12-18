using System.IO;
using System.Text.Json;

namespace DemocracyCT.Services;

public sealed class AppSettingsData
{
    public string Trigger { get; set; } = "Ctrl";
    public bool Sound { get; set; } = true;
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public double HudScale { get; set; } = 1;
    public double Curvature { get; set; }
    public double HudGray { get; set; } = .2;
    public double HudOpacity { get; set; } = .8;
    public double HudFrost { get; set; } = .5;
    public bool ClickThrough { get; set; }
    public List<ProgramRule> Blocklist { get; set; } = [];
    public bool AlwaysOnTop { get; set; } = true;
    public bool GlobalWasd { get; set; }
    public bool KeepIconsWhenCollapsed { get; set; }
    public bool HasSeenWelcomeGuide { get; set; }
}

public sealed class AppSettingsService
{
    private readonly string _settingsPath;

    public AppSettingsData Data { get; private set; }

    public AppSettingsService()
    {
        string baseDir = VaultService.Config;
        Directory.CreateDirectory(baseDir);
        _settingsPath = Path.Combine(baseDir, "settings.json");
        Data = Load();
    }

    public void MarkWelcomeGuideSeen()
    {
        Data.HasSeenWelcomeGuide = true;
        Save();
    }

    private AppSettingsData Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                return JsonSerializer.Deserialize<AppSettingsData>(File.ReadAllText(_settingsPath))
                       ?? new AppSettingsData();
            }
        }
        catch
        {
            // 忽略异常
        }
        return new AppSettingsData();
    }

    public void Save()
    {
        File.WriteAllText(_settingsPath + ".tmp", JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(_settingsPath + ".tmp", _settingsPath, true);
    }
}
