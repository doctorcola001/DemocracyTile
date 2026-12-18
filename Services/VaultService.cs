using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using DemocracyCT.Models;

namespace DemocracyCT.Services;

/// <summary>
/// 负责收纳拖入的桌面快捷方式（仅支持 .lnk / .url）：
/// - 首选原地隐藏模式：记录原始桌面坐标 (X, Y) 后设置 Hidden | System 属性，文件留在原位；
/// - 若遇受保护目录（如公用桌面）无法修改属性，自动回退 Vault 移动模式；
/// - 卸载或关闭磁贴时安全取消隐藏/归还，并将图标精准放回原桌面坐标。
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

    public static readonly string Config = ResolveConfigDirectory();
    private static readonly string Manifest = Path.Combine(Config, "manifest.json");
    private static readonly string VaultDir = Path.Combine(Config, "vault");

    private static string ResolveConfigDirectory()
    {
        // 安装在 Program Files 等系统受保护目录时，直接使用 %LocalAppData%\DemocracyCT（可写且自动继承 v1.x 生涯战绩）
        string localFallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DemocracyCT");

        string portableCandidate = Path.Combine(AppContext.BaseDirectory, "config");
        try
        {
            string baseDir = Path.GetFullPath(AppContext.BaseDirectory);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            bool inProgramFiles =
                (!string.IsNullOrEmpty(pf) && baseDir.StartsWith(pf, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(pf86) && baseDir.StartsWith(pf86, StringComparison.OrdinalIgnoreCase));

            if (!inProgramFiles)
            {
                Directory.CreateDirectory(portableCandidate);
                string probe = Path.Combine(portableCandidate, ".write_probe");
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);
                return portableCandidate;
            }
        }
        catch
        {
            // 程序目录不可写时自动回退至 LocalAppData
        }

        Directory.CreateDirectory(localFallback);
        return localFallback;
    }

    private readonly object _syncLock = new();
    private bool _restoredAll;

    public VaultService()
    {
        Directory.CreateDirectory(VaultDir);
    }

    public string GetVaultFilePath(string vaultFileName)
        => Path.Combine(VaultDir, vaultFileName);

    public string GetActiveFilePath(StratagemRecord record)
    {
        if (record.IsGroup) return string.Empty;
        return record.UseHideMode || string.IsNullOrWhiteSpace(record.VaultFileName)
            ? record.OriginalPath
            : GetVaultFilePath(record.VaultFileName);
    }

    public List<StratagemRecord> LoadRecords()
    {
        lock (_syncLock)
        {
            if (!File.Exists(Manifest)) return new List<StratagemRecord>();

            try
            {
                var records = JsonSerializer.Deserialize<List<StratagemRecord>>(File.ReadAllText(Manifest), JsonOptions)
                              ?? new List<StratagemRecord>();

                var valid = records
                    .Where(r => r.IsGroup || File.Exists(GetActiveFilePath(r)))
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

    public void SaveRecords(IEnumerable<StratagemRecord> records)
    {
        lock (_syncLock)
        {
            SaveRecordsLocked(records.ToList());
        }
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
            errorMessage = "仅支持拖入桌面快捷方式（.lnk / .url），不支持文件夹。";
            return null;
        }

        string fullSourcePath = Path.GetFullPath(sourcePath);
        string ext = Path.GetExtension(fullSourcePath).ToLowerInvariant();
        if (ext is not (".lnk" or ".url"))
        {
            errorMessage = "仅支持拖入快捷方式（.lnk / .url），请勿直接拖入 .exe 本体。";
            return null;
        }

        if (fullSourcePath.StartsWith(VaultDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "该快捷方式已在战略配备库中。";
            return null;
        }

        var existingList = existingRecords.ToList();
        if (existingList.Any(r => !r.IsGroup && string.Equals(r.OriginalPath, fullSourcePath, StringComparison.OrdinalIgnoreCase)))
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
        var sequence = SequenceGenerator.Generate(
            existingList.Where(r => r.GroupId == groupId).Select(r => (IReadOnlyList<StratagemDirection>)r.Sequence));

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
                GroupId = groupId,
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
            // 受保护目录（如公用桌面）无法改属性，自动降级至 Vault 暂存模式
        }
        catch (Exception ex)
        {
            errorMessage = $"无法隐藏快捷方式：{ex.Message}";
            return null;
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
            return null;
        }

        return new StratagemRecord
        {
            Id = id,
            GroupId = groupId,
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

    public bool RestoreRecord(StratagemRecord record, out string? errorMessage, bool restoreDesktopPosition = true)
    {
        errorMessage = null;
        if (record.IsGroup) return true;

        string? restoredFilePath = null;

        if (record.UseHideMode || string.IsNullOrWhiteSpace(record.VaultFileName))
        {
            if (!File.Exists(record.OriginalPath))
            {
                return true;
            }

            try
            {
                var targetAttrs = (FileAttributes)record.OriginalAttributes;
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
        if (record.IsGroup || !record.HasDesktopPosition) return;
        string path = File.Exists(record.OriginalPath)
            ? record.OriginalPath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.GetFileName(record.OriginalPath));
        DesktopIconPositionService.TryRestorePosition(path, record.DesktopX, record.DesktopY);
    }

    public int RestoreAll(IEnumerable<StratagemRecord> currentRecords)
    {
        lock (_syncLock)
        {
            if (_restoredAll) return 0;
            _restoredAll = true;

            int restoredCount = 0;
            var remaining = new List<StratagemRecord>();

            foreach (var record in currentRecords)
            {
                if (record.IsGroup) continue;
                if (RestoreRecord(record, out _, restoreDesktopPosition: true))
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
                WorkingDirectory = Path.GetDirectoryName(record.OriginalPath) ?? VaultDir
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
            Directory.CreateDirectory(Config);
            string tmpPath = Manifest + ".tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(records, JsonOptions));
            File.Move(tmpPath, Manifest, overwrite: true);
        }
        catch
        {
            // 忽略退出时写入异常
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
        if (!File.Exists(originalPath)) return originalPath;

        string dir = Path.GetDirectoryName(originalPath)
                     ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string name = Path.GetFileNameWithoutExtension(originalPath);
        string ext = Path.GetExtension(originalPath);

        for (int i = 1; i <= 99; i++)
        {
            string candidate = Path.Combine(dir, $"{name} (已返还 {i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }

        return Path.Combine(dir, $"{name}_{Guid.NewGuid():N}{ext}");
    }
}
