# DP.ScriptEngine

C# 脚本引擎：编译、执行、代码补全和编辑器控件，支持在 Visual Studio 里断点调试。支持 .NET Framework 4.8 和 .NET 8。DP.WorkFlow 的脚本节点和 DP.ActionEngine 的动作脚本都引用它。

| 包 | 内容 |
| --- | --- |
| DP.ScriptEngine | 编译、执行、热替换、语言服务、调试 |
| DP.ScriptEngine.Workspaces | 项目级补全和语义编辑 |
| DP.ScriptEngine.WinForms / DP.ScriptEngine.Wpf | 脚本编辑器控件 |

## 调试脚本

```csharp
RoslynScriptDebugging.Enable();                                  // 进程内所有脚本下一次执行改用 Debug 编译
var path = RoslynScriptDebugging.WriteSource(scriptId, source);  // 在 Visual Studio 里打开这个文件下断点
RoslynScriptDebugging.AttachDebugger();                          // 未附加时弹出调试器选择窗口
RoslynScriptDebugging.Disable();                                 // 恢复 Release 编译
```

宿主给脚本计超时时，用 `RoslynScriptDebugging.IsDebugging` 判断是否暂停计时。源码文件是只读副本，脚本仍在宿主的编辑器里修改。

测试运行 `tools/Test-ScriptEngine.ps1`，打包运行 `tools/Pack-ScriptEngine.ps1`。
