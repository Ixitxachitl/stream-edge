// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Threading;
using Avalonia.VisualTree;
using StreamEdge.Auth;
using StreamEdge.AvaloniaApp.ViewModels;
using StreamEdge.AvaloniaApp.Views;
using StreamEdge.Chat;
using StreamEdge.Ui;
using Xunit;

namespace StreamEdge.UiTests;

/// <summary>Chat translation, against a pretend LibreTranslate server.</summary>
public class TranslationTests(HeadlessAvalonia ui) : UiTest(ui)
{
    /// <summary>Takes "hola…" for Spanish and all else for English, and
    /// translates by putting the target language in front.</summary>
    private sealed class Server : HttpMessageHandler
    {
        public readonly List<(string Path, JsonNode? Body)> Asked = [];
        public bool Down;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is { } c ? JsonNode.Parse(await c.ReadAsStringAsync(ct)) : null;
            var path = request.RequestUri!.AbsolutePath;
            lock (Asked) Asked.Add((path, body));
            if (Down) throw new HttpRequestException("refused");
            var q = (string?)body?["q"] ?? "";
            var language = q.StartsWith("hola") ? "es" : "en";
            JsonNode answer = path switch
            {
                "/languages" => JsonNode.Parse("""[{"code":"en","name":"English"},{"code":"es","name":"Spanish"}]""")!,
                "/detect" => new JsonArray(new JsonObject { ["language"] = language, ["confidence"] = 90 }),
                _ => new JsonObject
                {
                    ["translatedText"] = $"{body!["target"]}:{q}",
                    ["detectedLanguage"] = new JsonObject { ["language"] = language, ["confidence"] = q.Contains("gg") ? 10 : 90 },
                },
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    private static AppSettings On(bool outgoing = false) =>
        new() { TranslateChat = true, TranslateOnThisPc = false, TranslateOutgoing = outgoing, TranslateMine = "en", ShowPronouns = false };

    private static (ChatServices Services, ChatViewModel Chat, Server Server) Open(AppSettings settings)
    {
        var server = new Server();
        var services = new ChatServices(new HttpClient(server), settings, InlineDispatcher.Instance, () => "me");
        return (services, new ChatViewModel(settings, services) { Channel = "chan" }, server);
    }

    /// <summary>A pretend installed-on-demand translator, that answers at
    /// the pretend server.</summary>
    private sealed class Local : ILocalTranslator
    {
        public readonly List<string> Did = [];
        public TaskCompletionSource? Gate;
        public bool IsSupported => true;
        public bool IsInstalled { get; set; }
        public bool IsRunning { get; set; }

        public async Task InstallAsync(Action<string> progress, CancellationToken ct)
        {
            progress("Downloading…");
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            IsInstalled = true;
            lock (Did) Did.Add("install");
        }

        public Task<Uri> StartAsync(IReadOnlyList<string> languages, Action<string> progress, CancellationToken ct)
        {
            IsRunning = true;
            lock (Did) Did.Add("start " + string.Join(',', languages));
            return Task.FromResult(new Uri("http://127.0.0.1:1234/"));
        }

        public void Stop()
        {
            IsRunning = false;
            lock (Did) Did.Add("stop");
        }

        public void Uninstall() => IsInstalled = IsRunning = false;
        public void Dispose() => Stop();
    }

    private static (TranslationViewModel T, ChatViewModel Chat, Local Local, Server Server) OpenLocal(bool installed)
    {
        var settings = On();
        settings.TranslateOnThisPc = true;
        var (server, local) = (new Server(), new Local { IsInstalled = installed });
        var services = new ChatServices(new HttpClient(server), settings, InlineDispatcher.Instance, () => "me", local);
        return (services.Translation, new ChatViewModel(settings, services) { Channel = "chan" }, local, server);
    }

    [Fact]
    public void TheTranslatorIsDownloadedOnlyWhenAskedAndThenRuns() => Ui(() =>
    {
        var (t, chat, local, server) = OpenLocal(installed: false);
        Assert.True(t.OffersInstall);
        chat.Add(From("bob", "hola antes"));
        Thread.Sleep(50);
        Assert.Empty(local.Did);
        Assert.Empty(server.Asked);

        t.InstallCommand.Execute(null);
        WaitFor(() => t.Status.StartsWith("Ready"));
        Assert.False(t.OffersInstall);
        Assert.True(t.OffersUninstall);
        Assert.Equal(["install", "start en,es"], local.Did);
        chat.Add(From("bob", "hola amigos"));
        WaitFor(() => chat.Lines[1].Translation is not null);

        t.IsEnabled = false;
        WaitFor(() => !local.IsRunning);
        t.IsEnabled = true;
        WaitFor(() => t.Status.StartsWith("Ready"));
        t.UninstallCommand.Execute(null);
        WaitFor(() => t.OffersInstall);
        Assert.False(local.IsRunning);
    });

    [Fact]
    public void ADownloadCanBeCancelled() => Ui(() =>
    {
        var (t, _, local, _) = OpenLocal(installed: false);
        local.Gate = new TaskCompletionSource();
        t.InstallCommand.Execute(null);
        WaitFor(() => t.Status == "Downloading…");
        Assert.True(t.IsInstalling);
        t.CancelInstallCommand.Execute(null);
        WaitFor(() => t.OffersInstall);
        Assert.Equal("", t.Status);
        Assert.False(local.IsInstalled);
    });

    [Fact]
    public void AddingOrRemovingALanguageRestartsItWithThose() => Ui(() =>
    {
        var (t, _, local, _) = OpenLocal(installed: true);
        WaitFor(() => t.Status.StartsWith("Ready"));
        t.LanguageToAdd = LocalTranslator.Languages.First(l => l.Code == "fr");
        WaitFor(() => { lock (local.Did) return local.Did.Contains("start en,es,fr"); });
        Assert.Equal(["French", "Spanish"], t.LocalLanguages.Select(l => l.Name));
        // Picking a language to write in downloads it too.
        t.To = LocalTranslator.Languages.First(l => l.Code == "de");
        WaitFor(() => { lock (local.Did) return local.Did.Contains("start en,es,fr,de"); });
        t.RemoveLanguageCommand.Execute("de");
        Assert.Equal("auto", t.To!.Code);
    });

    [Fact]
    public void ATranslatorThatDiedIsStartedAgain() => Ui(() =>
    {
        var (t, chat, local, server) = OpenLocal(installed: true);
        WaitFor(() => t.Status.StartsWith("Ready"));
        server.Down = true;
        local.IsRunning = false;
        chat.Add(From("bob", "hola amigos"));
        WaitFor(() => { lock (local.Did) return local.Did.Count(d => d.StartsWith("start")) == 2; });
        t.Dispose();
        Assert.False(local.IsRunning);
    });

    [Theory]
    [InlineData("es-MX", "es")]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("pt-PT", "pt")]
    [InlineData("zh-TW", "zh-Hant")]
    [InlineData("nn-NO", "nb")]
    [InlineData("cy-GB", "en")]
    public void TheSystemsLanguageIsFound(string culture, string code) =>
        Assert.Equal(code, TranslationViewModel.LanguageOf(System.Globalization.CultureInfo.GetCultureInfo(culture)));

