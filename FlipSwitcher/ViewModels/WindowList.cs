using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using FlipSwitcher.Models;

namespace FlipSwitcher.ViewModels;

/// <summary>Updates the bound list without replacing unchanged rows or resetting selection.</summary>
internal static class WindowList
{
    internal static void Update(ObservableCollection<AppWindow> rows, IReadOnlyList<AppWindow> newList)
    {
        int oldCount = rows.Count;
        int newCount = newList.Count;

        if (newCount == 0)
        {
            if (oldCount > 0) rows.Clear();
            return;
        }

        // Trim excess.
        while (rows.Count > newCount)
            rows.RemoveAt(rows.Count - 1);

        // Replace mismatches in place.
        int common = Math.Min(rows.Count, newCount);
        for (int i = 0; i < common; i++)
        {
            if (!ReferenceEquals(rows[i], newList[i]))
                rows[i] = newList[i];
        }

        // Append new tail.
        for (int i = rows.Count; i < newCount; i++)
            rows.Add(newList[i]);
    }

    internal static AppWindow? Select(IList<AppWindow> rows, AppWindow? preferred, bool selectSecond)
    {
        if (rows.Count == 0) return null;
        if (preferred != null && rows.Contains(preferred)) return preferred;
        return rows[selectSecond && rows.Count > 1 ? 1 : 0];
    }

    internal static AppWindow? Move(IList<AppWindow> rows, AppWindow? selected, int offset)
    {
        if (rows.Count == 0) return null;
        int index = selected == null ? -1 : rows.IndexOf(selected);
        if (index < 0 && offset < 0) index = 0;
        long next = ((long)index + offset) % rows.Count;
        return rows[(int)(next < 0 ? next + rows.Count : next)];
    }
}
