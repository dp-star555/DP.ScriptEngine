using System.Diagnostics;
using ScriptEngine.Debugging;

namespace ScriptEngine;

/// <summary>
/// 进程级脚本调试开关。打开后，进程内所有 <see cref="RoslynScriptService"/> 下一次执行脚本时改用 Debug 编译，
/// 并把源码写到固定路径的 .cs 文件，在 Visual Studio 里打开该文件即可下断点。默认关闭，关闭时没有额外开销。
/// </summary>
public static class RoslynScriptDebugging
{
    private static readonly object Gate = new();
    private static ScriptDebugSession? _session;

    /// <summary>默认的源码和调试模块目录；路径固定，Visual Studio 重启后断点仍然有效。</summary>
    public static string DefaultDirectory { get; } = Path.Combine(Path.GetTempPath(), "DP.ScriptEngine", "debug");

    /// <summary>脚本调试打开或关闭后发生；在切换开关的线程上触发。</summary>
    public static event EventHandler? EnabledChanged;

    /// <summary>脚本调试是否已打开。</summary>
    public static bool IsEnabled => Session is not null;

    /// <summary>
    /// 脚本调试已打开并且已有调试器附加。停在断点时时间照常流逝，宿主应据此暂停脚本的超时计时。
    /// </summary>
    public static bool IsDebugging => IsEnabled && Debugger.IsAttached;

    internal static ScriptDebugSession? Session => Volatile.Read(ref _session);

    /// <summary>打开脚本调试；已经以同一目录打开时不做任何事。</summary>
    /// <param name="directory">源码和调试模块目录；为空时使用 <see cref="DefaultDirectory"/>。</param>
    public static void Enable(string? directory = null)
    {
        var root = Path.GetFullPath(string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory);
        bool opened;
        lock (Gate)
        {
            if (_session is not null && string.Equals(_session.Root, root, StringComparison.OrdinalIgnoreCase)) return;
            opened = _session is null;
            Volatile.Write(ref _session, new ScriptDebugSession(root));
        }
        if (opened) EnabledChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>关闭脚本调试；脚本下一次执行时恢复 Release 编译。源码文件保留，便于再次调试时沿用断点。</summary>
    public static void Disable()
    {
        lock (Gate)
        {
            if (_session is null) return;
            Volatile.Write(ref _session, null);
        }
        EnabledChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// 开始调试一段脚本：打开脚本调试，写出源码，附加调试器，再用系统关联的程序打开源码文件供下断点。
    /// 之后由宿主照常执行脚本即可命中断点。
    /// </summary>
    /// <param name="source">要调试的脚本。</param>
    /// <param name="fileName">要打开的源码文件；为空时打开第一个文件。</param>
    /// <returns>调试器是否已附加；用户取消附加时恢复调用前的状态并返回 <see langword="false"/>。</returns>
    public static Task<bool> StartAsync(RoslynScriptDebugSource source, string? fileName = null) =>
        StartAsync(source, fileName, AttachDebugger, OpenFile);

    internal static async Task<bool> StartAsync(
        RoslynScriptDebugSource source,
        string? fileName,
        Func<bool> attach,
        Action<string> open)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        var wasEnabled = IsEnabled;
        var attached = false;
        try
        {
            if (!wasEnabled) Enable();
            var files = source.Project.GetValidatedFiles();
            var paths = WriteSources(source.ScriptId, files);
            var index = files.ToList().FindIndex(file => string.Equals(file.FileName, fileName, StringComparison.OrdinalIgnoreCase));
            // 选择调试器的系统窗口会阻塞调用线程，放到后台避免界面卡住。
            attached = await Task.Run(attach).ConfigureAwait(false);
            if (attached) open(paths[Math.Max(0, index)]);
            return attached;
        }
        finally
        {
            if (!attached && !wasEnabled) Disable();
        }
    }

    /// <summary>
    /// 把当前进程交给调试器：已附加时直接返回，否则由系统弹出调试器选择窗口，选择窗口关闭前阻塞当前线程。
    /// </summary>
    /// <returns>调试器是否已附加；用户取消时返回 <see langword="false"/>。</returns>
    public static bool AttachDebugger()
    {
        if (!Debugger.IsAttached) Debugger.Launch();
        return Debugger.IsAttached;
    }

    /// <summary>立即写出单文件脚本的调试源码，便于在第一次执行前打开文件下断点。</summary>
    /// <param name="scriptId">执行该脚本时使用的稳定标识。</param>
    /// <param name="source">执行时使用的完整源码。</param>
    /// <returns>源码文件的绝对路径。</returns>
    /// <exception cref="InvalidOperationException">脚本调试没有打开。</exception>
    public static string WriteSource(string scriptId, string source) => WriteSources(
        scriptId,
        new[] { new RoslynScriptSourceFile("Program.cs", source ?? string.Empty) })[0];

    /// <summary>立即写出多文件脚本项目的调试源码。</summary>
    /// <param name="scriptId">执行该脚本时使用的稳定标识。</param>
    /// <param name="project">执行时使用的脚本项目。</param>
    /// <returns>按文件名排序的源码文件绝对路径。</returns>
    /// <exception cref="InvalidOperationException">脚本调试没有打开。</exception>
    public static IReadOnlyList<string> WriteSource(string scriptId, RoslynScriptProject project)
    {
        if (project is null) throw new ArgumentNullException(nameof(project));
        return WriteSources(scriptId, project.GetValidatedFiles());
    }

    private static void OpenFile(string path)
    {
        using var opened = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private static IReadOnlyList<string> WriteSources(string scriptId, IReadOnlyList<RoslynScriptSourceFile> files)
    {
        if (string.IsNullOrWhiteSpace(scriptId)) throw new ArgumentException("脚本标识不能为空。", nameof(scriptId));
        var session = Session ?? throw new InvalidOperationException("脚本调试没有打开。");
        return session.WriteSources(scriptId, files);
    }
}
