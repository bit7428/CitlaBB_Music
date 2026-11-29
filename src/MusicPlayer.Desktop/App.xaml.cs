using System.IO;
using System.Windows;
using MusicPlayer.Application;
using MusicPlayer.Infrastructure;

namespace MusicPlayer.Desktop;

public partial class App : System.Windows.Application
{
    private Mutex? instance;
    private bool ownsInstance;
    private VlcAudioPlayer? device;
    private PlaybackController? controller;
    private BilibiliGateway? gateway;
    private PlayerViewModel? model;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        instance = new Mutex(true, @"Local\CitlaBB.MusicPlayer", out ownsInstance);
        if (!ownsInstance) { Shutdown(); return; }
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicPlayer");
            var storage = new LocalStore(root);
            await storage.InitializeAsync(default);
            gateway = new BilibiliGateway();
            device = new VlcAudioPlayer();
            controller = new(gateway, storage, device);
            model = new(storage, storage, storage, gateway, controller, Dispatcher, storage);
            var shell = new MainWindow(model, gateway, storage);
            MainWindow = shell;
            await model.InitializeAsync();
            shell.Show();
        }
        catch
        {
            MessageBox.Show("启动失败。请检查本地数据目录是否可读写及安装是否完整。", "Citla 音乐播放器");
            Shutdown(1);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel && MainWindow is MainWindow shell) shell.PrepareExit();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        model?.Dispose();
        controller?.Dispose();
        device?.Dispose();
        gateway?.Dispose();
        if (ownsInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
