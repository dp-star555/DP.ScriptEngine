namespace ScriptEngine.Workspaces;

/// <summary>项目查找引用完成事件参数。</summary>
public sealed class ScriptReferencesFoundEventArgs : EventArgs
{
    /// <summary>创建查找引用完成事件。</summary>
    public ScriptReferencesFoundEventArgs(IReadOnlyList<RoslynScriptReferenceLocation> locations) => Locations = locations;

    /// <summary>项目中的声明和引用位置。</summary>
    public IReadOnlyList<RoslynScriptReferenceLocation> Locations { get; }

    /// <summary>宿主是否已经展示结果；设为 true 可阻止内置结果窗口。</summary>
    public bool Handled { get; set; }
}

/// <summary>项目诊断更新事件参数。</summary>
public sealed class ScriptDiagnosticsUpdatedEventArgs : EventArgs
{
    /// <summary>创建诊断更新事件。</summary>
    public ScriptDiagnosticsUpdatedEventArgs(IReadOnlyList<RoslynScriptDiagnostic> diagnostics) => Diagnostics = diagnostics;

    /// <summary>当前项目全部诊断。</summary>
    public IReadOnlyList<RoslynScriptDiagnostic> Diagnostics { get; }
}
