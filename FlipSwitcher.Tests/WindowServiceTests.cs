using System;
using System.Collections.ObjectModel;
using System.Windows.Interop;
using FlipSwitcher.Core;
using FlipSwitcher.Models;
using FlipSwitcher.Services;
using FlipSwitcher.ViewModels;

internal static partial class Program
{
    private static void CentersAtTargetDpi()
    {
        var area = new NativeMethods.RECT { Right = 1920, Bottom = 1040 };
        Assert(WindowPlacement.Center(area, 640, 520, 96, 96) == (640, 260), "Incorrect 100% position");
        Assert(WindowPlacement.Center(area, 640, 520, 120, 120) == (560, 195), "Incorrect 125% position");
        Assert(WindowPlacement.Center(area, 720, 400, 144, 144) == (420, 220), "Ignored custom dimensions");
        Assert(WindowPlacement.Center(area, 501, 401, 144, 192) == (584, 119), "Incorrect DPI rounding");
    }

    private static void CentersWithinWorkArea()
    {
        var left = new NativeMethods.RECT { Left = -2520, Top = -360, Right = 0, Bottom = 1080 };
        Assert(WindowPlacement.Center(left, 640, 520, 144, 144) == (-1740, -30), "Left monitor offset lost");
        var above = new NativeMethods.RECT { Left = 100, Top = -1040, Right = 2020, Bottom = 0 };
        Assert(WindowPlacement.Center(above, 640, 520, 96, 96) == (740, -780), "Top taskbar offset lost");
    }
}
