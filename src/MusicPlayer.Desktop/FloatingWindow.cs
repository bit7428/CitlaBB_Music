using System.ComponentModel;
using System.Drawing;
using MusicPlayer.Application;
using Forms = System.Windows.Forms;

namespace MusicPlayer.Desktop;

internal sealed partial class FloatingWindow : Forms.Form
{
    private static readonly Color Surface = Color.FromArgb(33, 27, 48);
    private static readonly Color Outline = Color.FromArgb(74, 60, 100);
    private static readonly Color Accent = Color.FromArgb(201, 178, 255);
    private static readonly Color TextColor = Color.FromArgb(245, 241, 255);
    private const int KnobSize = 38;
    private readonly PlayerViewModel model;
    private readonly Action restoreMain;
    private readonly Action exitPlayer;
    private readonly Action<Func<Task>> run;
    private readonly Forms.Timer progressTimer = new() { Interval = 1000 };
    private ExpandedPanel? panel;
    private bool compact = true;

    public FloatingWindow(PlayerViewModel model, Action restoreMain, Action exitPlayer, Action<Func<Task>> run)
    {
        this.model = model;
        this.restoreMain = restoreMain;
        this.exitPlayer = exitPlayer;
        this.run = run;
        Text = "Citla · 悬浮播放器";
        AccessibleName = Text;
        FormBorderStyle = Forms.FormBorderStyle.None;
        StartPosition = Forms.FormStartPosition.Manual;
        AutoScaleMode = Forms.AutoScaleMode.None;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Surface;
        ForeColor = TextColor;
        ClientSize = new(KnobSize, KnobSize);
        DoubleBuffered = true;
        InitializePositioning();
        progressTimer.Tick += (_, _) => panel?.ShowTimeline(model.ReadTimeline());
        model.PropertyChanged += PlaybackChanged;
    }

    protected override bool ShowWithoutActivation => true;

    protected override Forms.CreateParams CreateParams
    {
        get
        {
            var style = base.CreateParams;
            style.ExStyle = (style.ExStyle | ToolWindow | NoActivateStyle | AlwaysOnTop) & ~AppWindow;
            return style;
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Disposing || IsDisposed) return;
        if (Visible)
        {
            ApplyPresentation(compact: true);
            layeringTimer.Start();
            ScheduleHover();
        }
        else
        {
            layeringTimer.Stop();
            hoverTimer.Stop();
            dragTimer.Stop();
            progressTimer.Stop();
            if (panel is null) return;
            panel.Dispose();
            panel = null;
        }
    }

    protected override void OnFormClosing(Forms.FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.CloseReason != Forms.CloseReason.UserClosing) return;
        e.Cancel = true;
        BeginInvoke(restoreMain);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            model.PropertyChanged -= PlaybackChanged;
            progressTimer.Dispose();
            layeringTimer.Dispose();
            hoverTimer.Dispose();
            dragTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private void PresentControls(bool collapsed)
    {
        compact = collapsed;
        if (compact) progressTimer.Stop();
        Cursor = compact ? Forms.Cursors.Hand : Forms.Cursors.Default;
        if (!compact && panel is null)
        {
            panel = new(this, model, restoreMain, exitPlayer, run);
            Controls.Add(panel);
        }
        if (panel is not null) panel.Visible = !compact;
        PlaybackChanged(this, new(nameof(PlayerViewModel.Playback)));
        Invalidate();
    }

