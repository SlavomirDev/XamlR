using System.Runtime.CompilerServices;
using Microsoft.Maui.Dispatching;

namespace XamlR.Client.Tests;

/// <summary>
/// MAUI 10 bindings dispatch property changes through <see cref="IDispatcher"/>; a plain test process has none, so install an
/// inline dispatcher for every thread before any test runs (a real app always has the platform dispatcher).
/// </summary>
internal static class TestDispatcherSetup
{
    [ModuleInitializer]
    internal static void Install() => DispatcherProvider.SetCurrent(new InlineDispatcherProvider());

    /// <summary>A dispatcher for the code of one test only (it flows with its awaits), e.g. <see cref="QueueDispatcher"/>.</summary>
    internal static readonly AsyncLocal<IDispatcher?> Override = new();

    private sealed class InlineDispatcherProvider : IDispatcherProvider
    {
        private static readonly InlineMauiDispatcher Instance = new();

        public IDispatcher? GetForCurrentThread() => Override.Value ?? Instance;
    }

    private sealed class InlineMauiDispatcher : IDispatcher
    {
        public bool IsDispatchRequired => false;

        public bool Dispatch(Action action)
        {
            action();
            return true;
        }

        public bool DispatchDelayed(TimeSpan delay, Action action)
        {
            _ = Task.Delay(delay).ContinueWith(_ => action(), TaskScheduler.Default);
            return true;
        }

        public IDispatcherTimer CreateTimer() => throw new NotSupportedException();
    }
}

/// <summary>A UI thread whose turns the test runs itself: what is dispatched waits for <see cref="RunAll"/> (as a later turn would).</summary>
internal sealed class QueueDispatcher : IDispatcher
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _queue = new();

    public bool IsDispatchRequired => false;

    public bool Dispatch(Action action)
    {
        _queue.Enqueue(action);
        return true;
    }

    public bool DispatchDelayed(TimeSpan delay, Action action)
    {
        _ = Task.Delay(delay).ContinueWith(_ => _queue.Enqueue(action), TaskScheduler.Default);
        return true;
    }

    public IDispatcherTimer CreateTimer() => throw new NotSupportedException();

    public void RunAll()
    {
        while (_queue.TryDequeue(out var action))
        {
            action();
        }
    }
}
