using System.IO;
using System.Windows;
using DemocracyCT.Services;

namespace DemocracyCT;

public partial class App : System.Windows.Application
{
    private FileStream? _configLock;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            Directory.CreateDirectory(VaultService.Config);
            _configLock = new FileStream(Path.Combine(VaultService.Config, "session.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            new MainWindow().Show();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"请确认程序未重复运行、config 目录可写且配置有效。\n{ex.Message}", "民主磁贴启动失败");
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _configLock?.Dispose();
        base.OnExit(e);
    }
}
