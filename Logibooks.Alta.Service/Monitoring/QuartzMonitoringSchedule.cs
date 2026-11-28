// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using Logibooks.Alta.Configuration;
using Quartz;

namespace Logibooks.Alta.Monitoring;

internal sealed class QuartzMonitoringSchedule(
    TimeProvider clock, Func<CancellationToken, Task> runCycle, CancellationToken stoppingToken) : IAsyncDisposable
{
    private const string ContextKey = "Alta monitoring";
    private readonly object _gate = new();
    private StandaloneSchedulerFactory? _factory;
    private IScheduler? _scheduler;
    private DateTimeOffset _lastCompletedAt;
    private bool _running;
    private bool _stopped;

    public async Task StartAsync(ServiceOptions settings)
    {
        _factory = QuartzSchedulerBuilder.Create(quartz => quartz
            .ConfigureScheduler(options => options.InstanceName = $"Alta monitoring {Guid.NewGuid():N}")
            .UseDefaultThreadPool(maxConcurrency: 2)
            .UseInMemoryStore()).Build();
        _scheduler = await _factory.GetScheduler(stoppingToken);
        _scheduler.Context[ContextKey] = this;
        var job = JobBuilder.Create<MonitoringJob>().WithIdentity("alta-poll").Build();
        _lastCompletedAt = clock.GetUtcNow();
        var trigger = TriggerBuilder.Create().WithIdentity("alta-cron")
            .WithCronSchedule(settings.MonitoringCron, cron => cron
                .InTimeZone(TimeZoneInfo.FindSystemTimeZoneById(settings.MonitoringTimeZone))
                .WithMisfireInstruction(CronTriggerMisfireInstruction.DoNothing))
            .Build();
        await _scheduler.ScheduleJob(job, trigger, cancellationToken: stoppingToken);
        await _scheduler.Start(stoppingToken);
    }

    internal async Task RunAsync(DateTimeOffset scheduledAt, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            // Quartz can dispatch a firing late, after the cycle it overlapped has finished.
            if (_stopped || stoppingToken.IsCancellationRequested || cancellationToken.IsCancellationRequested ||
                _running || scheduledAt < _lastCompletedAt)
                return;
            _running = true;
        }

        try
        {
            using var cycleCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, cancellationToken);
            await runCycle(cycleCancellation.Token);
        }
        finally
        {
            lock (_gate)
            {
                _lastCompletedAt = clock.GetUtcNow();
                _running = false;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
            _stopped = true;
        try
        {
            if (_scheduler is not null)
                await _scheduler.Shutdown(waitForJobsToComplete: true);
        }
        finally
        {
            if (_factory is not null)
                await _factory.DisposeAsync();
        }
    }

    public sealed class MonitoringJob : IJob
    {
        public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
        {
            var schedule = (QuartzMonitoringSchedule)context.Scheduler.Context[ContextKey]!;
            if (context.ScheduledFireTimeUtc is { } scheduledAt)
                await schedule.RunAsync(scheduledAt, cancellationToken);
        }
    }
}
