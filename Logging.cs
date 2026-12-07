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
                var directory = System.IO.Path.GetDirectoryName(datedFilePath);
                if (!string.IsNullOrEmpty(directory) && !System.IO.Directory.Exists(directory))
                    System.IO.Directory.CreateDirectory(directory);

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

    internal static string GetDatedFilePath(string baseFilePath)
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

            if (string.IsNullOrEmpty(directory) || !System.IO.Directory.Exists(directory))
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
    private static string? _globalLogFilePath;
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
    public static string? GlobalLogFilePath => Volatile.Read(ref _globalLogFilePath);

    public static void ConfigureGlobalDebug(bool enabled)
    {
        Volatile.Write(ref _globalDebugEnabled, enabled ? 1 : 0);
    }

    public static void ConfigureGlobalLogLevel(LogLevel level)
    {
        Volatile.Write(ref _globalLogLevel, (int)level);
    }

    /// <summary>
    /// Configures the process-wide rolling log file base path (writes to <c>&lt;name&gt;_YYYY-MM-DD&lt;ext&gt;</c>).
    /// Pass <c>null</c> or empty to disable global file logging.
    /// </summary>
    public static string? ConfigureGlobalLogFile(string? baseFilePath)
    {
        if (string.IsNullOrWhiteSpace(baseFilePath))
        {
            Volatile.Write(ref _globalLogFilePath, null);
            return null;
        }

        try
        {
            string fullPath = Path.GetFullPath(baseFilePath.Trim());
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            Volatile.Write(ref _globalLogFilePath, fullPath);
            return FileLogger.GetDatedFilePath(fullPath);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _globalLogFilePath, null);
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [WARN] [Engine] Unable to initialize log file '{baseFilePath}': {ex.Message}; continuing without file logging.");
            return null;
        }
    }

    /// <summary>
    /// Parses a string log level (<c>debug</c>, <c>info</c>, <c>warn</c>, <c>warning</c>, <c>error</c>).
    /// </summary>
    public static bool TryParseLogLevel(string? value, out LogLevel level)
    {
        level = LogLevel.Info;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        switch (value.Trim().ToLowerInvariant())
        {
            case "debug":
                level = LogLevel.Debug;
                return true;
            case "info":
                level = LogLevel.Info;
                return true;
            case "warn":
            case "warning":
                level = LogLevel.Warning;
                return true;
            case "error":
                level = LogLevel.Error;
                return true;
            default:
                return false;
        }
    }

    public Logger(string name, string filePath = "")
    {
        _name = name;
        _filePath = filePath ?? string.Empty;

        if (!string.IsNullOrEmpty(_filePath))
        {
            var directory = System.IO.Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory) && !System.IO.Directory.Exists(directory))
                System.IO.Directory.CreateDirectory(directory);
        }
    }

    public void LogInfo(string message) => Emit(LogLevel.Info, _name, message);

    public void LogInfo(string source, string message) => Emit(LogLevel.Info, source, message);

    public void LogWarning(string message) => Emit(LogLevel.Warning, _name, message);

    public void LogWarning(string source, string message) => Emit(LogLevel.Warning, source, message);

    public void LogError(string message) => Emit(LogLevel.Error, _name, message);

    public void LogError(string source, string message) => Emit(LogLevel.Error, source, message);

    public void LogDebug(string message) => Emit(LogLevel.Debug, _name, message);

    public void LogDebug(string source, string message) => Emit(LogLevel.Debug, source, message);

    private void Emit(LogLevel level, string category, string message)
    {
        if (!ShouldLog(level) || string.IsNullOrEmpty(message))
            return;

        string cat = string.IsNullOrWhiteSpace(category) ? "Engine" : category.Trim();
        string levelTag = FormatLevelTag(level);
        DateTime now = DateTime.Now;

        Console.WriteLine($"[{now:HH:mm:ss}] [{levelTag}] [{cat}] {message}");

        string? targetFile = !string.IsNullOrEmpty(_filePath) ? _filePath : GlobalLogFilePath;
        if (!string.IsNullOrEmpty(targetFile))
        {
            string fileLine = $"{now:yyyy-MM-dd HH:mm:ss.fff} [{levelTag}] [{cat}] {message}";
            FileLogger.WriteLog(targetFile, fileLine);
        }

        NotifyListeners(level, cat, message);
    }

    private static string FormatLevelTag(LogLevel level) => level switch
    {
        LogLevel.Info => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERROR",
        LogLevel.Debug => "DEBUG",
        _ => "INFO",
    };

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
