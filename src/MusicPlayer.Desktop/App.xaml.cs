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
    private LocalStore? storage;
    private readonly CancellationTokenSource lifetime = new();
    private Task maintenance = Task.CompletedTask;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        instance = new Mutex(true, @"Local\CitlaBB.MusicPlayer", out ownsInstance);
        if (!ownsInstance) { Shutdown(); return; }
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicPlayer");
            storage = new LocalStore(root);
            MigrationWindow? migration = null;
            storage.CacheMoveProgressChanged += progress => Dispatcher.BeginInvoke(() =>
            {
                if (progress.Total <= 0) return;
                migration ??= new MigrationWindow();
                if (!migration.IsVisible) migration.Show();
                migration.Apply(progress);
            });
            await storage.InitializeAsync(default);
            gateway = new BilibiliGateway();
            device = new VlcAudioPlayer();
            controller = new(gateway, storage, device, storage);
            model = new(storage, storage, storage, gateway, controller, Dispatcher, storage, storage, gateway);
            var shell = new MainWindow(model, gateway, storage, storage);
            MainWindow = shell;
            await model.InitializeAsync();
            if ((await storage.GetCacheLocationAsync(lifetime.Token)).MoveFailed)
                model.Report("音频缓存迁移失败，播放器仍使用原目录。请在设置中重新选择位置。");
            shell.Show();
            System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += ConnectivityChanged;
            maintenance = MaintainAsync(storage, lifetime.Token);
        }
        catch (CacheLocationUnavailableException)
        {
            MessageBox.Show("音频缓存位置不可用。请检查缓存磁盘是否已连接并重新打开播放器。", "Citla 音乐播放器");
            Shutdown(1);
        }
        catch
        {
            MessageBox.Show("启动失败。请检查本地数据目录是否可读写及安装是否完整。", "Citla 音乐播放器");
            Shutdown(1);
        }
    }

    private void ConnectivityChanged(object? sender, System.Net.NetworkInformation.NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) controller?.Downloads.RetryFailed();
    }

    private static async Task MaintainAsync(LocalStore store, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(MusicPlayer.Domain.CachePolicy.CheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                try { await store.PruneTemporaryAsync(false, ct).ConfigureAwait(false); }
                catch (IOException) { /* Retry on the next scheduled check. */ }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel && MainWindow is MainWindow shell) shell.PrepareExit();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= ConnectivityChanged;
        lifetime.Cancel();
        try { maintenance.GetAwaiter().GetResult(); } catch (Exception) { }
        model?.Dispose();
        controller?.Dispose();
        device?.Dispose();
        if (model is not null)
        {
            try { storage?.PruneTemporaryAsync(true, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception) { /* Startup maintenance can recover interrupted cleanup. */ }
        }
        gateway?.Dispose();
        lifetime.Dispose();
        if (ownsInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
