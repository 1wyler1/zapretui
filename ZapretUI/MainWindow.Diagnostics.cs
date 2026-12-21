using System.Windows;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    private CancellationTokenSource? _healthTask;
    private string _healthReport = "";
    private bool _withNetwork;

    private void LogHealth_Click(object sender, RoutedEventArgs e)
    {
        if (GuideLayer.Visibility == Visibility.Visible) CloseGuide();
        SwitchTab(RightTab.Settings);
        HealthChoice.IsChecked = true;
        HealthChoice.Focus();
    }

    private void HealthRefresh_Click(object sender, RoutedEventArgs e) => RefreshHealth(_withNetwork);
    private void HealthNetwork_Click(object sender, RoutedEventArgs e) => RefreshHealth(true);

    private async void RefreshHealth(bool network)
    {
        _healthTask?.Cancel();
        using var task = new CancellationTokenSource();
        _healthTask = task;
        _withNetwork = network;
        HealthRefresh.Content = network ? (UiText.English ? "Repeat all" : "Повторить всё") : UiText.Get("Проверить снова");
        HealthRefresh.IsEnabled = HealthNetwork.IsEnabled = HealthCopy.IsEnabled = false;
        HealthRows.ItemsSource = null;
        HealthTitle.Text = UiText.English ? "Running checks…" : "Идёт проверка…";
        HealthSummary.Text = network ? "DNS  ·  TCP  ·  TLS  ·  github.com" :
            UiText.English ? "Local checks only" : "Только на этом компьютере";
        try
        {
            var pid = _runner.CurrentPid;
            var bridge = _tgProxy.IsRunning;
            var route = _routing?.Url;
            var results = await Task.Run(() => HealthCheck.Local(_runner.CoreDir, pid, bridge, route),task.Token);
            task.Token.ThrowIfCancellationRequested();
            HealthRows.ItemsSource = results.ToArray();
            if (network)
            {
                results.AddRange(await HealthCheck.Network(task.Token));
                task.Token.ThrowIfCancellationRequested();
                HealthRows.ItemsSource = results;
            }
            int warnings = results.Count(r => r.Warning);
            HealthTitle.Text = warnings == 0
                ? UiText.English ? "No issues found" : "Проблем не обнаружено"
                : UiText.English ? $"Needs attention · {warnings}" : $"Требуют внимания · {warnings}";
            HealthSummary.Text = (UiText.English ? $"Checks · {results.Count}" : $"Проверок · {results.Count}") +
                $"   /   {DateTime.Now:HH:mm:ss}   /   " + (network ? "github.com" : UiText.English ? "Local" : "Локально");
            _healthReport = HealthCheck.Report(results);
            HealthCopy.IsEnabled = true;
        }
        catch (OperationCanceledException) when (task.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!task.IsCancellationRequested)
                HealthTitle.Text = UiText.English ? "Check failed. Try again." : "Не удалось завершить проверку. Повторите попытку.";
        }
        finally
        {
            if (_healthTask == task)
            {
                _healthTask = null;
                HealthRefresh.IsEnabled = HealthNetwork.IsEnabled = true;
            }
        }
    }

    private void HealthCopy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_healthReport);
            HealthSummary.Text = UiText.English ? "Report copied" : "Отчёт скопирован";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            HealthSummary.Text = UiText.English ? "Clipboard busy. Try again." : "Буфер обмена занят. Повторите попытку.";
        }
    }
}
