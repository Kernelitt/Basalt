// src/Basalt.Core/Jobs.cs
using Brutal.Concurrency.Jobs;

namespace Basalt;

public static class Jobs
{
    public static int WorkerCount { get; } = Math.Max(1, Environment.ProcessorCount - 1);
    public static JobScheduler Scheduler { get; } = new((uint)WorkerCount, "BasaltJobs");
}