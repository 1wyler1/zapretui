using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    readonly CancellationTokenSource _releaseLifetime = new();
    readonly DispatcherTimer _releaseTimer = new();
    AppRelease? _available;
    CancellationTokenSource? _download;
    bool _checking;
    bool _retryPending;
    static readonly TimeSpan ReleaseInterval = TimeSpan.FromHours(6);
    string? _installPath;

    private void RefreshReleaseNotes()
    {
        bool english = _settings.Language == "en";
        string heading = english ? "What's new in " : "Что нового в ";
        var version = GitHubUpdates.Current;
        var notes = ReleaseHistory.Installed(version, english);
        if (notes.Length > 0)
        {
            InstalledHeading.Text = heading + GitHubUpdates.Label(version);
            InstalledNotes.Text = notes;
            InstalledChanges.Visibility = Visibility.Visible;
        }

        if (_available is { } release)
        {
            ReleaseHeading.Text = heading + GitHubUpdates.Label(GitHubUpdates.PublicVersion(Version.Parse(release.Version)));
            ReleaseNotes.Text = ReleaseHistory.Available(release, version, english);
        }
    }

    private void InitReleases()
    {
        RefreshReleaseNotes();
        AutoCheck.IsChecked = _settings.CheckUpdates;
        _releaseTimer.Tick += async (_, _) =>
        {
            if (_settings.CheckUpdates && !_exiting) await CheckUpdates();
        };
        if (_settings.CheckUpdates) _ = CheckUpdates();
    }

    private void AutoCheck_Click(object sender, RoutedEventArgs e)
    {
        bool old = _settings.CheckUpdates;
        _settings.CheckUpdates = AutoCheck.IsChecked == true;
        if (!_settings.Save())
        {
            AutoCheck.IsChecked = _settings.CheckUpdates = old;
            ReleaseStatus.Text = UiText.Get("Не удалось сохранить настройку.");
            return;
        }
        _releaseTimer.Stop();
        _retryPending = false;
        if (_settings.CheckUpdates) _ = CheckUpdates();
    }

    private void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        TabSettingsButton_Click(sender,e);
        UpdatesChoice.IsChecked=true;
        ShowSection();
        SettingsScroll.ScrollToHome();
    }

    private async void CheckRelease_Click(object sender, RoutedEventArgs e) => await CheckUpdates();

    private static string ReleaseError(Exception ex) => ex switch
    {
        FileNotFoundException => UiText.Get("В последнем релизе ещё нет файла update.json."),
        OperationCanceledException => UiText.Get("Время ожидания истекло. Попробуйте ещё раз."),
        HttpRequestException => UiText.Get("Нет ответа от GitHub Releases. Проверьте подключение и повторите попытку."),
        CryptographicException or InvalidDataException or System.Text.Json.JsonException =>
            UiText.Get("Не удалось подтвердить подлинность или целостность обновления. Установка отменена."),
        _ => UiText.Get("Не удалось обработать обновление. Проверьте доступ к диску и повторите попытку.")
    };

    private async Task CheckUpdates()
    {
        if (_checking || _download!=null || _exiting) return;
        _checking=true;
        _releaseTimer.Stop();
        bool retry = false;
        CheckRelease.IsEnabled=InstallRelease.IsEnabled=false;
        ReleaseStatus.Text=UiText.Get("Проверяем GitHub Releases…");
        try
        {
            var r=await GitHubUpdates.Check(_releaseLifetime.Token);
            if (_exiting) return;
            bool notify=r!=null && r.Version!=_available?.Version;
            _available=r;
            ReleaseDetails.Visibility = ReleaseBadge.Visibility = r == null ? Visibility.Collapsed : Visibility.Visible;
            if (r==null)
            {
                ReleaseVersionText.Text = string.Empty;
                ReleaseStatus.Text=UiText.Get("У вас последняя версия.");
            }
            else
            {
                string version=GitHubUpdates.Label(GitHubUpdates.PublicVersion(Version.Parse(r.Version)));
                ReleaseStatus.Text=UiText.Get("Доступно обновление до версии ")+version;
                ReleaseVersionText.Text=UiText.Get("Обновить до ")+version;
                RefreshReleaseNotes();
                InstallRelease.Content=UiText.Format($"Скачать и установить  ·  {r.Size/1048576d:F1} МБ");
                if (notify && !IsVisible && _settings.BackgroundAlerts)
                    _tray?.ShowBalloonTip(5000,"ZapretUI",ReleaseStatus.Text+UiText.Get(" · Настройки → Обновления"),System.Windows.Forms.ToolTipIcon.Info);
            }
        }
        catch(Exception ex)
        {
            if (_exiting) return;
            // Windows can start the tray app before the network is ready.
            retry = !_retryPending && (ex is HttpRequestException or OperationCanceledException);
            ReleaseStatus.Text=ReleaseError(ex);
            AppendLog(UiText.Get("[Обновления] ")+ReleaseStatus.Text);
        }
        finally
        {
            _checking=false;
            CheckRelease.IsEnabled=InstallRelease.IsEnabled=true;
            if (_settings.CheckUpdates && !_exiting)
            {
                _retryPending = retry;
                _releaseTimer.Interval = retry ? TimeSpan.FromSeconds(30) : ReleaseInterval;
                _releaseTimer.Start();
            }
        }
    }

    private void CancelRelease_Click(object sender, RoutedEventArgs e) => _download?.Cancel();

    private async void InstallRelease_Click(object sender, RoutedEventArgs e)
    {
        if (_available is not { } r || _download!=null || _checking || _exiting) return;
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory,"unins000.exe")))
        {
            ReleaseStatus.Text=UiText.Get("Обновление доступно только в установленной копии ZapretUI.");
            return;
        }
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(_releaseLifetime.Token);
        _download=cts;
        InstallRelease.IsEnabled=CheckRelease.IsEnabled=false;
        ReleaseProgress.Value=0;
        DownloadRow.Visibility=Visibility.Visible;
        ReleaseStatus.Text=UiText.Get("Скачиваем обновление…");
        var progress=new Progress<int>(p=>{
            if (_download!=cts || _exiting) return;
            ReleaseProgress.Value=p;
            ReleaseStatus.Text=UiText.Format($"Загрузка  ·  {p}%");
        });
        string? path=null;
        try
        {
            path=await GitHubUpdates.Download(r,progress,cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            CancelRelease.IsEnabled=false;
            if (_isBenchmarking || _aiTask!=null || _subscriptionTask!=null || _domainsDirty)
            {
                ReleaseStatus.Text=UiText.Get("Сохраните изменения и дождитесь завершения текущих операций перед установкой.");
                return;
            }
            if(MessageBox.Show(this,UiText.Get("Обновление проверено. ZapretUI закроется и запустится снова. Активные подключения прервутся. Установить сейчас?"),
                UiText.Get("ZapretUI · Обновление"),MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)
            {
                ReleaseStatus.Text=UiText.Get("Установка отложена.");
                return;
            }
            _installPath=path;
            Close();
            if (_exiting) path=null;
            else _installPath=null;
        }
        catch(Exception ex)
        {
            if (!_exiting) ReleaseStatus.Text=cts.IsCancellationRequested?UiText.Get("Загрузка отменена."):ReleaseError(ex);
        }
        finally
        {
            if(path!=null) GitHubUpdates.Discard(path);
            _download=null;
            DownloadRow.Visibility=Visibility.Collapsed;
            InstallRelease.IsEnabled=CheckRelease.IsEnabled=CancelRelease.IsEnabled=true;
        }
    }

    private void LaunchVerifiedSetup()
    {
        if (_installPath is not { } path || _available is not { } r) return;
        try
        {
            using var directoryLocks=SafeFiles.Guard(path);
            SafeFiles.Check(path);
            using var locked=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if (locked.Length!=r.Size || !Convert.ToHexString(SHA256.HashData(locked)).Equals(r.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            var info=new ProcessStartInfo(path){UseShellExecute=true,Verb="runas",WorkingDirectory=Environment.SystemDirectory};
            foreach(var arg in new[]{"/SILENT","/NORESTART","/ZAPRETUPDATE=1","/DIR="+Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)})
                info.ArgumentList.Add(arg);
            using var setup=Process.Start(info) ?? throw new IOException();
        }
        catch(Exception)
        {
            GitHubUpdates.Discard(path);
            MessageBox.Show(UiText.Get("Не удалось запустить обновление. Откройте ZapretUI и повторите проверку."),"ZapretUI");
        }
    }
}
