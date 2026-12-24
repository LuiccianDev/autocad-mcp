using System;
using System.Collections.Concurrent;
using System.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using AutoCAD.Gateway.Contracts;

namespace AutoCAD.Gateway.Core;

/// <summary>
/// Manages concurrent queue and safe command dispatching onto the AutoCAD main UI thread via Application.Idle.
/// </summary>
public sealed class AutoCADCommandDispatcher : IAutoCADCommandDispatcher
{
    /// <summary>
    /// Upper bound for keeping <see cref="IsExecuteInFlight"/> active after dispatching a command string,
    /// ensuring the human console is never permanently locked if a command hangs or prompts for input.
    /// </summary>
    public const int ExecuteInFlightTimeoutMs = 5_000;

    private readonly record struct QueuedCommand(Document? ExpectedDocument, string Command);

    private static long _executeActiveUntilTickMs;
    private static int _idleClearSubscribed;
    private static readonly EventHandler ClearExecuteOnIdleHandler = static (_, _) => TryClearExecuteInFlight();

    private readonly ConcurrentQueue<QueuedCommand> _commandQueue = new();
    private readonly Lock _enqueueLock = new();
    private readonly EventHandler _idleHandler;
    private int _idleSubscribed;

    /// <summary>
    /// Returns true while a Gateway <c>/execute</c> command string is still draining in AutoCAD
    /// (bounded by <see cref="ExecuteInFlightTimeoutMs"/>).
    /// </summary>
    public static bool IsExecuteInFlight =>
        Environment.TickCount64 < Interlocked.Read(ref _executeActiveUntilTickMs);

    private static void MarkExecuteInFlight()
    {
        long targetTick = Environment.TickCount64 + ExecuteInFlightTimeoutMs;
        while (true)
        {
            long current = Interlocked.Read(ref _executeActiveUntilTickMs);
            if (current >= targetTick)
            {
                break;
            }

            if (Interlocked.CompareExchange(ref _executeActiveUntilTickMs, targetTick, current) == current)
            {
                break;
            }
        }

        if (Interlocked.CompareExchange(ref _idleClearSubscribed, 1, 0) == 0)
        {
            try
            {
                Autodesk.AutoCAD.ApplicationServices.Application.Idle += ClearExecuteOnIdleHandler;
            }
            catch
            {
                Interlocked.Exchange(ref _idleClearSubscribed, 0);
            }
        }
    }

    private static void TryClearExecuteInFlight()
    {
        try
        {
            int cmdActive = 0;
            try
            {
                object? raw = Autodesk.AutoCAD.ApplicationServices.Application.GetSystemVariable("CMDACTIVE");
                cmdActive = Convert.ToInt32(raw, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                cmdActive = 0;
            }

            if (cmdActive == 0 || Environment.TickCount64 >= Interlocked.Read(ref _executeActiveUntilTickMs))
            {
                Interlocked.Exchange(ref _executeActiveUntilTickMs, 0);
                Autodesk.AutoCAD.ApplicationServices.Application.Idle -= ClearExecuteOnIdleHandler;
                Interlocked.Exchange(ref _idleClearSubscribed, 0);
            }
        }
        catch
        {
            Interlocked.Exchange(ref _executeActiveUntilTickMs, 0);
            try
            {
                Autodesk.AutoCAD.ApplicationServices.Application.Idle -= ClearExecuteOnIdleHandler;
            }
            catch
            {
            }
            Interlocked.Exchange(ref _idleClearSubscribed, 0);
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AutoCADCommandDispatcher"/> class.
    /// </summary>
    public AutoCADCommandDispatcher()
    {
        _idleHandler = new EventHandler(ExecuteCommandsOnIdle);
    }

    /// <inheritdoc/>
    public void EnqueueCommand(string command) =>
        EnqueueInternal(expectedDocument: null, command);

    /// <inheritdoc/>
    public void EnqueueCommand(Document expectedDocument, string command) =>
        EnqueueInternal(expectedDocument, command);

    /// <inheritdoc/>
    public void DispatchCommand(Document document, string command)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (string.IsNullOrWhiteSpace(command)) return;

        MarkExecuteInFlight();

        // \x03\x03 cancels any previous stuck command before injecting the payload.
        string safeCommand = "\x03\x03" + command;
        document.SendStringToExecute(safeCommand, true, false, false);
    }

    private void EnqueueInternal(Document? expectedDocument, string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return;

        lock (_enqueueLock)
        {
            if (_commandQueue.Count >= SecurityPolicy.MaxCommandQueueDepth)
            {
                throw new AcadGatewayException(
                    "queue_full",
                    $"AutoCAD command queue is full (limit: {SecurityPolicy.MaxCommandQueueDepth}). Retry after pending commands complete.");
            }

            _commandQueue.Enqueue(new QueuedCommand(expectedDocument, command));
        }

        SubscribeIdleIfNeeded();
        MainThread.WakeMainWindowLoop();
    }

    private void SubscribeIdleIfNeeded()
    {
        if (Interlocked.CompareExchange(ref _idleSubscribed, 1, 0) == 0)
        {
            try
            {
                Autodesk.AutoCAD.ApplicationServices.Application.Idle += _idleHandler;
            }
            catch
            {
                Interlocked.Exchange(ref _idleSubscribed, 0);
                throw;
            }
        }
    }

    /// <summary>
    /// Event handler for AutoCAD Application.Idle processing pending queued commands on the main thread.
    /// </summary>
    private void ExecuteCommandsOnIdle(object? sender, EventArgs e)
    {
        // Unbind immediately to avoid repeated invocation or tight loops on UI thread
        Autodesk.AutoCAD.ApplicationServices.Application.Idle -= _idleHandler;
        Interlocked.Exchange(ref _idleSubscribed, 0);

        Document? doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
        if (doc is null) return;

        try
        {
            while (_commandQueue.TryDequeue(out QueuedCommand item))
            {
                if (string.IsNullOrEmpty(item.Command)) continue;

                if (item.ExpectedDocument is not null && !ReferenceEquals(doc, item.ExpectedDocument))
                {
                    System.Diagnostics.Trace.TraceWarning(
                        "Dropped queued /execute command because MdiActiveDocument switched before idle dispatch.");
                    continue;
                }

                try
                {
                    Acad.ValidateWritable(doc, DocumentSessionManager.GetOrCreate(doc), requireIdle: false);
                }
                catch (AcadGatewayException ex)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        "Dropped queued /execute command at idle time due to write guard ({0}): {1}", ex.Code, ex.Message);
                    continue;
                }

                DispatchCommand(doc, item.Command);
            }
        }
        finally
        {
            // Re-arm if a background caller enqueued while we were detaching or draining.
            if (!_commandQueue.IsEmpty)
            {
                SubscribeIdleIfNeeded();
            }
        }
    }
}
