using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;

namespace Dynamo;

public sealed record PortableRelease(Version Version, Uri? Download)
{
    const string Repo = "jwlee8303-sys/Dynamo";
    static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static async Task<PortableRelease?> LatestAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
        request.Headers.UserAgent.ParseAdd("DynaMate-Portable");
        using var response = await Client.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync());
    }

    public static PortableRelease Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!tag.StartsWith('v') || !System.Version.TryParse(tag[1..], out var version))
            throw new FormatException("릴리스 버전을 확인할 수 없습니다.");
        var url = $"https://github.com/{Repo}/releases/download/{tag}/DynaMate.exe";
        bool available = root.GetProperty("assets").EnumerateArray().Any(asset =>
            asset.GetProperty("name").GetString() == "DynaMate.exe" &&
            asset.GetProperty("browser_download_url").GetString() == url);
        return new(version, available ? new Uri(url) : null);
    }
}

public partial class MainWindow
{
    Uri? portableDownload;
    async void CheckUpdates(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        DownloadUpdateButton.Visibility = Visibility.Collapsed;
        portableDownload = null;
        UpdateStatus.Text = "최신 버전을 확인하고 있습니다…";
        try
        {
            var release = await PortableRelease.LatestAsync();
            var current = typeof(MainWindow).Assembly.GetName().Version!;
            if (release is null) UpdateStatus.Text = "게시된 정식 릴리스가 없습니다.";
            else if (release.Version <= current) UpdateStatus.Text = "현재 최신 버전입니다.";
            else if (release.Download is null) UpdateStatus.Text = $"v{release.Version}의 포터블 파일이 아직 없습니다.";
            else
            {
                portableDownload = release.Download;
                UpdateStatus.Text = $"v{release.Version} 사용 가능. 다운로드 후 앱을 종료하고 기존 DynaMate.exe를 교체하세요.";
                DownloadUpdateButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception error) { UpdateStatus.Text = $"업데이트 확인 실패. 다시 시도하세요. {error.Message}"; }
        finally { CheckUpdateButton.IsEnabled = true; }
    }

    void DownloadUpdate(object sender, RoutedEventArgs e)
    {
        if (portableDownload is null) return;
        try { Process.Start(new ProcessStartInfo(portableDownload.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { UpdateStatus.Text = $"브라우저를 열 수 없습니다. {portableDownload} ({error.Message})"; }
    }
}
