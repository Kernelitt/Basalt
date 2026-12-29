// src/Basalt.Core/Logging/LogBoot.cs
using Brutal.Logging;
using Microsoft.Extensions.Logging;

namespace Basalt;

public static class LogBoot
{
    public static void Initialize(LogLevel minimumLevel = LogLevel.Information)
    {
        LogSystem.Initialize(builder =>
        {
            builder.SetMinimumLevel(minimumLevel);
            builder.AddSimpleConsole(o =>
            {
                o.SingleLine = true;
                o.TimestampFormat = "HH:mm:ss.fff ";
            });
        });

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Logs.Engine.Critical(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));

        TaskScheduler.UnobservedTaskException += (_, e) =>
            Logs.Engine.Error(e.Exception);

        Logs.Engine.Info("Log system initialized");
    }
}