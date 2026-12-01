using System.Reflection;

namespace DotNext.Threading.Tasks;

public sealed class SynchronizationTests : Test
{
    [Fact]
    public static void GetResult()
    {
        var task = Task.FromResult(42);
        var result = task.GetResult(TimeSpan.Zero);
        Null(result.Error);
        True(result.IsSuccessful);
        Equal(42, result.Value);

        result = task.GetResult(CancellationToken.None);
        Null(result.Error);
        True(result.IsSuccessful);
        Equal(42, result.Value);

        task = Task.FromCanceled<int>(new CancellationToken(true));
        result = task.GetResult(TimeSpan.Zero);
        NotNull(result.Error);
        False(result.IsSuccessful);
        Throws<TaskCanceledException>(() => result.Value);
    }

    [Fact]
    public static void GetDynamicResult()
    {
        Task task = Task.FromResult(42);
        var result = task.GetResult(CancellationToken.None);
        Equal(42, result);
        result = task.GetResult(TimeSpan.Zero);
        Equal(42, result);
        task = Task.CompletedTask;
        result = task.GetResult(CancellationToken.None);
        Equal(Missing.Value, result);
        result = task.GetResult(TimeSpan.Zero);
        Equal(Missing.Value, result);
        task = Task.FromCanceled(new CancellationToken(true));
        result = task.GetResult(CancellationToken.None);
        IsType<TaskCanceledException>(result.Error);
        task = Task.FromException(new InvalidOperationException());
        result = task.GetResult(TimeSpan.Zero);
        IsType<InvalidOperationException>(result.Error);
    }

