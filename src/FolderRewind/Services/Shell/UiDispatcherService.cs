using Microsoft.UI.Dispatching;
using System;
using System.Threading.Tasks;

namespace FolderRewind.Services
{
    internal interface IUiDispatcher
    {
        bool HasThreadAccess { get; }
        bool TryEnqueue(Action action);
    }

    public static class UiDispatcherService
    {
        private sealed class XamlDispatcher(DispatcherQueue queue) : IUiDispatcher
        {
            public bool HasThreadAccess => queue.HasThreadAccess;
            public bool TryEnqueue(Action action) => queue.TryEnqueue(() => action());
        }

        private static volatile IUiDispatcher? _dispatcherQueue;

        internal static void InitializeResident(IUiDispatcher dispatcher) => _dispatcherQueue = dispatcher;

        public static void Initialize(DispatcherQueue? dispatcherQueue)
        {
            if (dispatcherQueue != null)
            {
                // 静默启动时，原生托盘和 XAML 消息循环由同一个 STA 线程接管。
                _dispatcherQueue = new XamlDispatcher(dispatcherQueue);
            }
        }

        public static void Enqueue(Action action)
        {
            if (action == null)
            {
                return;
            }

            var queue = _dispatcherQueue;
            if (queue == null || queue.HasThreadAccess)
            {
                // 启动早期或当前已在 UI 线程时直接执行，避免不必要的排队。
                action();
                return;
            }

            _ = queue.TryEnqueue(action);
        }

        internal static void Post(Action action)
        {
            var queue = _dispatcherQueue;
            if (queue is null) { action(); return; }
            if (!queue.TryEnqueue(action)) throw new InvalidOperationException("Failed to queue UI work.");
        }

        public static Task RunOnUiAsync(Action action)
        {
            if (action == null)
            {
                return Task.CompletedTask;
            }

            var queue = _dispatcherQueue;
            if (queue == null || queue.HasThreadAccess)
            {
                action();
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!queue.TryEnqueue(() =>
            {
                try
                {
                    action();
                    tcs.SetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }))
            {
                tcs.TrySetException(new InvalidOperationException("Failed to enqueue UI action."));
            }

            return tcs.Task;
        }

        public static Task<T> RunOnUiAsync<T>(Func<T> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            var queue = _dispatcherQueue;
            if (queue == null || queue.HasThreadAccess) return Task.FromResult(action());
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!queue.TryEnqueue(() =>
            {
                try { completion.SetResult(action()); }
                catch (Exception ex) { completion.SetException(ex); }
            })) completion.TrySetException(new InvalidOperationException("Failed to enqueue UI action."));
            return completion.Task;
        }

        public static Task<T> RunOnUiAsync<T>(Func<Task<T>> action)
        {
            if (action == null)
            {
                throw new ArgumentNullException(nameof(action));
            }

            var queue = _dispatcherQueue;
            if (queue == null || queue.HasThreadAccess)
            {
                return action();
            }

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!queue.TryEnqueue(() => _ = InvokeAsync()))
            {
                tcs.TrySetException(new InvalidOperationException("Failed to enqueue UI action."));
            }

            return tcs.Task;

            async Task InvokeAsync()
            {
                try
                {
                    // 异常透传给调用方，避免后台线程静默吞错。
                    tcs.SetResult(await action().ConfigureAwait(false));
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }
        }

        public static Task RunOnUiAsync(Func<Task> action)
        {
            if (action == null)
            {
                throw new ArgumentNullException(nameof(action));
            }

            var queue = _dispatcherQueue;
            if (queue == null || queue.HasThreadAccess)
            {
                return action();
            }

            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!queue.TryEnqueue(() => _ = InvokeAsync()))
            {
                tcs.TrySetException(new InvalidOperationException("Failed to enqueue UI action."));
            }

            return tcs.Task;

            async Task InvokeAsync()
            {
                try
                {
                    await action().ConfigureAwait(false);
                    tcs.SetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }
        }
    }
}
