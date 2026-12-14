using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Threading;
using FlipSwitcher.Core;
using FlipSwitcher.Models;

namespace FlipSwitcher.Services;

/// <summary>Tracks posted requests on the dispatcher until closure, cancellation or session end.</summary>
internal sealed class WindowCloseTracker : IDisposable
{
    internal static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
    private readonly Dictionary<AppWindow, (IntPtr Target, long Started)> _pending = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly TimeProvider _clock;
    private readonly Action<AppWindow> _onClosed;

    internal WindowCloseTracker(TimeProvider clock, Action<AppWindow> onClosed)
    {
        _clock = clock;
        _onClosed = onClosed;
        _timer.Tick += OnTick;
    }

    internal bool IsChecking => _timer.IsEnabled;
    internal bool IsClosing(AppWindow window) => _pending.ContainsKey(window);

    internal CloseResult Request(AppWindow window)
    {
        if (IsClosing(window)) return CloseResult.AlreadyPending;
        if (window.IsElevated && !AdminService.IsRunningAsAdmin())
            return CloseResult.RequiresAdministrator;

        var result = WindowActionService.RequestClose(window, out var target);
        if (result is CloseResult.Posted or CloseResult.PopupPosted)
        {
            _pending.Add(window, (target, _clock.GetTimestamp()));
            _timer.Start();
        }
        return result;
    }

    private void OnTick(object? sender, EventArgs e) => Check();

    internal void Check()
    {
        foreach (var (window, request) in _pending.ToArray())
        {
            // A hidden tray window leaves the list. A minimized window remains visible to Win32.
            bool visible = window.IsStillOpen && NativeMethods.IsWindowVisible(window.Handle);
            if (visible && NativeMethods.IsWindowVisible(request.Target))
            {
                if (_clock.GetElapsedTime(request.Started) < CloseTimeout) continue;
                DiagnosticLog.Current?.Record(DiagnosticEvent.CloseTimedOut);
            }

            _pending.Remove(window);
            // A cancelled request or a dismissed modal must leave its visible owner in place.
            if (!visible) _onClosed(window);
        }
        if (_pending.Count == 0) _timer.Stop();
    }

    internal void Reset()
    {
        _timer.Stop();
        _pending.Clear();
    }

    public void Dispose()
    {
        Reset();
        _timer.Tick -= OnTick;
    }
}
