// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using StreamEdge.AvaloniaApp.ViewModels;
using StreamEdge.Ui;
using Xunit;

namespace StreamEdge.UiTests;

public class ChannelPanelLoadTests(HeadlessAvalonia ui) : UiTest(ui)
{
    private sealed class FailsOnce : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(++Calls == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"data":{"user":{"panels":[{"__typename":"DefaultPanel","title":"Rules","description":"Be nice."}]}}}"""),
                });
    }

    [Fact]
    public void PanelsThatDidntArriveAreAskedForAgain() => Ui(() =>
    {
        var main = new MainViewModel(new AppSettings(), new StartupOptions { Demo = true }, InlineDispatcher.Instance);
        var tab = main.Tabs[0];
        var twitch = new FailsOnce();
        var panel = new ChannelPanelViewModel(new HttpClient(twitch), demo: false);

        // Each answer is there at once, so these finish where they stand.
        panel.LoadAsync(tab).GetAwaiter().GetResult();
        Assert.Empty(panel.Cards);
        Assert.StartsWith("Couldn't load", panel.Status);

        panel.LoadAsync(tab).GetAwaiter().GetResult();
        Assert.Equal("Rules", Assert.Single(panel.Cards).Title);
        Assert.False(panel.HasStatus);

        // Had once, they're kept.
        panel.LoadAsync(tab).GetAwaiter().GetResult();
        Assert.Equal(2, twitch.Calls);
    });
}
