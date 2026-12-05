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
        StringAssert.Contains(output, "warning message");
        StringAssert.Contains(output, "error message");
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
        StringAssert.Contains(output, "error message");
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
        StringAssert.Contains(withDebug, "debug message");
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
