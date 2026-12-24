# DP.ScriptEngine

C# 脚本引擎：编译、执行、代码补全和编辑器控件，支持在 Visual Studio 里断点调试。支持 .NET Framework 4.8 和 .NET 8。DP.WorkFlow 的脚本节点和 DP.ActionEngine 的动作脚本都引用它。

| 包 | 内容 |
| --- | --- |
| DP.ScriptEngine | 编译、执行、热替换、语言服务、调试 |
| DP.ScriptEngine.Workspaces | 项目级补全和语义编辑 |
| DP.ScriptEngine.Wpf | 脚本编辑器控件 |

## 调试脚本

WPF 编辑器控件设置 `ScriptId` 后，行号左侧出现断点栏，单击或按 F9 设置断点：

```csharp
editor.ScriptId = scriptId;  // 执行时使用的标识
```

脚本运行到断点时停在调试器里：已经在 Visual Studio 里调试的程序直接停下，否则系统弹出窗口选择 Visual Studio。没有断点的脚本不受影响。

不用编辑器控件时直接设置：

```csharp
RoslynScriptDebugging.SetBreakpoints(scriptId, new[] { new RoslynScriptBreakpoint("Program.cs", line, lineText) });
```

断点只保存在内存里。宿主给脚本计超时时，用 `RoslynScriptDebugging.HasBreakpoints(scriptId)` 判断是否暂停计时。调试器里打开的源码是只读副本，脚本仍在宿主的编辑器里修改。

试用：用 Visual Studio 打开 `DP.ScriptEngine.sln`，启动 `samples/ScriptEngine.Wpf.Demo`，设置断点后点“运行”。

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
