using System.Diagnostics;
using ScriptEngine.Debugging;

namespace ScriptEngine.Runtime;

/// <summary>一个脚本累计的运行数据；同一脚本可能同时在多个线程上执行。</summary>
internal sealed class ScriptRunRecord
{
    private readonly object _gate = new();
    private int _active;
    private long _succeeded;
    private long _failed;
    private long _canceled;
    private long _timed;
    private long _totalTicks;
    private long _maxTicks;
    private long _lastTicks;
    private DateTimeOffset _startedAt;
    private ScriptRuntimeError? _runtimeError;
    private RoslynScriptDiagnostic? _lastError;
    private DateTimeOffset? _lastErrorAt;

    /// <summary>最近一次运行抛出的异常；之后运行成功就没有了。</summary>
    public ScriptRuntimeError? CurrentError
    {
        get { lock (_gate) return _runtimeError; }
    }

    /// <summary>开始一次执行；结束时必须调用返回对象的 Succeed、Cancel 或 Fail 之一。</summary>
    public ScriptRun Start()
    {
        lock (_gate)
        {
            _active++;
            _startedAt = DateTimeOffset.Now;
        }
        return new ScriptRun(this);
    }

    public void Succeed(long? ticks)
    {
        lock (_gate)
        {
            EndLocked(ticks);
            _succeeded++;
            _runtimeError = null;
        }
    }

    public void Cancel(long? ticks)
    {
        lock (_gate)
        {
            EndLocked(ticks);
            _canceled++;
        }
    }

    /// <param name="ticks">脚本代码的执行时间；没有执行到脚本时为 null。</param>
    /// <param name="error">失败原因。</param>
    /// <param name="runtimeError">脚本抛出的异常；编译不通过时为 null。</param>
    public void Fail(long? ticks, RoslynScriptDiagnostic error, ScriptRuntimeError? runtimeError)
    {
        lock (_gate)
        {
            EndLocked(ticks);
            _failed++;
            _lastError = error;
            _lastErrorAt = DateTimeOffset.Now;
            if (runtimeError is not null) _runtimeError = runtimeError;
        }
    }

    public RoslynScriptRunStatistics GetStatistics(string scriptId, IReadOnlyList<string> revisions)
    {
        lock (_gate)
        {
            return new RoslynScriptRunStatistics(
                scriptId,
                revisions,
                _active,
                _succeeded,
                _failed,
                _canceled,
                _startedAt,
                ToTimeSpan(_lastTicks),
                ToTimeSpan(_timed == 0 ? 0 : _totalTicks / _timed),
                ToTimeSpan(_maxTicks),
                _lastError,
                _lastErrorAt);
        }
    }

    private void EndLocked(long? ticks)
    {
        _active--;
        if (ticks is not { } value) return;
        _timed++;
        _lastTicks = value;
        _totalTicks += value;
        _maxTicks = Math.Max(_maxTicks, value);
    }

    private static TimeSpan ToTimeSpan(long ticks) => TimeSpan.FromTicks((long)(ticks * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));
}

/// <summary>脚本的一次执行。</summary>
internal sealed class ScriptRun
{
    private readonly ScriptRunRecord _record;

    public ScriptRun(ScriptRunRecord record) => _record = record;

    /// <summary>脚本代码的执行时间，单位是 <see cref="Stopwatch"/> 的计时周期；不计时的执行为 null。</summary>
    public long? Ticks { get; set; }

    /// <summary>异常在脚本里的位置；不是脚本代码抛出的为 null。</summary>
    public RoslynScriptErrorLocation? Location { get; set; }

    public void Succeed() => _record.Succeed(Ticks);

    public void Cancel() => _record.Cancel(Ticks);

    public void Fail(Exception exception, IReadOnlyList<RoslynScriptSourceFile> files)
    {
        var error = new ScriptRuntimeError(exception, Location, files);
        _record.Fail(Ticks, error.ToDiagnostic(), error);
    }

    public void FailCompilation(RoslynScriptDiagnostic error) => _record.Fail(Ticks, error, null);
}
