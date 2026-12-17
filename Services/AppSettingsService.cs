using System.IO;
using System.Text.Json;

namespace DemocracyCT.Services;

public sealed class AppSettingsData
{
    public bool HasSeenWelcomeGuide { get; set; }
}

public sealed class AppSettingsService
{
    private readonly string _settingsPath;

    public AppSettingsData Data { get; private set; }

    public AppSettingsService()
    {
        string baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DemocracyCT");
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

    private void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // 忽略异常
        }
    }
}
