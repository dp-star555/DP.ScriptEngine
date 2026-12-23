# DP.ScriptEngine

C# 脚本引擎：编译、执行、代码补全和编辑器控件，支持在 Visual Studio 里断点调试。支持 .NET Framework 4.8 和 .NET 8。DP.WorkFlow 的脚本节点和 DP.ActionEngine 的动作脚本都引用它。

| 包 | 内容 |
| --- | --- |
| DP.ScriptEngine | 编译、执行、热替换、语言服务、调试 |
| DP.ScriptEngine.Workspaces | 项目级补全和语义编辑 |
| DP.ScriptEngine.WinForms / DP.ScriptEngine.Wpf | 脚本编辑器控件 |

## 调试脚本

WPF 编辑器控件设置 `DebugSource` 后，顶部会出现“调试 / 结束调试”：

```csharp
editor.DebugSource = () => new RoslynScriptDebugSource(scriptId, source);  // 执行时使用的标识和完整源码
```

不用编辑器控件时直接调用：

```csharp
await RoslynScriptDebugging.StartAsync(new RoslynScriptDebugSource(scriptId, source));  // 附加调试器并打开源码文件
RoslynScriptDebugging.Disable();                                                        // 恢复 Release 编译
```

调试开关对进程内所有脚本生效，打开后脚本下一次执行改用 Debug 编译。

宿主给脚本计超时时，用 `RoslynScriptDebugging.IsDebugging` 判断是否暂停计时。源码文件是只读副本，脚本仍在宿主的编辑器里修改。

试用：用 Visual Studio 打开 `DP.ScriptEngine.sln`，启动 `samples/ScriptEngine.Wpf.Demo`，点“调试”后在打开的源码里下断点，再点“运行”。

测试运行 `tools/Test-ScriptEngine.ps1`，打包运行 `tools/Pack-ScriptEngine.ps1`。