    private static ChatMessage From(string login, string text) =>
        new(DateTimeOffset.Now, ChatMessageKind.Message, "chan", login, login, null, [], text);

    private static void WaitFor(Func<bool> done) =>
        Assert.True(SpinWait.SpinUntil(done, TimeSpan.FromSeconds(5)), "Timed out");

    private static string Outgoing(ChatServices services, ChatViewModel chat, string text, ChatEntry? reply = null) =>
        Task.Run(() => services.Translation.TranslateOutgoingAsync(text, services.Tokenize(From("me", text), null, own: true),
            chat.LanguageSample(reply))).GetAwaiter().GetResult();

    [Fact]
    public void ForeignLinesGetATranslationUnderneath() => Ui(() =>
    {
        var (services, chat, _) = Open(On());
        WaitFor(() => services.Translation.Status.StartsWith("Connected"));
        chat.Add(From("bob", "hello there"));
        chat.Add(From("bob", "hola gg"));       // too unsure of the language
        chat.Add(From("me", "hola yo"));        // the user's own, from elsewhere
        chat.Add(From("bob", "hola amigos"));
        WaitFor(() => chat.Lines[3].Translation is not null);
        Assert.Equal(new LineTranslation("Spanish", "en:hola amigos"), chat.Lines[3].Translation);
        Assert.All(chat.Lines.Take(3), l => Assert.Null(l.Translation));
    });

    [Fact]
    public void OffNothingIsSentAnywhere() => Ui(() =>
    {
        var (_, chat, server) = Open(new AppSettings { ShowPronouns = false });
        chat.Add(From("bob", "hola amigos"));
        Thread.Sleep(100);
        Assert.Empty(server.Asked);
    });

    [Fact]
    public void AServerThatsDownIsReportedOnceAndLeftAlone() => Ui(() =>
    {
        var (services, chat, server) = Open(On());
        WaitFor(() => services.Translation.Status.StartsWith("Connected"));
        var problems = new List<string>();
        services.Translation.Problem += problems.Add;
        server.Down = true;
        chat.Add(From("bob", "hola uno"));
        WaitFor(() => problems.Count > 0);
        var asked = server.Asked.Count;
        chat.Add(From("bob", "hola dos"));
        Thread.Sleep(100);
        Assert.Equal(asked, server.Asked.Count);
        Assert.Equal(["can't reach localhost:5000"], problems);
        Assert.StartsWith("Not translating", services.Translation.Status);

        // Connect tries again at once.
        server.Down = false;
        services.Translation.ConnectCommand.Execute(null);
        WaitFor(() => services.Translation.Status.StartsWith("Connected"));
        chat.Add(From("bob", "hola tres"));
        WaitFor(() => chat.Lines[^1].Translation is not null);
    });

