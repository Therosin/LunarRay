using LunarRay;

namespace LunarRay.Tests;

[TestClass]
public sealed class LoggerTests
{
    [TestCleanup]
    public void Cleanup()
    {
        Logger.ConfigureGlobalDebug(false);
        Logger.ConfigureGlobalLogLevel(LogLevel.Info);
        Logger.ConfigureGlobalLogFile(null);
    }

    [TestMethod]
    public void WarningLevel_LogsWarningAndError_ButNotInfo()
    {
        Logger.ConfigureGlobalDebug(false);
        Logger.ConfigureGlobalLogLevel(LogLevel.Warning);
        var logger = new Logger("test");

        var output = CaptureConsole(() =>
        {
            logger.LogInfo("info message");
            logger.LogWarning("warning message");
            logger.LogError("error message");
        });

        Assert.IsFalse(output.Contains("info message", StringComparison.Ordinal));
        StringAssert.Contains(output, "[WARN] [test] warning message");
        StringAssert.Contains(output, "[ERROR] [test] error message");
    }

    [TestMethod]
    public void ErrorLevel_OnlyLogsErrors()
    {
        Logger.ConfigureGlobalDebug(false);
        Logger.ConfigureGlobalLogLevel(LogLevel.Error);
        var logger = new Logger("test");

        var output = CaptureConsole(() =>
        {
            logger.LogInfo("info message");
            logger.LogWarning("warning message");
            logger.LogError("error message");
        });

        Assert.IsFalse(output.Contains("info message", StringComparison.Ordinal));
        Assert.IsFalse(output.Contains("warning message", StringComparison.Ordinal));
        StringAssert.Contains(output, "[ERROR] [test] error message");
    }

    [TestMethod]
    public void DebugMessages_RequireDebugFlagOrDebugLevel()
    {
        var logger = new Logger("test");
        Logger.ConfigureGlobalLogLevel(LogLevel.Info);
        Logger.ConfigureGlobalDebug(false);

        var withoutDebug = CaptureConsole(() => logger.LogDebug("debug message"));
        Assert.IsFalse(withoutDebug.Contains("debug message", StringComparison.Ordinal));

        Logger.ConfigureGlobalDebug(true);
        var withDebug = CaptureConsole(() => logger.LogDebug("debug message"));
        StringAssert.Contains(withDebug, "[DEBUG] [test] debug message");
    }

    [TestMethod]
    public void GlobalLogFile_CreatesParentDirectoryAndWritesFormattedEntries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lunarray_log_test_{Guid.NewGuid():N}");
        string baseLogPath = Path.Combine(tempDir, "nested", "server.log");
        try
        {
            string? activePath = Logger.ConfigureGlobalLogFile(baseLogPath);
            Assert.IsNotNull(activePath);

            var vfsLogger = new Logger("VFS");
            _ = CaptureConsole(() =>
            {
                vfsLogger.LogInfo("Mounted assets: /tmp/Assets");
                vfsLogger.LogWarning("LuaState", "Test script warning");
            });

            Assert.IsTrue(File.Exists(activePath), $"Expected log file '{activePath}' to exist.");
            string contents = File.ReadAllText(activePath);
            StringAssert.Contains(contents, "[INFO] [VFS] Mounted assets: /tmp/Assets");
            StringAssert.Contains(contents, "[WARN] [LuaState] Test script warning");
        }
        finally
        {
            Logger.ConfigureGlobalLogFile(null);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void TryParseLogLevel_RecognizesSupportedAliases()
    {
        Assert.IsTrue(Logger.TryParseLogLevel("debug", out var lvl) && lvl == LogLevel.Debug);
        Assert.IsTrue(Logger.TryParseLogLevel("INFO", out lvl) && lvl == LogLevel.Info);
        Assert.IsTrue(Logger.TryParseLogLevel("warn", out lvl) && lvl == LogLevel.Warning);
        Assert.IsTrue(Logger.TryParseLogLevel("Warning", out lvl) && lvl == LogLevel.Warning);
        Assert.IsTrue(Logger.TryParseLogLevel("error", out lvl) && lvl == LogLevel.Error);
        Assert.IsFalse(Logger.TryParseLogLevel("verbose", out _));
        Assert.IsFalse(Logger.TryParseLogLevel(null, out _));
    }

    [TestMethod]
    public void ConfigureGlobalLogFile_HandlesUncreatableDirectoryWithoutThrowing()
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            // Parent is a regular file, so Directory.CreateDirectory fails cleanly and disables file logging.
            string invalidLogPath = Path.Combine(tempFile, "logs", "client.log");
            string? activePath = null;
            string output = CaptureConsole(() =>
            {
                activePath = Logger.ConfigureGlobalLogFile(invalidLogPath);
            });

            Assert.IsNull(activePath);
            Assert.IsNull(Logger.GlobalLogFilePath);
            StringAssert.Contains(output, "Unable to initialize log file");
        }
        finally
        {
            Logger.ConfigureGlobalLogFile(null);
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    private static string CaptureConsole(Action action)
    {
        var original = Console.Out;
        using var writer = new StringWriter();
        Console.SetOut(writer);

        try
        {
            action();
            return writer.ToString();
        }
        finally
        {
            Console.SetOut(original);
        }
    }
}
