using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class UpdateCheckTests
{
    [Fact]
    public async Task AVisitorWhoLeaves_DoesNotHideTheNewVersionFromTheOthers()
    {
        var github = new SlowGitHub();
        var service = new UpdateCheckService(github, new FakeSettingsProvider(new Settings { UpdateCheck = true }));
        using var firstVisitor = new CancellationTokenSource();

        var first = service.GetAsync(firstVisitor.Token);
        firstVisitor.Cancel();
        github.Answer.SetResult(FakeTesla.Json("""{"tag_name":"v99.0.0","html_url":"https://example.com"}"""));
        await Record.ExceptionAsync(() => first);
        var second = await service.GetAsync(CancellationToken.None);

        Assert.Equal((true, "v99.0.0"), (second.UpdateAvailable, second.Latest));
        Assert.Equal(1, github.Requests);
    }

    private sealed class SlowGitHub : HttpMessageHandler, IHttpClientFactory
    {
        public TaskCompletionSource<HttpResponseMessage> Answer { get; } = new();
        public int Requests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Answer.Task.WaitAsync(cancellationToken);
        }
    }
}