    private void PlaybackChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Visible || compact || panel is null) return;
        if (e.PropertyName == nameof(PlayerViewModel.Volume)) panel.ShowVolume(model.Volume);
        if (e.PropertyName != nameof(PlayerViewModel.Playback)) return;
        panel.ShowPlayback();
        panel.ShowTimeline(model.ReadTimeline());
        progressTimer.Enabled = model.HasTrack && !model.Playback.IsPaused;
    }

    protected override void OnPaint(Forms.PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!compact) return;
        var area = ClientRectangle;
        using var border = new Pen(Outline);
        using var ink = new SolidBrush(Accent);
        e.Graphics.DrawRectangle(border, 0, 0, area.Width - 1, area.Height - 1);
        int x = area.Width / 2, y = area.Height / 2;
        if (dock is not null)
        {
            int length = Px(24), width = Px(4);
            var grip = dock.IsVertical ? new Rectangle(x - width / 2, y - length / 2, width, length)
                : new Rectangle(x - length / 2, y - width / 2, length, width);
            e.Graphics.FillRectangle(ink, grip);
        }
        else
        {
            int r = Px(9), s = Px(3);
            Point[] star = [new(x, y-r), new(x+s, y-s), new(x+r, y), new(x+s, y+s),
                new(x, y+r), new(x-s, y+s), new(x-r, y), new(x-s, y-s)];
            e.Graphics.FillPolygon(ink, star);
        }
    }

    private sealed class ExpandedPanel : Forms.Panel
    {
        private readonly FloatingWindow host;
        private readonly PlayerViewModel model;
        private readonly Forms.Label title = new() { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly Forms.Label time = new() { TextAlign = ContentAlignment.MiddleRight };
        private readonly Forms.Label percent = new() { TextAlign = ContentAlignment.MiddleRight };
        private readonly Forms.TrackBar volume = new() { Minimum = 0, Maximum = 100, TickStyle = Forms.TickStyle.None, AutoSize = false, TabStop = false, AccessibleName = "播放器音量" };
        private readonly OverlayButton previous, pause, next, restore, exit;
        private double progress;
        private long seconds = -1, durationSeconds = -1;
        public bool VolumeHasCapture => volume.Capture;

        private sealed class OverlayButton : Forms.Button
        {
            public OverlayButton(string text, Action click)
            {
                SetStyle(Forms.ControlStyles.Selectable, false);
                Text = text;
                FlatStyle = Forms.FlatStyle.Flat;
                FlatAppearance.BorderColor = Outline;
                BackColor = Surface;
                TabStop = false;
                Click += (_, _) => click();
            }
        }

        public ExpandedPanel(FloatingWindow host, PlayerViewModel model, Action restoreMain, Action exitPlayer, Action<Func<Task>> run)
        {
            this.host = host;
            this.model = model;
            Dock = Forms.DockStyle.Fill;
            BackColor = Surface;
            ForeColor = TextColor;
            DoubleBuffered = true;
            previous = new("上一首", () => run(model.PreviousAsync));
            pause = new("播放", model.Pause);
            next = new("下一首", () => run(model.NextAsync));
            restore = new("主窗口", restoreMain);
            exit = new("退出", exitPlayer);
            Controls.AddRange([title, time, previous, pause, next, volume, percent, restore, exit]);
            title.Cursor = Forms.Cursors.SizeAll;
            title.MouseDown += (_, e) => host.StartDrag(e);
            MouseDown += (_, e) => host.StartDrag(e);
            host.ObservePointer(this);
            foreach (Forms.Control control in Controls) host.ObservePointer(control);
            volume.ValueChanged += (_, _) => model.Volume = volume.Value;
            SizeChanged += (_, _) => PositionControls();
            PositionControls();
        }

        private void PositionControls()
        {
            int x(int size) => host.Px(size);
            title.SetBounds(x(12), x(6), x(222), x(27));
            restore.SetBounds(x(237), x(6), x(62), x(27));
            exit.SetBounds(x(305), x(6), x(44), x(27));
            time.SetBounds(x(232), x(38), x(118), x(18));
            previous.SetBounds(x(12), x(65), x(56), x(28));
            pause.SetBounds(x(74), x(65), x(56), x(28));
            next.SetBounds(x(136), x(65), x(56), x(28));
            volume.SetBounds(x(204), x(66), x(104), x(27));
            percent.SetBounds(x(311), x(66), x(37), x(27));
        }

        public void ShowPlayback()
        {
            title.Text = "⠿  " + model.CurrentTitle;
            previous.Enabled = next.Enabled = model.CanSkip;
            pause.Enabled = model.HasTrack;
            pause.Text = model.PauseLabel == "暂停" ? "暂停" : "播放";
            ShowVolume(model.Volume);
        }

        public void ShowVolume(int value)
        {
            if (volume.Value != value) volume.Value = value;
            percent.Text = $"{value}%";
        }

        public void ShowTimeline(PlaybackTimeline timeline)
        {
            if (seconds == timeline.PositionMs / 1000 && durationSeconds == timeline.DurationMs / 1000) return;
            seconds = timeline.PositionMs / 1000;
            durationSeconds = timeline.DurationMs / 1000;
            var end = timeline.DurationMs > 0 ? PlaybackScrubber.FormatTime(timeline.DurationMs) : "—";
            time.Text = $"{PlaybackScrubber.FormatTime(timeline.PositionMs)} / {end}";
            progress = timeline.DurationMs > 0 ? Math.Clamp((double)timeline.PositionMs / timeline.DurationMs, 0, 1) : 0;
            Invalidate(ProgressBounds);
        }

        private Rectangle ProgressBounds => new(host.Px(12), host.Px(46), host.Px(213), host.Px(3));

        protected override void OnPaint(Forms.PaintEventArgs e)
        {
            base.OnPaint(e);
            using var border = new Pen(Outline);
            using var track = new SolidBrush(Outline);
            using var fill = new SolidBrush(Accent);
            e.Graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            var bar = ProgressBounds;
            e.Graphics.FillRectangle(track, bar);
            bar.Width = (int)(bar.Width * progress);
            e.Graphics.FillRectangle(fill, bar);
        }
    }
}
