using Microsoft.UI.Dispatching;
using ToDooo.Services;

namespace ToDooo;

public sealed partial class MainWindow
{
    private DispatcherQueueTimer? _backupTimer;
    private Task<string>? _backupInProgress;

    private void ConfigureBackupTimer()
    {
        if (!_settings.Current.AutomaticBackupEnabled)
        {
            _backupTimer?.Stop();
            return;
        }

        if (_backupTimer is null)
        {
            _backupTimer = _dispatcher.CreateTimer();
            _backupTimer.Interval = TimeSpan.FromMinutes(1);
            _backupTimer.Tick += (_, _) => _ = RunScheduledBackupAsync();
        }
        if (!_backupTimer.IsRunning)
        {
            _backupTimer.Start();
        }
        _ = RunScheduledBackupAsync();
    }

    private async Task RunScheduledBackupAsync()
    {
        if (_exiting || !_settings.Current.AutomaticBackupEnabled || _backupInProgress is { IsCompleted: false })
        {
            return;
        }

        try
        {
            var path = _settings.Current.BackupDirectory;
            var interval = TimeSpan.FromHours(_settings.Current.BackupIntervalHours is 1 or 6 ? _settings.Current.BackupIntervalHours : 24);
            await RunBackupAsync(path, interval);
        }
        catch (Exception exception)
        {
            if (!_exiting && DateTime.UtcNow >= _nextBackupErrorNoticeUtc)
            {
                _nextBackupErrorNoticeUtc = DateTime.UtcNow.AddHours(1);
                App.LogException(exception);
                ShowBalloon("ToDooo 自动备份失败", "请在设置中检查备份位置和权限，或点击立即备份查看详情。");
            }
        }
    }

    private DateTime _nextBackupErrorNoticeUtc;

    private async Task<string> RunBackupNowAsync()
    {
        // 自动检查可能未到期而不生成文件；手动备份在检查结束后再执行。
        if (_backupInProgress is { IsCompleted: false } pending)
        {
            try { await pending; }
            catch (Exception) { /* 用当前设置重新尝试并让设置页显示新结果。 */ }
        }
        return await RunBackupAsync(_settings.Current.BackupDirectory, null);
    }

    private Task<string> RunBackupAsync(string? path, TimeSpan? interval)
    {
        if (_backupInProgress is { IsCompleted: false } pending)
        {
            return pending;
        }
        return _backupInProgress = Task.Run(() =>
        {
            if (interval is { } period && FullDataBackup.LastBackupUtc(AppPaths.Root, path) is { } last &&
                DateTime.UtcNow - last < period)
            {
                return string.Empty;
            }
            return FullDataBackup.Create(AppPaths.Root, path);
        });
    }
}