    [Fact]
    public void OwnMessagesFollowTheChatsLanguage() => Ui(() =>
    {
        var (services, chat, _) = Open(On(outgoing: true));
        // Nothing to tell the language from: as written.
        Assert.Equal("good morning", Outgoing(services, chat, "good morning"));

        chat.Add(From("bob", "hola amigos"));
        Assert.Equal("@bob es:good morning https://x.y/z", Outgoing(services, chat, "@bob good morning https://x.y/z"));
        Assert.Equal("!play something", Outgoing(services, chat, "!play something"));

        // Answering an English line: in English.
        chat.Add(From("amy", "hello all"));
        Assert.Equal("good morning", Outgoing(services, chat, "good morning", chat.Lines[^1]));
    });

    [Fact]
    public void OwnMessagesGoToThePickedLanguageOrNotAtAll() => Ui(() =>
    {
        var settings = On(outgoing: true);
        settings.TranslateTo = "es";
        var (services, chat, server) = Open(settings);
        Assert.Equal("es:good morning", Outgoing(services, chat, "good morning"));
        Assert.Throws<TranslationException>(() => Outgoing(services, chat, new string('a', 499)));
        server.Down = true;
        Assert.Throws<TranslationException>(() => Outgoing(services, chat, "good night"));
    });

    [Fact]
    public void AKeyIsntHandedToAnotherServer() => Ui(() =>
    {
        var (services, chat, server) = Open(On());
        var t = services.Translation;
        t.KeyDraft = "secret";
        t.ConnectCommand.Execute(null);
        Assert.True(t.HasKey);
        Assert.Equal("secret", SecretStore.Get(SecretStore.TranslateApiKey));
        t.ServerDraft = "elsewhere:5000";
        t.ConnectCommand.Execute(null);
        Assert.False(t.HasKey);
        Assert.Null(SecretStore.Get(SecretStore.TranslateApiKey));
        chat.Add(From("bob", "hola amigos"));
        WaitFor(() => chat.Lines[0].Translation is not null);
        Assert.Null(server.Asked.Last(a => a.Path == "/translate").Body!["api_key"]);
    });

    [Fact]
    public void TheTranslationIsDrawnAndGoesWhenTurnedOff() => Ui(() =>
    {
        var (services, chat, _) = Open(On());
        services.Translation.IncomingStopped += chat.ClearTranslations;
        chat.AddOwn(From("me", "hola"), written: "hello");
        chat.Add(From("bob", "hola amigos"));
        WaitFor(() => chat.Lines[1].Translation is not null);
        var line = new ChatLine { Entry = chat.Lines[1] };
        var window = new Window { Content = line, Width = 400, Height = 200 };
        window.Show();
        string[] Drawn() => [.. line.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Select(b => string.Concat(b.Inlines!.OfType<Run>().Select(r => r.Text)))];
        Assert.Contains(Drawn(), t => t.EndsWith(": en:hola amigos"));
        services.Translation.Incoming = false;
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(Drawn(), t => t.EndsWith(": en:hola amigos"));
        // What the user wrote isn't a translation of someone's.
        Assert.Equal(new LineTranslation("You wrote", "hello"), chat.Lines[0].Translation);
        window.Close();
    });

    [Fact]
    public void SettingsKeepThePickWhenTheLanguagesArrive() => Ui(() =>
    {
        var settings = On(outgoing: true);
        settings.TranslateTo = "es";
        settings.TranslateServer = "http://127.0.0.1:1";
        var vm = new MainViewModel(settings, new StartupOptions { Demo = true }, InlineDispatcher.Instance);
        var (services, _, _) = Open(settings);
        settings.TranslateServer = "http://localhost:5000";
        var card = new SettingsView { DataContext = vm };
        var window = new Window { Content = card, Width = 420, Height = 2400 };
        window.Show();
        Assert.True(card.FindControl<StackPanel>("TranslateOptions")!.IsVisible);

        // The same card over a server whose list arrives while it's open.
        var options = card.FindControl<StackPanel>("TranslateOptions")!;
        options.DataContext = services.Translation;
        services.Translation.ConnectCommand.Execute(null);
        WaitFor(() => services.Translation.Status.StartsWith("Connected"));
        Dispatcher.UIThread.RunJobs();
        var to = card.FindControl<ComboBox>("ToLanguage")!;
        Assert.Equal("Spanish", (to.SelectedItem as TranslationLanguage)?.Name);
        Assert.Equal(3, to.ItemCount);
        Assert.Equal("English", (card.FindControl<ComboBox>("MyLanguage")!.SelectedItem as TranslationLanguage)?.Name);
        to.SelectedIndex = 0;
        Assert.Equal("auto", settings.TranslateTo);

        services.Translation.IsEnabled = false;
        window.Close();
    });
}
