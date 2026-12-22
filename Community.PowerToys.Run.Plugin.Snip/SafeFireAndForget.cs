// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading.Tasks;

using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip;

/// <summary>
/// Runs an operation whose <see cref="Task"/> nobody awaits (toolbar / keyboard
/// handlers, dispatcher callbacks, prewarm) and observes it to completion, so a
/// fault is logged instead of surfacing as an unhandled Dispatcher exception or
/// an unobserved task exception in the PowerToys Run host process.
/// </summary>
/// <remarks>
/// The operation is invoked synchronously on the caller's thread, exactly like
/// <c>_ = FooAsync()</c>: its synchronous prefix and the synchronization context
/// it captures for its own <c>ConfigureAwait(true)</c> continuations are
/// unchanged. Only the observer continuation runs off-context. Cancellation is
/// an expected outcome (session closed, superseded request) and is not logged.
/// </remarks>
internal static class SafeFireAndForget
{
    public static void Run(Func<Task> operation, string context, Type logType)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(logType);
        string safeContext = string.IsNullOrWhiteSpace(context) ? "unnamed operation" : context;

        Task task;
        try
        {
            task = operation();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogFailure(safeContext, ex, logType);
            return;
        }

        if (task == null)
        {
            LogFailure(
                safeContext,
                new InvalidOperationException("Fire-and-forget operation returned a null task."),
                logType);
            return;
        }

        _ = ObserveAsync(task, safeContext, logType);
    }

    private static async Task ObserveAsync(Task task, string context, Type logType)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when the owning session/window goes away first.
        }
        catch (Exception ex)
        {
            LogFailure(context, ex, logType);
        }
    }

    private static void LogFailure(string context, Exception ex, Type logType)
    {
        try
        {
            Log.Exception($"Snip fire-and-forget failed ({context}): {ex.Message}", ex, logType);
        }
        catch
        {
            // Logging itself must never take down the host process; there is
            // nowhere left to report a logging failure to.
        }
    }
}
