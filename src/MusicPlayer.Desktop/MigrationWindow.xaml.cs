using System.Windows;
using System.Windows.Threading;
using MusicPlayer.Infrastructure;

namespace MusicPlayer.Desktop;

public partial class MigrationWindow : Window
{
    private readonly DispatcherTimer closeTimer = new(DispatcherPriority.Background);
    public bool Failed { get; private set; }

    public MigrationWindow()
    {
        InitializeComponent();
        closeTimer.Tick += (_, _) => { closeTimer.Stop(); Close(); };
    }

    public void Apply(CacheMoveProgress progress)
    {
        if (Failed) return;
        if (progress.State == CacheMoveState.Copying)
        {
            var percent = progress.Total > 0 ? Math.Clamp(100d * progress.Copied / progress.Total, 0, 99) : 0;
            Progress.Value = percent;
            PercentText.Text = $"{percent:0}%";
            StatusText.Text = progress.Total > 0 ? $"正在复制 {progress.Copied} / {progress.Total} 个文件" : "正在准备缓存目录…";
            PathText.Text = "原目录 → 新目录";
            return;
        }
        if (progress.State == CacheMoveState.Completed)
        {
            Progress.Value = 100;
            PercentText.Text = "100%";
            StatusText.Text = "迁移完成";
            TitleText.Text = "缓存迁移完成";
            SubtitleText.Text = "新目录已启用，原目录即将清理。";
            NoteText.Text = "播放器即将继续启动。";
            closeTimer.Interval = TimeSpan.FromMilliseconds(900);
            closeTimer.Start();
            return;
        }
        Failed = true;
        Progress.Value = 0;
        PercentText.Text = "—";
        StatusText.Text = "迁移未完成";
        TitleText.Text = "迁移未完成";
        SubtitleText.Text = "仍使用原目录，没有音频文件被删除。";
        PathText.Text = "目标位置不可写或空间不足；缓存索引保持原样。";
        NoteText.Text = "可在设置 → 音频缓存中重新选择位置。";
        DismissButton.Visibility = Visibility.Visible;
        closeTimer.Interval = TimeSpan.FromSeconds(5);
        closeTimer.Start();
    }

    private void Dismiss(object sender, RoutedEventArgs e) => Close();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowFrameHelper.Apply(this);
    }
}