    [Fact(Timeout = TestTimeouts.Default)]
    public static async Task WhenAllWithResult2()
    {
        var source1 = new TaskCompletionSource<int>();
        var source2 = new TaskCompletionSource<int>();

        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(100);
            source1.SetResult(10);
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(200);
            source2.SetResult(20);
        });

        var (result1, result2) = await Task.WhenAll<int, int>(source1.Task, source2.Task);

        Equal(10, result1.Value);
        Equal(20, result2.Value);
    }

    [Fact(Timeout = TestTimeouts.Default)]
    public static async Task WhenAllWithResult3()
    {
        var source1 = new TaskCompletionSource<int>();
        var source2 = new TaskCompletionSource<int>();
        var source3 = new TaskCompletionSource<int>();

        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(100);
            source1.SetResult(10);
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(200);
            source2.SetResult(20);
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(170);
            source3.SetResult(30);
        });

        var (result1, result2, result3) = await Task.WhenAll<int, int, int>(source1.Task, source2.Task, source3.Task);

        Equal(10, result1.Value);
        Equal(20, result2.Value);
        Equal(30, result3.Value);
    }

    [Fact(Timeout = TestTimeouts.Default)]
    public static async Task WhenAllWithResult4()
    {
        var source1 = new TaskCompletionSource<int>();
        var source2 = new TaskCompletionSource<int>();
        var source3 = new TaskCompletionSource<int>();
        var source4 = new TaskCompletionSource<int>();

        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(100);
            source1.SetResult(10);
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(200);
            source2.SetResult(20);
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(170);
            source3.SetResult(30);
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(120);
            source4.SetResult(40);
        });

        var (result1, result2, result3, result4) = await Task.WhenAll<int, int, int, int>(source1.Task, source2.Task, source3.Task, source4.Task);

        Equal(10, result1.Value);
        Equal(20, result2.Value);
        Equal(30, result3.Value);
        Equal(40, result4.Value);
    }

    [Fact(Timeout = TestTimeouts.Default)]
    public static async Task WhenAllWithResult5()
    {
        var source1 = new TaskCompletionSource<int>();
        var source2 = new TaskCompletionSource<int>();
        var source3 = new TaskCompletionSource<int>();
        var source4 = new TaskCompletionSource<int>();
        var source5 = new TaskCompletionSource<int>();

        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(100);
            source1.SetResult(10);
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(200);
            source2.SetResult(20);
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(170);
            source3.SetResult(30);
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(120);
            source4.SetResult(40);
        });
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(180);
            source5.SetResult(50);
        });

        var (result1, result2, result3, result4, result5) = await Task.WhenAll<int, int, int, int, int>(source1.Task, source2.Task, source3.Task, source4.Task, source5.Task);

        Equal(10, result1.Value);
        Equal(20, result2.Value);
        Equal(30, result3.Value);
        Equal(40, result4.Value);
        Equal(50, result5.Value);
    }

    [Fact]
    public static void SynchronousWait()
    {
        var cts = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var task = new ValueTask(cts.Task);
            task.Wait();
            
            // ensure that the current thread in not interrupted
            Thread.Sleep(0);
        });
        
        thread.Start();
        Thread.Sleep(100);

        cts.TrySetResult();
        thread.Join();
    }

    [Fact]
    public static void SynchronousWaitWithResult()
    {
        const int expected = 42;
        var cts = new TaskCompletionSource<int>();
        var thread = new Thread(() =>
        {
            var task = new ValueTask<int>(cts.Task);
            Equal(expected, task.Wait());

            // ensure that the current thread in not interrupted
            Thread.Sleep(0);
        });

        thread.Start();
        Thread.Sleep(100);

        cts.TrySetResult(42);
        thread.Join();
    }

    [Fact(Timeout = TestTimeouts.Default)]
    public static async Task InterruptedSynchronousWait()
    {
        var task = Task.Factory.StartNew(static () =>
        {
            var source = new TaskCompletionSource();
            var task = new ValueTask(source.Task);

            Thread.CurrentThread.Interrupt();
            Throws<ThreadInterruptedException>(() => task.Wait());

            // the continuation is called synchronously on the current thread, and must not interrupt it
            source.SetResult();
            Thread.Sleep(0);

            // the parker is reused by the next wait on the same thread
            source = new();
            task = new(source.Task);
            ThreadPool.UnsafeQueueUserWorkItem(static source =>
            {
                Thread.Sleep(100);
                source.SetResult();
            }, source, preferLocal: false);
            task.Wait();
        }, TaskCreationOptions.LongRunning);

        await task.WaitAsync(DefaultTimeout, TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = TestTimeouts.Default)]
    public static async Task SynchronousWaitWithLockedValueTaskSource()
    {
        using var source = new LockedValueTaskSource(DefaultTimeout, TestToken);
        var waiterTask = Task.Factory.StartNew(() =>
        {
            var task = new ValueTask(source, token: 0);
            task.Wait();
        }, TaskCreationOptions.LongRunning);

        var completerTask = Task.Factory.StartNew(source.Complete, TaskCreationOptions.LongRunning);
        await Task.WhenAll(waiterTask, completerTask).WaitAsync(DefaultTimeout, TestToken);
    }

    private sealed class LockedValueTaskSource(TimeSpan timeout, CancellationToken cancellationToken) : System.Threading.Tasks.Sources.IValueTaskSource, IDisposable
    {
        private readonly System.Threading.Lock syncRoot = new();
        private readonly ManualResetEventSlim registered = new(initialState: false);
        private readonly ManualResetEventSlim completerHoldingLock = new(initialState: false);
        private readonly ManualResetEventSlim waiterCheckingStatus = new(initialState: false);
        private Action<object?>? continuation;
        private object? state;
        private int checkAfterRegistration;
        private bool completed;

        public void Complete()
        {
            True(registered.Wait(timeout, cancellationToken));
            lock (syncRoot)
            {
                completerHoldingLock.Set();
                True(waiterCheckingStatus.Wait(timeout, cancellationToken));
                completed = true;
                continuation?.Invoke(state);
            }
        }

        public void GetResult(short token)
        {
            lock (syncRoot)
            {
                True(completed);
            }
        }

        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token)
        {
            if (Interlocked.CompareExchange(ref checkAfterRegistration, 2, 1) is 1)
            {
                True(completerHoldingLock.Wait(timeout, cancellationToken));
                waiterCheckingStatus.Set();
            }

            lock (syncRoot)
            {
                return completed
                    ? System.Threading.Tasks.Sources.ValueTaskSourceStatus.Succeeded
                    : System.Threading.Tasks.Sources.ValueTaskSourceStatus.Pending;
            }
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags)
        {
            lock (syncRoot)
            {
                this.continuation = continuation;
                this.state = state;
                Volatile.Write(ref checkAfterRegistration, 1);
            }

            registered.Set();
        }

        public void Dispose()
        {
            registered.Dispose();
            completerHoldingLock.Dispose();
            waiterCheckingStatus.Dispose();
        }
    }
}