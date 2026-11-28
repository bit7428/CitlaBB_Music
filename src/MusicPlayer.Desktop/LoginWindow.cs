using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using MusicPlayer.Application;
using QRCoder;

namespace MusicPlayer.Desktop;

public sealed class LoginWindow : Window
{
    private readonly IBilibiliGateway gateway;
    private readonly Image qr = new() { Width = 216, Height = 216 };
    private readonly TextBlock status = new() { Text = "正在获取二维码…", TextWrapping = TextWrapping.Wrap,
        HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,12,0,8) };
    private readonly Button retry = new() { Content = "重新获取", Visibility = Visibility.Collapsed };
    private readonly CancellationTokenSource lifetime = new();
    public AccountSession? Session { get; private set; }

    public LoginWindow(IBilibiliGateway gateway)
    {
        this.gateway = gateway;
        Title = "使用哔哩哔哩 App 扫码";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 324; Height = 380; ResizeMode = ResizeMode.NoResize;
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(qr); panel.Children.Add(status); panel.Children.Add(retry);
        Content = panel;
        Loaded += (_, _) => Begin();
        retry.Click += (_, _) => Begin();
        Closed += (_, _) => lifetime.Cancel();
    }

    private async void Begin()
    {
        var ct = lifetime.Token;
        retry.Visibility = Visibility.Collapsed;
        try
        {
            qr.Source = null;
            status.Text = "正在获取二维码…";
            var ticket = await gateway.CreateQrAsync(ct);
            ct.ThrowIfCancellationRequested();
            using var data = QRCodeGenerator.GenerateQrCode(ticket.Url, QRCodeGenerator.ECCLevel.M);
            using var code = new PngByteQRCode(data);
            using var bytes = new MemoryStream(code.GetGraphic(8));
            var image = new BitmapImage();
            image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = bytes; image.EndInit();
            qr.Source = image;
            status.Text = "请打开哔哩哔哩 App 扫码";
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                var result = await gateway.PollAsync(ticket, ct);
                ct.ThrowIfCancellationRequested();
                if (result.State == QrState.Confirmed && result.Session is not null)
                {
                    Session = result.Session;
                    DialogResult = true;
                    return;
                }
                if (result.State == QrState.Expired) { status.Text = "二维码已过期"; break; }
                status.Text = result.State == QrState.Scanned ? "已扫码，请在 App 内确认" : "等待扫码";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (GatewayException ex) { status.Text = ex.Message; }
        catch { status.Text = "获取二维码失败，请重试。"; }
        if (!ct.IsCancellationRequested) retry.Visibility = Visibility.Visible;
    }
}
