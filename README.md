# DP.ScriptEngine

C# 脚本引擎：编译、执行、代码补全和编辑器控件，支持在 Visual Studio 里断点调试。支持 .NET Framework 4.8 和 .NET 8。DP.WorkFlow 的脚本节点和 DP.ActionEngine 的动作脚本都引用它。

| 包 | 内容 |
| --- | --- |
| DP.ScriptEngine | 编译、执行、热替换、语言服务、调试 |
| DP.ScriptEngine.Workspaces | 项目级补全和语义编辑 |
| DP.ScriptEngine.Wpf | 脚本编辑器控件 |

## 调试脚本

WPF 编辑器控件设置 `DebugSource` 后，顶部会出现“调试 / 结束调试”：

```csharp
editor.DebugSource = () => new RoslynScriptDebugSource(scriptId, source);  // 执行时使用的标识和完整源码
```

不用编辑器控件时直接调用：

```csharp
await RoslynScriptDebugging.StartAsync(new RoslynScriptDebugSource(scriptId, source));  // 附加调试器并打开源码文件
RoslynScriptDebugging.Disable();                                                        // 停止输出调试源码
```

调试开关对进程内所有脚本生效，打开后脚本下一次执行改用带源码文件的模块。

宿主给脚本计超时时，用 `RoslynScriptDebugging.IsDebugging` 判断是否暂停计时。源码文件是只读副本，脚本仍在宿主的编辑器里修改。

试用：用 Visual Studio 打开 `DP.ScriptEngine.sln`，启动 `samples/ScriptEngine.Wpf.Demo`，点“调试”后在打开的源码里下断点，再点“运行”。

## 脚本运行出错

引擎原样抛出脚本异常，用异常对象查出错的位置：

```csharp
catch (Exception exception)
{
    var location = RoslynScriptErrorLocation.Find(exception);              // 文件、行、列；异常被包装过也能找到
    var error = service.GetLastRuntimeError(scriptId, editor.ScriptText);  // 编辑器可直接显示和跳转的诊断
}
```

为了行号准确，脚本默认不做 JIT 优化，纯计算的长循环因此慢 2 到 4 倍，调用已有库的代码不受影响。计算量大的脚本在 using 之后加一行 `[assembly: System.Diagnostics.Debuggable(false, false)]` 可以恢复全速，代价是报错时没有行号。

测试运行 `tools/Test-ScriptEngine.ps1`，打包运行 `tools/Pack-ScriptEngine.ps1`。
