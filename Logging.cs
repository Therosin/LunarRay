/**
 * Copyright (C) 2025 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
*/
using System.Threading;

namespace LunarRay;

internal class FileLogger
{
    private static readonly object _lock = new object();
    private static readonly Dictionary<string, string> _currentLogFiles = new Dictionary<string, string>();
    private const int MaxLogFiles = 5;

    public static void WriteLog(string baseFilePath, string message)
    {
        try
        {
            lock (_lock)
            {
                var datedFilePath = GetDatedFilePath(baseFilePath);

                // Check if we need to cleanup old files (only when switching to a new day)
                if (!_currentLogFiles.TryGetValue(baseFilePath, out var currentFile) || currentFile != datedFilePath)
                {
                    CleanupOldLogFiles(baseFilePath);
                    _currentLogFiles[baseFilePath] = datedFilePath;
                }

                using (var writer = new System.IO.StreamWriter(datedFilePath, true))
                {
                    writer.WriteLine(message);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to write log: {ex.Message}");
        }
    }

    private static string GetDatedFilePath(string baseFilePath)
    {
        var directory = System.IO.Path.GetDirectoryName(baseFilePath);
        var fileNameWithoutExtension = System.IO.Path.GetFileNameWithoutExtension(baseFilePath);
        var extension = System.IO.Path.GetExtension(baseFilePath);
        var dateString = DateTime.Now.ToString("yyyy-MM-dd");

        var datedFileName = $"{fileNameWithoutExtension}_{dateString}{extension}";

        // If there's no directory (GetDirectoryName can return null), return just the filename to avoid passing null to Path.Combine.
        if (string.IsNullOrEmpty(directory))
            return datedFileName;

        return System.IO.Path.Combine(directory, datedFileName);
    }

    private static void CleanupOldLogFiles(string baseFilePath)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(baseFilePath);
            var fileNameWithoutExtension = System.IO.Path.GetFileNameWithoutExtension(baseFilePath);
            var extension = System.IO.Path.GetExtension(baseFilePath);

            if (!System.IO.Directory.Exists(directory))
                return;

            // Find all log files matching the pattern
            var searchPattern = $"{fileNameWithoutExtension}_????-??-??{extension}";
            var logFiles = System.IO.Directory.GetFiles(directory, searchPattern)
                .Select(f => new System.IO.FileInfo(f))
                .OrderByDescending(f => f.CreationTime)
                .ToArray();

            // Delete files beyond the MaxLogFiles limit
            if (logFiles.Length > MaxLogFiles)
            {
                for (int i = MaxLogFiles; i < logFiles.Length; i++)
                {
                    try
                    {
                        logFiles[i].Delete();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Failed to delete old log file {logFiles[i].Name}: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to cleanup old log files: {ex.Message}");
        }
    }
}

public enum LogLevel
{
    Info = 0,
    Warning = 1,
    Error = 2,
    Debug = 3
}

public class Logger
{
    private readonly string _name;
    private readonly string _filePath;
    private static int _globalDebugEnabled;
    private static int _globalLogLevel = (int)LogLevel.Info;
    private static readonly object _listenerSync = new();
    private static readonly List<Action<LogLevel, string, string>> _listeners = new();
    [ThreadStatic]
    private static bool _inListenerDispatch;

    /// <summary>Subscribes to all emitted log messages across the engine. Dispose the returned handle to unsubscribe.</summary>
    public static IDisposable Subscribe(Action<LogLevel, string, string> listener)
    {
        if (listener is null) throw new ArgumentNullException(nameof(listener));
        lock (_listenerSync)
            _listeners.Add(listener);

        return new LogSubscription(listener);
    }

    private static void NotifyListeners(LogLevel level, string source, string message)
    {
        if (_inListenerDispatch)
            return;

        Action<LogLevel, string, string>[] snapshot;
        lock (_listenerSync)
        {
            if (_listeners.Count == 0)
                return;
            snapshot = _listeners.ToArray();
        }

        _inListenerDispatch = true;
        try
        {
            for (int i = 0; i < snapshot.Length; i++)
            {
                try { snapshot[i](level, source, message); }
                catch { /* Isolate log listeners so logging never crashes callers */ }
            }
        }
        finally
        {
            _inListenerDispatch = false;
        }
    }

    private sealed class LogSubscription : IDisposable
    {
        private Action<LogLevel, string, string>? _listener;
        internal LogSubscription(Action<LogLevel, string, string> listener) => _listener = listener;
        public void Dispose()
        {
            var l = Interlocked.Exchange(ref _listener, null);
            if (l is null) return;
            lock (_listenerSync)
                _listeners.Remove(l);
        }
    }

    /// <summary>
    /// Gets or sets the log level for this logger.
    /// </summary>
    /// <remarks>
    /// This property controls the verbosity of the logs.
    /// - 0: Info (default)
    /// - 1: Warning
    /// - 2: Error
    /// - 3: Debug
    /// </remarks>
    internal LogLevel LogLevel { get; set; } = LogLevel.Info;

    /// <summary>
    /// Gets or sets a value indicating whether debug messages should be logged.
    /// </summary>
    internal bool IsDebug { get; set; } = false;

    public static bool GlobalDebugEnabled => Volatile.Read(ref _globalDebugEnabled) != 0;
    public static LogLevel GlobalLogLevel => (LogLevel)Volatile.Read(ref _globalLogLevel);

    public static void ConfigureGlobalDebug(bool enabled)
    {
        Volatile.Write(ref _globalDebugEnabled, enabled ? 1 : 0);
    }

    public static void ConfigureGlobalLogLevel(LogLevel level)
    {
        Volatile.Write(ref _globalLogLevel, (int)level);
    }

    public Logger(string name, string filePath = "")
    {
        _name = name;
        _filePath = filePath ?? string.Empty;

        if (!string.IsNullOrEmpty(_filePath))
        {
            var directory = System.IO.Path.GetDirectoryName(_filePath);
            if (directory != null && !System.IO.Directory.Exists(directory))
                System.IO.Directory.CreateDirectory(directory);
        }
    }

    private void WriteLog(string message, string level)
    {
        if (!string.IsNullOrEmpty(_filePath))
        {
            var formatted = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level.ToUpper()}] {_name}: {message}";
            FileLogger.WriteLog(_filePath, formatted);
        }
    }

    public void LogInfo(string message)
    {
        if (!ShouldLog(LogLevel.Info)) return;
        if (string.IsNullOrEmpty(message)) return;
        Console.WriteLine(message);
        WriteLog(message, "info");
        NotifyListeners(LogLevel.Info, _name, message);
    }

    public void LogInfo(string source, string message)
    {
        if (!ShouldLog(LogLevel.Info)) return;
        if (string.IsNullOrEmpty(message)) return;
        Console.WriteLine($"{source}: {message}");
        WriteLog($"{source}: {message}", "info");
        NotifyListeners(LogLevel.Info, source, message);
    }

    public void LogWarning(string message)
    {
        if (!ShouldLog(LogLevel.Warning)) return;
        if (string.IsNullOrEmpty(message)) return;
        Console.WriteLine(message);
        WriteLog(message, "warning");
        NotifyListeners(LogLevel.Warning, _name, message);
    }

    public void LogWarning(string source, string message)
    {
        if (!ShouldLog(LogLevel.Warning)) return;
        if (string.IsNullOrEmpty(message)) return;
        Console.WriteLine($"{source}: {message}");
        WriteLog($"{source}: {message}", "warning");
        NotifyListeners(LogLevel.Warning, source, message);
    }

    public void LogError(string message)
    {
        if (!ShouldLog(LogLevel.Error)) return;
        if (string.IsNullOrEmpty(message)) return;
        Console.WriteLine(message);
        WriteLog(message, "error");
        NotifyListeners(LogLevel.Error, _name, message);
    }

    public void LogError(string source, string message)
    {
        if (!ShouldLog(LogLevel.Error)) return;
        if (string.IsNullOrEmpty(message)) return;
        Console.WriteLine($"{source}: {message}");
        WriteLog($"{source}: {message}", "error");
        NotifyListeners(LogLevel.Error, source, message);
    }

    public void LogDebug(string message)
    {
        if (!ShouldLog(LogLevel.Debug)) return;
        if (string.IsNullOrEmpty(message)) return;
        Console.WriteLine(message);
        WriteLog(message, "debug");
        NotifyListeners(LogLevel.Debug, _name, message);
    }

    public void LogDebug(string source, string message)
    {
        if (!ShouldLog(LogLevel.Debug)) return;
        if (string.IsNullOrEmpty(message)) return;
        Console.WriteLine($"{source}: {message}");
        WriteLog($"{source}: {message}", "debug");
        NotifyListeners(LogLevel.Debug, source, message);
    }

    private bool ShouldLog(LogLevel messageLevel)
    {
        var effective = GlobalLogLevel;

        if (messageLevel == LogLevel.Debug)
            return IsDebug || GlobalDebugEnabled || effective == LogLevel.Debug;

        if (effective == LogLevel.Debug || effective == LogLevel.Info)
            return true;
        if (effective == LogLevel.Warning)
            return messageLevel is LogLevel.Warning or LogLevel.Error;
        if (effective == LogLevel.Error)
            return messageLevel == LogLevel.Error;

        return true;
    }
}
