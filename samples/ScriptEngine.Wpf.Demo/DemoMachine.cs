namespace ScriptEngine.Wpf.Demo;

/// <summary>宿主传给脚本的上下文；脚本里用 <c>context.GetHostContext&lt;DemoMachine&gt;()</c> 取得。</summary>
public sealed class DemoMachine
{
    /// <summary>当前产品编号。</summary>
    public string ProductId { get; set; } = "A001";

    /// <summary>X 轴位置，单位毫米。</summary>
    public double PositionX { get; private set; }

    /// <summary>移动 X 轴（模拟，100 毫米/秒）。</summary>
    /// <param name="target">目标位置，单位毫米。</param>
    /// <param name="cancellationToken">取消时轴停在当前位置。</param>
    public async Task MoveXAsync(double target, CancellationToken cancellationToken)
    {
        while (Math.Abs(target - PositionX) > 0.001)
        {
            await Task.Delay(20, cancellationToken);
            PositionX += Math.Max(-2, Math.Min(2, target - PositionX));
        }
    }
}
