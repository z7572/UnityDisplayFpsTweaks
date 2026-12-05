using System;
using System.IO;
using System.Threading;
using BepInEx.Logging;

namespace UnityDisplayFpsTweaks;

/// <summary>
/// Watches the BepInEx config file for external modifications and triggers thread-safe reloads
/// on the Unity main thread with debouncing and low-frequency polling fallback.
/// </summary>
internal sealed class ConfigHotReloader : IDisposable
{
    private readonly ModConfig _config;
    private readonly ManualLogSource _log;
    private readonly string _configPath;
    private readonly Action _onReloaded;

    private FileSystemWatcher _watcher;
    private bool _watcherFailed;
    private volatile bool _reloadPending;
    private long _lastEventUtcTicks;
    private long _lastAppliedWriteUtcTicks;
    private float _nextPollTime;
    private bool _disposed;

    public ConfigHotReloader(ModConfig config, ManualLogSource log, Action onReloaded)
    {
        _config = config;
        _log = log;
        _configPath = config.File.ConfigFilePath;
        _onReloaded = onReloaded;
        _lastAppliedWriteUtcTicks = GetSafeLastWriteUtcTicks(_configPath);

        if (_config.EnableHotReload)
        {
            StartWatcher();
        }
    }

    public void Tick(float unscaledNow)
    {
        if (_disposed)
        {
            return;
        }

        if (!_config.EnableHotReload)
        {
            StopWatcher();
            _reloadPending = false;
            return;
        }

        if (_watcher == null && !_watcherFailed)
        {
            StartWatcher();
        }

        if (_config.FallbackPollSeconds > 0f && unscaledNow >= _nextPollTime)
        {
            _nextPollTime = unscaledNow + _config.FallbackPollSeconds;
            CheckTimestampFallback();
        }

        if (!_reloadPending)
        {
            return;
        }

        long elapsedTicks = DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastEventUtcTicks);
        long debounceTicks = _config.DebounceMilliseconds * TimeSpan.TicksPerMillisecond;
        if (elapsedTicks < debounceTicks)
        {
            return;
        }

        TryReloadFromDisk();
    }

    public void Dispose()
    {
        _disposed = true;
        StopWatcher();
    }

    private void StartWatcher()
    {
        if (_watcher != null || string.IsNullOrEmpty(_configPath))
        {
            return;
        }

        try
        {
            string directory = Path.GetDirectoryName(_configPath);
            string fileName = Path.GetFileName(_configPath);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName))
            {
                return;
            }

            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var watcher = new FileSystemWatcher(directory, "*")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
                IncludeSubdirectories = false
            };

            watcher.Changed += OnWatcherEvent;
            watcher.Created += OnWatcherEvent;
            watcher.Renamed += OnWatcherRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;

            _watcher = watcher;
            _watcherFailed = false;
        }
        catch (Exception ex)
        {
            _watcherFailed = true;
            _log.LogWarning($"Failed to start config FileSystemWatcher; falling back to polling: {ex.Message}");
        }
    }

    private void StopWatcher()
    {
        if (_watcher == null)
        {
            return;
        }

        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnWatcherEvent;
            _watcher.Created -= OnWatcherEvent;
            _watcher.Renamed -= OnWatcherRenamed;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
        }
        catch
        {
            // Ignore cleanup errors during shutdown.
        }
        finally
        {
            _watcher = null;
        }
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (IsTargetConfigPath(e.FullPath))
        {
            ScheduleReload();
        }
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (IsTargetConfigPath(e.FullPath))
        {
            ScheduleReload();
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _log.LogWarning($"Config FileSystemWatcher error: {e.GetException()?.Message}");
    }

    private bool IsTargetConfigPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        return string.Equals(Path.GetFullPath(path), Path.GetFullPath(_configPath), StringComparison.OrdinalIgnoreCase);
    }

    private void ScheduleReload()
    {
        Interlocked.Exchange(ref _lastEventUtcTicks, DateTime.UtcNow.Ticks);
        _reloadPending = true;
    }

    private void CheckTimestampFallback()
    {
        long writeTicks = GetSafeLastWriteUtcTicks(_configPath);
        if (writeTicks != 0 && writeTicks != _lastAppliedWriteUtcTicks && !_reloadPending)
        {
            ScheduleReload();
        }
    }

    private void TryReloadFromDisk()
    {
        if (!File.Exists(_configPath))
        {
            _reloadPending = false;
            return;
        }

        long currentWriteTicks = GetSafeLastWriteUtcTicks(_configPath);
        if (currentWriteTicks != 0 && currentWriteTicks == _lastAppliedWriteUtcTicks)
        {
            _reloadPending = false;
            return;
        }

        try
        {
            _config.File.Reload();
            _lastAppliedWriteUtcTicks = GetSafeLastWriteUtcTicks(_configPath);
            _reloadPending = false;

            _log.LogInfo("Configuration reloaded from disk.");
            _onReloaded?.Invoke();
        }
        catch (IOException)
        {
            // Editor may still hold a temporary write lock; retry after debounce window.
            Interlocked.Exchange(ref _lastEventUtcTicks, DateTime.UtcNow.Ticks);
        }
        catch (UnauthorizedAccessException)
        {
            Interlocked.Exchange(ref _lastEventUtcTicks, DateTime.UtcNow.Ticks);
        }
        catch (Exception ex)
        {
            _reloadPending = false;
            _log.LogError($"Failed to reload config file: {ex}");
        }
    }

    private static long GetSafeLastWriteUtcTicks(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return File.GetLastWriteTimeUtc(path).Ticks;
            }
        }
        catch
        {
            // Ignore transient file access errors.
        }

        return 0;
    }
}
