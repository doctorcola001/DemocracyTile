using System.Diagnostics;
using System.IO;
using System.Text.Json;
using DemocracyCT.Models;

namespace DemocracyCT.Services;

public sealed class VaultService
{
    public static readonly string Config = Path.Combine(AppContext.BaseDirectory, "config");
    private static readonly string Manifest = Path.Combine(Config, "manifest.json");
    private static readonly string Links = Path.Combine(Config, "shortcuts");

    public VaultService() => Directory.CreateDirectory(Links);

    private static string? Backup(StratagemRecord record)
    {
        string ext = Path.GetExtension(record.OriginalPath).ToLowerInvariant();
        return ext is ".lnk" or ".url" && Guid.TryParseExact(record.Id, "N", out var id)
            ? Path.Combine(Links, $"{id:N}{ext}") : null;
    }

    public string GetActiveFilePath(StratagemRecord record) => File.Exists(record.OriginalPath)
        ? record.OriginalPath : Backup(record) ?? record.OriginalPath;

    public List<StratagemRecord> LoadRecords() => File.Exists(Manifest)
        ? JsonSerializer.Deserialize<List<StratagemRecord>>(File.ReadAllText(Manifest)) ?? [] : [];

    public void SaveRecords(IEnumerable<StratagemRecord> records)
    {
        File.WriteAllText(Manifest + ".tmp", JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(Manifest + ".tmp", Manifest, true);
    }

    public void RemoveBackup(StratagemRecord record)
    {
        if (Backup(record) is string path) File.Delete(path);
    }

    public StratagemRecord? CaptureShortcut(
        string sourcePath,
        IEnumerable<StratagemRecord> existingRecords,
        string? groupId,
        out string? errorMessage)
    {
        errorMessage = null;

        if (!File.Exists(sourcePath))
        {
            errorMessage = "仅支持拖入文件或快捷方式（不支持文件夹）。";
            return null;
        }

        string fullSourcePath = Path.GetFullPath(sourcePath);

        if (fullSourcePath.StartsWith(Links + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "该快捷方式已在战略配备库中。";
            return null;
        }

        var existingList = existingRecords.ToList();
        if (existingList.Any(r => string.Equals(r.OriginalPath, fullSourcePath, StringComparison.OrdinalIgnoreCase)))
        {
            errorMessage = "该快捷方式已在列表中，无需重复拖入。";
            return null;
        }


        string rawName = Path.GetFileNameWithoutExtension(fullSourcePath);
        if (string.IsNullOrWhiteSpace(rawName))
        {
            rawName = Path.GetFileName(fullSourcePath);
        }

        string id = Guid.NewGuid().ToString("N");
        var sequence = SequenceGenerator.Generate(existingList.Where(r => r.GroupId == groupId).Select(r => (IReadOnlyList<StratagemDirection>)r.Sequence));

        var record = new StratagemRecord { Id = id, GroupId = groupId, DisplayName = rawName, OriginalPath = fullSourcePath, Sequence = sequence };
        try
        {
            if (Backup(record) is string path) File.Copy(fullSourcePath, path);
            return record;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errorMessage = "无法复制快捷方式：" + ex.Message;
            return null;
        }
    }

    public bool LaunchRecord(StratagemRecord record, out string? errorMessage)
    {
        errorMessage = null;
        string launchPath = GetActiveFilePath(record);
        if (!File.Exists(launchPath))
        {
            errorMessage = $"找不到快捷方式：{record.DisplayName}";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = launchPath,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(launchPath)
            };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"呼叫 {record.DisplayName} 失败：{ex.Message}";
            return false;
        }
    }

}