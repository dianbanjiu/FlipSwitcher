using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using FlipSwitcher.Models;
using FlipSwitcher.Services;
using FlipSwitcher.ViewModels;

internal static partial class Program
{
    // Measure ViewModel work without ListBox layout or painting. Pump only the outer task.
    private static async Task BenchmarkRefreshAsync()
    {
        foreach (int size in new[] { 10, 50, 100 })
        {
            var rows = new List<AppWindow>();
            for (int i = 1; i <= size; i++) rows.Add(Window(i));
            using var vm = new MainViewModel(() => new List<AppWindow>(rows));
            for (int i = 0; i < 10; i++) await vm.RefreshWindowsAsync();
            int events = 0;
            vm.FilteredWindows.CollectionChanged += (_, _) => events++;
            var samples = new double[100];
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < samples.Length; i++)
            {
                long start = Stopwatch.GetTimestamp();
                await vm.RefreshWindowsAsync();
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Array.Sort(samples);
            Console.WriteLine($"{size} rows: {events / 100.0} events, {bytes / 100} UI bytes/refresh, " +
                $"P50 {samples[49]:F1} us, P95 {samples[94]:F1} us");
        }

        var service = new WindowService();
        var windows = await Task.Run(service.GetWindows);
        var times = new double[30];
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            windows = await Task.Run(service.GetWindows);
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(times);
        Console.WriteLine($"Desktop ({windows.Count} windows): P50 {times[14]:F2} ms, P95 {times[28]:F2} ms");
    }
}
