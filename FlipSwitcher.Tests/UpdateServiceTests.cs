using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FlipSwitcher.Services;

internal static partial class Program
{
    private sealed class UpdateHttpHandler : HttpMessageHandler
    {
        private readonly Func<Task<HttpResponseMessage>> _respond;
        internal int Requests { get; private set; }

        internal UpdateHttpHandler(Func<Task<HttpResponseMessage>> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return _respond();
        }
    }

    private static HttpResponseMessage ReleaseResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static UpdateCheckResult CheckUpdate(UpdateService service)
    {
        var task = service.CheckForUpdatesAsync();
        PumpTask(task);
        return task.GetAwaiter().GetResult();
    }

    private static void ReturnsAvailableUpdate()
    {
        const string json = """
            {"tag_name":"v2.0.0","body":"Release notes","assets":[
                {"browser_download_url":"https://github.com/example/FlipSwitcher-2.0.0-windows-x64-Setup.exe"}]}
            """;
        using var service = new UpdateService(new HttpClient(new UpdateHttpHandler(
            () => Task.FromResult(ReleaseResponse(json)))), new Version(1, 0, 0));
        var result = CheckUpdate(service);
        Assert(result.Status == UpdateCheckStatus.UpdateAvailable, "New version was not reported");
        Assert(result.Update?.Version == "v2.0.0" && result.Update.ReleaseNotes == "Release notes",
            "Update details were lost");
        Assert(result.Update!.DownloadUrl.EndsWith("FlipSwitcher-2.0.0-windows-x64-Setup.exe"),
            "Installer URL was lost");
    }

    private static void ReturnsUpToDate()
    {
        foreach (string tag in new[] { "v1.0.0", "v0.9.0" })
        {
            using var service = new UpdateService(new HttpClient(new UpdateHttpHandler(
                () => Task.FromResult(ReleaseResponse($$"""{"tag_name":"{{tag}}"}""")))), new Version(1, 0, 0));
            var result = CheckUpdate(service);
            Assert(result.Status == UpdateCheckStatus.UpToDate && result.Update == null,
                "Current or older release was not reported as up-to-date");
        }
    }

    private static void RejectsInvalidRelease()
    {
        foreach (string json in new[] { "not json", "{}", "null", "[]",
            "{\"tag_name\":null}", "{\"tag_name\":42}", "{\"tag_name\":\"invalid\"}" })
        {
            using var service = new UpdateService(new HttpClient(new UpdateHttpHandler(
                () => Task.FromResult(ReleaseResponse(json)))), new Version(1, 0, 0));
            var result = CheckUpdate(service);
            Assert(result.Status == UpdateCheckStatus.Failed && result.Update == null,
                "Invalid metadata was reported as up-to-date");
        }
    }

    private static void ReportsUpdateFailures()
    {
        foreach (var respond in new Func<Task<HttpResponseMessage>>[]
        {
            () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
            () => Task.FromException<HttpResponseMessage>(new HttpRequestException("Offline")),
            () => Task.FromException<HttpResponseMessage>(new TaskCanceledException("Timeout"))
        })
        {
            using var service = new UpdateService(new HttpClient(new UpdateHttpHandler(respond)));
            Assert(CheckUpdate(service).Status == UpdateCheckStatus.Failed, "Request failure was misclassified");
        }
    }

    private static void RetriesUpdateCheck()
    {
        int requests = 0;
        using var service = new UpdateService(new HttpClient(new UpdateHttpHandler(() =>
            ++requests == 1
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("Offline"))
                : Task.FromResult(ReleaseResponse("{\"tag_name\":\"v1.0.0\"}")))), new Version(1, 0, 0));
        Assert(CheckUpdate(service).Status == UpdateCheckStatus.Failed, "Expected first request to fail");
        Assert(CheckUpdate(service).Status == UpdateCheckStatus.UpToDate, "Failure retained the check lock");
    }

    private static void ReportsConcurrentUpdateCheck()
    {
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new UpdateHttpHandler(() => response.Task);
        using var service = new UpdateService(new HttpClient(handler), new Version(1, 0, 0));
        var first = service.CheckForUpdatesAsync();
        try
        {
            var second = CheckUpdate(service);
            Assert(second.Status == UpdateCheckStatus.AlreadyChecking && second.Update == null,
                "Concurrent request was reported as up-to-date");
            Assert(handler.Requests == 1, "Concurrent check sent another HTTP request");
        }
        finally
        {
            response.SetResult(ReleaseResponse("{\"tag_name\":\"v2.0.0\"}"));
            PumpTask(first);
        }
        Assert(first.Result.Status == UpdateCheckStatus.UpdateAvailable, "Concurrent caller changed original result");
    }
}
