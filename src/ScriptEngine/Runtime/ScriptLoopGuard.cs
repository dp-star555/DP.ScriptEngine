using System.ComponentModel;
using System.Diagnostics;

namespace ScriptEngine;

/// <summary>
/// 让不检查取消令牌的脚本循环也能停下来。引擎编译时在每个循环体开头加一次 <see cref="Pending"/> 判断，
/// 平时只读一个静态字段；有脚本取消后还没结束时才进入 <see cref="Check"/>。供编译产物调用，脚本不需要使用。
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ScriptLoopGuard
{
    private static readonly AsyncLocal<Run?> Current = new();

    /// <summary>已经取消但还没结束的脚本数量，大于 0 时循环才需要检查。</summary>
#pragma warning disable CA2211 // 编译产物直接读字段，循环里不多一次方法调用。
    public static volatile int Pending;
#pragma warning restore CA2211

    private static int _pendingCount;

    /// <summary>当前脚本取消后超过等待时间仍在循环时抛出 <see cref="ScriptLoopStoppedException"/>。</summary>
    public static void Check() => Current.Value?.ThrowIfOverdue();

    /// <summary>登记一次执行；释放前，本次执行里（包括它启动的任务和线程）的循环受取消令牌约束。</summary>
    internal static IDisposable? Enter(CancellationToken cancellationToken, TimeSpan delay)
    {
        if (!cancellationToken.CanBeCanceled || delay == Timeout.InfiniteTimeSpan) return null;
        var run = new Run(cancellationToken, delay);
        Current.Value = run;
        return run;
    }

    private static void ChangePending(int change)
    {
        lock (Current) Pending = _pendingCount += change;
    }

    private sealed class Run : IDisposable
    {
        private readonly CancellationToken _cancellationToken;
        private readonly TimeSpan _delay;
        private readonly CancellationTokenRegistration _registration;
        private Stopwatch? _sinceCanceled;
        private int _state;

        public Run(CancellationToken cancellationToken, TimeSpan delay)
        {
            _cancellationToken = cancellationToken;
            _delay = delay;
            _registration = cancellationToken.Register(static state => ((Run)state!).OnCanceled(), this);
        }

        public void ThrowIfOverdue()
        {
            // 留出时间让脚本自己收尾，例如 finally 里逐个停止轴的循环。
            if (Volatile.Read(ref _sinceCanceled) is { } since && since.Elapsed >= _delay)
                throw new ScriptLoopStoppedException(_cancellationToken);
        }

        public void Dispose()
        {
            _registration.Dispose();
            if (Interlocked.Exchange(ref _state, 2) == 1) ChangePending(-1);
        }

        private void OnCanceled()
        {
            Volatile.Write(ref _sinceCanceled, Stopwatch.StartNew());
            if (Interlocked.CompareExchange(ref _state, 1, 0) == 0) ChangePending(1);
        }
    }
}

/// <summary>脚本取消后循环一直不结束，被引擎强制停止。出错的循环用 <see cref="RoslynScriptErrorLocation.Find"/> 查询。</summary>
public sealed class ScriptLoopStoppedException : OperationCanceledException
{
    /// <summary>创建异常。</summary>
    /// <param name="cancellationToken">已经取消的令牌。</param>
    public ScriptLoopStoppedException(CancellationToken cancellationToken)
        : base("脚本取消后循环没有结束，已强制停止。", cancellationToken)
    {
    }
}
