using System;
using System.Collections.Generic;
using FlipSwitcher.Models;

namespace FlipSwitcher.Services;

internal static class WindowFilter
{
    internal static IReadOnlyList<AppWindow> Apply(IReadOnlyList<AppWindow> windows, string text,
        string? processName, bool enablePinyin)
    {
        bool search = !string.IsNullOrWhiteSpace(text);
        if (!search && processName == null) return windows;

        var matches = new List<AppWindow>(windows.Count);
        var pinyinQuery = search && enablePinyin ? text.ToLowerInvariant() : null;
        foreach (var window in windows)
        {
            if (processName != null && window.ProcessName != processName) continue;
            if (!search || Matches(window, text, pinyinQuery)) matches.Add(window);
        }
        return matches;
    }

    internal static bool Matches(AppWindow window, string text, bool enablePinyin) =>
        string.IsNullOrWhiteSpace(text) || Matches(window, text, enablePinyin ? text.ToLowerInvariant() : null);

    private static bool Matches(AppWindow window, string text, string? pinyinQuery)
    {
        if (window.Title.Contains(text, StringComparison.OrdinalIgnoreCase) ||
            window.ProcessName.Contains(text, StringComparison.OrdinalIgnoreCase))
            return true;

        if (pinyinQuery == null) return false;
        var pinyin = PinyinService.Instance;
        return pinyin.GetPinyinInitials(window.Title).Contains(pinyinQuery, StringComparison.Ordinal) ||
            pinyin.GetFullPinyin(window.Title).Contains(pinyinQuery, StringComparison.Ordinal) ||
            pinyin.GetPinyinInitials(window.ProcessName).Contains(pinyinQuery, StringComparison.Ordinal) ||
            pinyin.GetFullPinyin(window.ProcessName).Contains(pinyinQuery, StringComparison.Ordinal);
    }
}
