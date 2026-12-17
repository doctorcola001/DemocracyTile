using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using DemocracyCT.Models;

namespace DemocracyCT.Services;

/// <summary>
/// 负责收纳拖入的快捷方式：
/// 优先采用“原地隐藏模式”（设置 Hidden | System 属性，文件永不移动、关闭后原位秒回）；
/// 若原文件位于受保护目录（如公用桌面）无法修改属性，则自动回退到 Vault 暂存模式。
/// </summary>
public sealed class VaultService
{
    private const uint SHCNE_UPDATEITEM = 0x00002000;
    private const uint SHCNE_UPDATEDIR = 0x00001000;
    private const uint SHCNF_PATHW = 0x0005;
    private const uint SHCNF_FLUSH = 0x1000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string? dwItem1, string? dwItem2);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string BaseDirectory { get; }
    public string VaultDirectory { get; }
    public string ManifestPath { get; }

    private readonly object _syncLock = new();
    private bool _restoredAll;

    public VaultService()
    {
        BaseDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DemocracyCT");
        VaultDirectory = Path.Combine(BaseDirectory, "Vault");
        ManifestPath = Path.Combine(BaseDirectory, "manifest.json");

        Directory.CreateDirectory(VaultDirectory);
    }

    public string GetVaultFilePath(string vaultFileName)
        => Path.Combine(VaultDirectory, vaultFileName);

    public string GetActiveFilePath(StratagemRecord record)
        => record.UseHideMode ? record.OriginalPath : GetVaultFilePath(record.VaultFileName);

    public List<StratagemRecord> LoadRecords()
    {
        lock (_syncLock)
        {
            if (!File.Exists(ManifestPath))
            {
                return new List<StratagemRecord>();
            }

            try
            {
                string json = File.ReadAllText(ManifestPath);
                var records = JsonSerializer.Deserialize<List<StratagemRecord>>(json, JsonOptions)
                              ?? new List<StratagemRecord>();

                var valid = records
                    .Where(r => File.Exists(GetActiveFilePath(r)))
                    .ToList();

                if (valid.Count != records.Count)
                {
                    SaveRecordsLocked(valid);
                }

                return valid;
            }
            catch
            {
                return new List<StratagemRecord>();
            }
        }
    }

    public StratagemRecord CaptureShortcut(
        string sourcePath,
        IEnumerable<StratagemRecord> existingRecords,
        out string? errorMessage)
    {
        errorMessage = null;

        if (!File.Exists(sourcePath))
        {
            errorMessage = "仅支持拖入文件或快捷方式（不支持文件夹）。";
            return null!;
        }

        string fullSourcePath = Path.GetFullPath(sourcePath);

        if (fullSourcePath.StartsWith(VaultDirectory, StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "该快捷方式已在战略配备库中。";
            return null!;
        }

        var existingList = existingRecords.ToList();
        if (existingList.Any(r => string.Equals(r.OriginalPath, fullSourcePath, StringComparison.OrdinalIgnoreCase)))
        {
            errorMessage = "该快捷方式已在列表中，无需重复拖入。";
            return null!;
        }

        string ext = Path.GetExtension(fullSourcePath);
        string rawName = Path.GetFileNameWithoutExtension(fullSourcePath);
        if (string.IsNullOrWhiteSpace(rawName))
        {
            rawName = Path.GetFileName(fullSourcePath);
        }

        string id = Guid.NewGuid().ToString("N");
        var sequence = SequenceGenerator.Generate(existingList.Select(r => (IReadOnlyList<StratagemDirection>)r.Sequence));

        // 在隐藏/移动前先捕获该图标在 Windows 桌面上的原始像素坐标 (X, Y)
        bool hasPos = DesktopIconPositionService.TryCapturePosition(fullSourcePath, out int deskX, out int deskY);

        // 方案 1（首选）：原地隐藏模式（设置 Hidden | System 属性，文件留在原位）
        try
        {
            var originalAttrs = File.GetAttributes(fullSourcePath);
            var hiddenAttrs = originalAttrs | FileAttributes.Hidden | FileAttributes.System;
            File.SetAttributes(fullSourcePath, hiddenAttrs);
            NotifyShellChanged(fullSourcePath);

            return new StratagemRecord
            {
                Id = id,
                DisplayName = rawName,
                OriginalPath = fullSourcePath,
                VaultFileName = string.Empty,
                UseHideMode = true,
                OriginalAttributes = (int)originalAttrs,
                HasDesktopPosition = hasPos,
                DesktopX = deskX,
                DesktopY = deskY,
                Sequence = sequence
            };
        }
        catch (UnauthorizedAccessException)
        {
            // 受保护目录无法直接改属性，自动降级尝试 Vault 暂存模式
        }
        catch (Exception ex)
        {
            errorMessage = $"无法隐藏快捷方式：{ex.Message}";
            return null!;
        }

        // 方案 2（回退兜底）：Vault 移动模式
        string safeVaultFileName = $"{id}{ext}";
        string destPath = GetVaultFilePath(safeVaultFileName);

        try
        {
            MoveFileSafely(fullSourcePath, destPath);
            NotifyShellChanged(fullSourcePath);
        }
        catch (Exception ex)
        {
            errorMessage = $"无法收纳快捷方式（可能缺少权限或文件被占用）：{ex.Message}";
            return null!;
        }

        return new StratagemRecord
        {
            Id = id,
            DisplayName = rawName,
            OriginalPath = fullSourcePath,
            VaultFileName = safeVaultFileName,
            UseHideMode = false,
            OriginalAttributes = 0,
            HasDesktopPosition = hasPos,
            DesktopX = deskX,
            DesktopY = deskY,
            Sequence = sequence
        };
    }

    public void SaveRecords(IEnumerable<StratagemRecord> records)
    {
        lock (_syncLock)
        {
            SaveRecordsLocked(records.ToList());
        }
    }

    public bool RestoreRecord(StratagemRecord record, out string? errorMessage, bool restoreDesktopPosition = true)
    {
        errorMessage = null;
        string? restoredFilePath = null;

        if (record.UseHideMode)
        {
            if (!File.Exists(record.OriginalPath))
            {
                return true;
            }

            try
            {
                var targetAttrs = (FileAttributes)record.OriginalAttributes;
                // 确保彻底去掉隐藏与系统标记，若原始属性为空则设为 Normal
                targetAttrs &= ~(FileAttributes.Hidden | FileAttributes.System);
                if (targetAttrs == 0)
                {
                    targetAttrs = FileAttributes.Normal;
                }

                File.SetAttributes(record.OriginalPath, targetAttrs);
                NotifyShellChanged(record.OriginalPath);
                restoredFilePath = record.OriginalPath;
            }
            catch (Exception ex)
            {
                errorMessage = $"取消隐藏 {record.DisplayName} 失败：{ex.Message}";
                return false;
            }
        }
        else
        {
            // Vault 回退模式的返还逻辑
            string vaultPath = GetVaultFilePath(record.VaultFileName);
            if (!File.Exists(vaultPath))
            {
                return true;
            }

            if (TryMoveToDestination(vaultPath, record.OriginalPath, out string? actualPath, out string? firstError))
            {
                NotifyShellChanged(actualPath!);
                restoredFilePath = actualPath;
            }
            else
            {
                // 若原目录为公用桌面等无写权限目录，自动无缝降级返还至当前用户的个人桌面
                string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string fallbackOriginal = Path.Combine(userDesktop, Path.GetFileName(record.OriginalPath));
                if (!string.Equals(Path.GetDirectoryName(record.OriginalPath), userDesktop, StringComparison.OrdinalIgnoreCase) &&
                    TryMoveToDestination(vaultPath, fallbackOriginal, out string? fallbackActual, out _))
                {
                    NotifyShellChanged(fallbackActual!);
                    restoredFilePath = fallbackActual;
                }
                else
                {
                    errorMessage = $"返还 {record.DisplayName} 失败：{firstError}";
                    return false;
                }
            }
        }

        if (restoreDesktopPosition && record.HasDesktopPosition && !string.IsNullOrEmpty(restoredFilePath))
        {
            DesktopIconPositionService.TryRestorePosition(restoredFilePath, record.DesktopX, record.DesktopY);
        }

        return true;
    }

    public void RestoreDesktopPositionOnly(StratagemRecord record)
    {
        if (!record.HasDesktopPosition) return;
        string path = File.Exists(record.OriginalPath)
            ? record.OriginalPath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.GetFileName(record.OriginalPath));
        DesktopIconPositionService.TryRestorePosition(path, record.DesktopX, record.DesktopY);
    }

    public int RestoreAll(IEnumerable<StratagemRecord> currentRecords)
    {
        lock (_syncLock)
        {
            if (_restoredAll)
            {
                return 0;
            }
            _restoredAll = true;

            int restoredCount = 0;
            var remaining = new List<StratagemRecord>();

            foreach (var record in currentRecords)
            {
                if (RestoreRecord(record, out _))
                {
                    restoredCount++;
                }
                else
                {
                    remaining.Add(record);
                }
            }

            SaveRecordsLocked(remaining);
            return restoredCount;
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
                WorkingDirectory = Path.GetDirectoryName(record.OriginalPath) ?? VaultDirectory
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

    private static void NotifyShellChanged(string filePath)
    {
        try
        {
            SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSH, filePath, null);
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSH, dir, null);
            }
        }
        catch
        {
            // 忽略桌面通知异常
        }
    }

    private static bool TryMoveToDestination(string vaultPath, string preferredPath, out string? actualPath, out string? errorMessage)
    {
        actualPath = null;
        errorMessage = null;
        try
        {
            string targetPath = ResolveRestoreTargetPath(preferredPath);
            string? targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir) && !Directory.Exists(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }

            MoveFileSafely(vaultPath, targetPath);
            actualPath = targetPath;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    private void SaveRecordsLocked(List<StratagemRecord> records)
    {
        try
        {
            string tmpPath = ManifestPath + ".tmp";
            string json = JsonSerializer.Serialize(records, JsonOptions);
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, ManifestPath, overwrite: true);
        }
        catch
        {
            // 忽略退出时的写入异常
        }
    }

    private static void MoveFileSafely(string source, string destination)
    {
        try
        {
            File.Move(source, destination, overwrite: false);
        }
        catch (IOException)
        {
            File.Copy(source, destination, overwrite: false);
            if (File.Exists(destination))
            {
                File.Delete(source);
            }
        }
    }

    private static string ResolveRestoreTargetPath(string originalPath)
    {
        if (!File.Exists(originalPath))
        {
            return originalPath;
        }

        string dir = Path.GetDirectoryName(originalPath)
                     ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string name = Path.GetFileNameWithoutExtension(originalPath);
        string ext = Path.GetExtension(originalPath);

        for (int i = 1; i <= 99; i++)
        {
            string candidate = Path.Combine(dir, $"{name} (已返还 {i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(dir, $"{name}_{Guid.NewGuid():N}{ext}");
    }
}
