namespace ScriptEngine;

/// <summary>一个脚本服务从创建到现在的运行数据。</summary>
/// <param name="Scripts">每个脚本的运行数据，按脚本标识排序；不含匿名脚本。</param>
/// <param name="ScriptCapacity">最多保留多少个脚本；超出后移除最久没有运行的，它的次数再从零开始。</param>
/// <param name="Compilation">编译和编译缓存。</param>
/// <param name="References">为脚本加载的 DLL；与主程序共用的不在里面。</param>
/// <param name="LoadedRevisions">这个服务已加载的脚本版本数。</param>
/// <param name="ScriptAssembliesInMemory">
/// 整个进程内存里的脚本版本数。换掉的旧版本要等垃圾回收，短时间比 <paramref name="LoadedRevisions"/> 多是正常的；
/// 一直增长说明还有对象引用着旧版本，例如脚本订阅了主程序的事件没有取消。.NET Framework 不能卸载，换掉的旧版本一直都在。
/// </param>
public sealed record RoslynScriptStatistics(
    IReadOnlyList<RoslynScriptRunStatistics> Scripts,
    int ScriptCapacity,
    RoslynScriptCompilationStatistics Compilation,
    IReadOnlyList<RoslynScriptLoadedReference> References,
    int LoadedRevisions,
    int ScriptAssembliesInMemory);

/// <summary>一个脚本的运行数据。</summary>
/// <param name="ScriptId">执行时使用的脚本标识。</param>
/// <param name="Revisions">已加载的版本，第一个是当前的，其余是还有执行没结束的旧版本。</param>
/// <param name="ActiveRuns">正在执行的数量。</param>
/// <param name="SucceededRuns">执行成功的次数。</param>
/// <param name="FailedRuns">执行失败的次数，包括编译不通过和死循环被强制停止。</param>
/// <param name="CanceledRuns">按调用方要求取消的次数。</param>
/// <param name="LastStartedAt">最近一次开始执行的时间。</param>
/// <param name="LastDuration">最近一次脚本代码的执行时间，不含编译；使用断点的执行不计入各项耗时。</param>
/// <param name="AverageDuration">平均执行时间。</param>
/// <param name="MaxDuration">最长执行时间。</param>
/// <param name="LastError">最近一次失败的原因和行列号，之后执行成功也保留。</param>
/// <param name="LastErrorAt">最近一次失败的时间。</param>
public sealed record RoslynScriptRunStatistics(
    string ScriptId,
    IReadOnlyList<string> Revisions,
    int ActiveRuns,
    long SucceededRuns,
    long FailedRuns,
    long CanceledRuns,
    DateTimeOffset LastStartedAt,
    TimeSpan LastDuration,
    TimeSpan AverageDuration,
    TimeSpan MaxDuration,
    RoslynScriptDiagnostic? LastError,
    DateTimeOffset? LastErrorAt);

/// <summary>编译和编译缓存的数据。</summary>
/// <param name="Count">实际编译的次数。</param>
/// <param name="FailedCount">编译不通过的次数。</param>
/// <param name="TotalDuration">编译用掉的总时间。</param>
/// <param name="CacheHits">直接用缓存、没有编译的次数。</param>
/// <param name="CachedCount">缓存里的编译结果数。</param>
/// <param name="CacheCapacity">缓存容量；同时使用的脚本超过它时会反复编译。</param>
public sealed record RoslynScriptCompilationStatistics(
    long Count,
    long FailedCount,
    TimeSpan TotalDuration,
    long CacheHits,
    int CachedCount,
    int CacheCapacity);

/// <summary>为脚本加载的一个 DLL。</summary>
/// <param name="Name">程序集名称。</param>
/// <param name="Path">文件位置。</param>
/// <param name="ModuleVersionId">每次生成都不同的标识；与文件现在的不一样，说明文件在加载后换过。</param>
/// <param name="ScriptIds">正在使用它的脚本，匿名脚本以 anonymous: 开头。</param>
public sealed record RoslynScriptLoadedReference(
    string Name,
    string Path,
    Guid ModuleVersionId,
    IReadOnlyList<string> ScriptIds);
