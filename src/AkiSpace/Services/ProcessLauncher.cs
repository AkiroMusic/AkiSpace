using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AkiSpace.Services;

/// <summary>Observed launch outcome. Pending is NOT failure: the task was accepted but
/// had not reached Running/0 within the observation window.</summary>
public enum LaunchStatus
{
    Started,
    Pending,
    Failed,
}

public sealed record LaunchResult(LaunchStatus Status, string TaskName, string? Error = null)
{
    public bool Started => Status == LaunchStatus.Started;
    public bool Accepted => Status != LaunchStatus.Failed;
}

/// <summary>
/// Launches processes inside the child session with elevation using Windows
/// Task Scheduler COM automation (dynamic dispatch via ProgID "Schedule.Service") —
/// the BetterGI-proven technique. Creates a temporary scheduled task, runs it
/// with TASK_RUN_USE_SESSION_ID targeting the child session, waits for evidence
/// of execution, then deletes the task. A Pending task is cleaned up later by a
/// bounded background sweeper rather than deleted out from under a slow start.
/// </summary>
public sealed class ProcessLauncher
{
    // Task Scheduler 2.0 constants
    private const int TaskLogonInteractiveToken = 3;
    private const int TaskRunLevelHighest = 1;
    private const int TaskActionExec = 0;
    private const int TaskCreateOrUpdate = 6;
    private const int TaskRunUseSessionId = 4;
    private const int TaskStateRunning = 4;

    private readonly ILogger<ProcessLauncher> _logger;

    public ProcessLauncher(ILogger<ProcessLauncher> logger)
    {
        _logger = logger;
    }

    /// <summary>How long to observe a queued task for execution evidence before Pending.</summary>
    public TimeSpan ObservationWindow { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a Pending task may remain registered before the sweeper removes it.</summary>
    public TimeSpan PendingCleanupDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Launches <paramref name="exePath"/> inside the child session with admin rights.
    /// <para>
    /// <paramref name="arguments"/> is stored on the task's exec action verbatim; it is
    /// the CALLER's responsibility to quote embedded paths/args correctly. The shipped
    /// call sites pass well-formed input (a quoted file path, and a quoted GUID-named
    /// descriptor path), so no escaping is attempted here.
    /// </para>
    /// </summary>
    public LaunchResult LaunchInChildSession(string exePath, uint sessionId, string? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            throw new ArgumentException("exePath is required", nameof(exePath));
        if (!File.Exists(exePath))
            throw new FileNotFoundException($"Program not found: {exePath}");

        var taskName = $"AkiSpace_Launch_{Guid.NewGuid():N}";
        var keepTaskForSweeper = false;
        try
        {
            dynamic taskService = Activator.CreateInstance(
                Type.GetTypeFromProgID("Schedule.Service")!)!;
            dynamic? rootFolder = null;
            dynamic? registeredTask = null;
            dynamic? taskDefinition = null;
            dynamic? action = null;
            try
            {
                taskService.Connect(null, null, null, null);

                rootFolder = taskService.GetFolder("\\");
                taskDefinition = taskService.NewTask(0);

                // Principal: run as the interactive user with highest privileges.
                // The session id passed to RunEx selects the target desktop.
                taskDefinition.Principal.LogonType = TaskLogonInteractiveToken;
                taskDefinition.Principal.RunLevel = TaskRunLevelHighest;

                action = taskDefinition.Actions.Create(TaskActionExec);
                action.Path = exePath;
                if (!string.IsNullOrWhiteSpace(arguments))
                    action.Arguments = arguments;

                registeredTask = rootFolder.RegisterTaskDefinition(
                    taskName, taskDefinition,
                    TaskCreateOrUpdate, null, null,
                    TaskLogonInteractiveToken, "");

                registeredTask.RunEx(null, TaskRunUseSessionId, checked((int)sessionId), null);

                if (WaitForTaskExecution(registeredTask, ObservationWindow))
                {
                    _logger.LogInformation("Launched {Exe} in child session {SessionId} (task {Task})",
                        exePath, sessionId, taskName);
                    return new LaunchResult(LaunchStatus.Started, taskName);
                }

                // Accepted but not yet observed. Deleting now can cancel the launch;
                // a bounded sweeper removes it if it never runs.
                keepTaskForSweeper = true;
                ScheduleCleanup(taskName);
                _logger.LogWarning(
                    "Task {Task} accepted but not observed within {Window}; reporting Pending",
                    taskName, ObservationWindow);
                return new LaunchResult(LaunchStatus.Pending, taskName);
            }
            finally
            {
                if (!keepTaskForSweeper)
                {
                    try
                    {
                        rootFolder?.DeleteTask(taskName, 0);
                    }
                    catch (Exception cleanupEx)
                    {
                        _logger.LogWarning(cleanupEx, "Failed to delete temp task {Task}", taskName);
                    }
                }
                ReleaseComObject(registeredTask);
                ReleaseComObject(action);
                ReleaseComObject(taskDefinition);
                ReleaseComObject(rootFolder);
                ReleaseComObject(taskService);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to launch {Exe} in child session {SessionId}", exePath, sessionId);
            TryDeleteTask(taskName);
            return new LaunchResult(LaunchStatus.Failed, taskName, ex.Message);
        }
    }

    /// <summary>Removes a pending task after a bounded delay (the app may exit first).</summary>
    private void ScheduleCleanup(string taskName)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(PendingCleanupDelay).ConfigureAwait(false);
                TryDeleteTask(taskName);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Pending task cleanup failed for {Task}", taskName);
            }
        });
    }

    private void TryDeleteTask(string taskName)
    {
        try
        {
            dynamic svc = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            try
            {
                svc.Connect(null, null, null, null);
                dynamic folder = svc.GetFolder("\\");
                try { folder.DeleteTask(taskName, 0); }
                finally { ReleaseComObject(folder); }
            }
            finally
            {
                ReleaseComObject(svc);
            }
        }
        catch
        {
            // Task may have completed and been removed already.
        }
    }

    /// <summary>
    /// Polls for evidence the launch actually executed: either the transient
    /// Running state, or LastTaskResult == 0 (S_OK) from a run that already
    /// completed. Success not-yet-run (0x00041303) keeps polling until the deadline.
    /// </summary>
    private static bool WaitForTaskExecution(dynamic registeredTask, TimeSpan deadline)
    {
        var end = Environment.TickCount64 + (long)deadline.TotalMilliseconds;
        while (Environment.TickCount64 < end)
        {
            try
            {
                if ((int)registeredTask.State == TaskStateRunning) return true;
                if ((int)registeredTask.LastTaskResult == 0) return true;
            }
            catch
            {
                // COM hiccup while polling; retry until the deadline.
            }
            Thread.Sleep(50);
        }
        return false;
    }

    /// <summary>Best-effort deterministic RCW release; GC remains the fallback.</summary>
    private static void ReleaseComObject(object? rcw)
    {
        if (rcw is null || !Marshal.IsComObject(rcw)) return;
        try { Marshal.FinalReleaseComObject(rcw); }
        catch { /* already released */ }
    }

    /// <summary>
    /// Launches a program in the current session (useful for testing the launch path).
    /// </summary>
    public LaunchResult LaunchInCurrentSession(string exePath, string? arguments = null)
    {
        var sessionId = Process.GetCurrentProcess().SessionId;
        return LaunchInChildSession(exePath, (uint)sessionId, arguments);
    }
}