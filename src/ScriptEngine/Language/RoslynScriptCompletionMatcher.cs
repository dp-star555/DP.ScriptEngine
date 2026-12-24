namespace ScriptEngine.Language;

/// <summary>核心与桌面适配器共享的确定性补全匹配排序。</summary>
internal static class RoslynScriptCompletionMatcher
{
    /// <summary>候选项的排序值，越小越靠前：先看匹配程度，再按优先级加减，例如局部变量优先、要加 using 的类型靠后。</summary>
    public static int GetRank(RoslynScriptCompletionItem item, string pattern)
    {
        var score = GetScore(item.FilterText ?? item.DisplayText, pattern);
        // CompletionService 的“预选”优先级是个极大值，限制范围后不会压过更匹配的名字。
        return score is 0 or int.MaxValue ? score : score - Math.Max(-40, Math.Min(8, item.MatchPriority));
    }

    public static int GetScore(string candidate, string pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return 100;
        if (candidate.Equals(pattern, StringComparison.OrdinalIgnoreCase)) return 0;
        if (candidate.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
            return 10 + candidate.Length - pattern.Length;
        var contains = candidate.IndexOf(pattern, StringComparison.OrdinalIgnoreCase);
        if (contains >= 0) return 100 + contains;

        var patternIndex = 0;
        var gaps = 0;
        for (var index = 0; index < candidate.Length && patternIndex < pattern.Length; index++)
        {
            if (char.ToUpperInvariant(candidate[index]) == char.ToUpperInvariant(pattern[patternIndex])) patternIndex++;
            else if (patternIndex > 0) gaps++;
        }
        return patternIndex == pattern.Length ? 300 + gaps : int.MaxValue;
    }
}
