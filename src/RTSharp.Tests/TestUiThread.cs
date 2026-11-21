using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

using Avalonia.Threading;

namespace RTSharp.Tests;

/// <summary>
/// Runs test code on one thread that owns <see cref="Dispatcher.UIThread"/>, as the app's UI thread does, so work posted to it
/// runs on <see cref="Dispatcher.RunJobs(DispatcherPriority?)"/>
/// </summary>
internal static class TestUiThread
{
    private static readonly BlockingCollection<Action> Queue = [];

    static TestUiThread()
    {
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() => {
            // The first thread to touch it becomes the UI thread
            _ = Dispatcher.UIThread;
            ready.Set();

            foreach (var action in Queue.GetConsumingEnumerable())
                action();
        }) {
            IsBackground = true,
            Name = "Test UI thread"
        };
        thread.Start();
        ready.Wait();
    }

    public static void Run(Action Test)
    {
        ExceptionDispatchInfo? error = null;
        using var done = new ManualResetEventSlim();

        Queue.Add(() => {
            try {
                Test();
            } catch (Exception ex) {
                error = ExceptionDispatchInfo.Capture(ex);

                try {
                    Dispatcher.UIThread.RunJobs();
                } catch { }
            } finally {
                done.Set();
            }
        });

        done.Wait();
        error?.Throw();
    }
}
