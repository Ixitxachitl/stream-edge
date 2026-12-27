// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using StreamEdge.Chat;
using StreamEdge.Chat.Emotes;
using Xunit;

namespace StreamEdge.Tests;

public class ChatTranslatorTests
{
    private static readonly Uri Server = new("http://localhost:5000/");

    private static ChatTranslator Answering(HttpStatusCode code, string json, Action<HttpRequestMessage>? see = null) =>
        new(new HttpClient(new FakeHttp(request =>
        {
            see?.Invoke(request);
            return new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        })));

    [Theory]
    [InlineData("localhost:5000", "http://localhost:5000/")]
    [InlineData(" https://translate.example/ ", "https://translate.example/")]
    [InlineData("https://example.com/lt", "https://example.com/lt/")]
    [InlineData("", null)]
    [InlineData("ftp://example.com", null)]
    [InlineData("not a server", null)]
    public void ReadsTheServerAddress(string typed, string? expected) =>
        Assert.Equal(expected, ChatTranslator.ParseServer(typed)?.AbsoluteUri);

    [Fact]
    public async Task DetectsAndTranslates()
    {
        JsonNode? body = null;
        var translator = Answering(HttpStatusCode.OK,
            """{"detectedLanguage":{"confidence":90.0,"language":"fr"},"translatedText":"Hello!"}""",
            r => body = JsonNode.Parse(r.Content!.ReadAsStringAsync().Result));
        Assert.Equal(new TranslatedText("Hello!", "fr", 90), await translator.TranslateAsync(Server, "k", "Bonjour !", "auto", "en", default));
        Assert.Equal("Bonjour !", (string?)body!["q"]);
        Assert.Equal("auto", (string?)body["source"]);
        Assert.Equal("en", (string?)body["target"]);
        Assert.Equal("k", (string?)body["api_key"]);
    }

    [Fact]
    public async Task ListsLanguagesByName()
    {
        var translator = Answering(HttpStatusCode.OK, """[{"code":"es","name":"Spanish","targets":["en"]},{"code":"en","name":"English","targets":["es"]}]""");
        Assert.Equal(["en", "es"], (await translator.LanguagesAsync(Server, default)).Select(l => l.Code));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"xx is not supported"}""", "xx is not supported", false)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"Visit https://x to get an API key"}""", "Visit https://x to get an API key", true)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":"Invalid API key"}""", "Invalid API key", true)]
    [InlineData(HttpStatusCode.TooManyRequests, "slow down", "the server answered 429", true)]
    [InlineData(HttpStatusCode.OK, "<html>", "that address doesn't answer like a LibreTranslate server", true)]
    public async Task SaysWhyNot(HttpStatusCode code, string answer, string why, bool serverDown)
    {
        var ex = await Assert.ThrowsAsync<TranslationException>(
            () => Answering(code, answer).TranslateAsync(Server, null, "hola", "auto", "en", default));
        Assert.Equal(why, ex.Message);
        Assert.Equal(serverDown, ex.ServerDown);
    }

    private static IReadOnlyList<ChatToken> Tokens(string text) => ChatTokenizer.Tokenize(
        new ChatMessage(DateTimeOffset.UnixEpoch, ChatMessageKind.Message, "chan", "bob", "Bob", null, [], text),
        code => code switch
        {
            "Kappa" => new Emote(code, new Uri("https://x/k"), EmoteProvider.Bttv),
            "Rain" => new Emote(code, new Uri("https://x/r"), EmoteProvider.SevenTv) { ZeroWidth = true },
            _ => null,
        }, null);

    [Fact]
    public void CutsAroundEmotesLinksAndNames()
    {
        const string line = "@bob good morning Kappa Rain see https://x.y/z ok 123";
        var pieces = ChatTranslator.Pieces(Tokens(line));
        Assert.Equal(line, string.Concat(pieces.Select(p => p.Text)));
        Assert.Equal(["good morning", "see", "ok 123"], pieces.Where(p => p.Translate).Select(p => p.Text));
    }

    [Theory]
    [InlineData("hola Kappa @bob amigos", "hola amigos")]
    [InlineData("Kappa Kappa", "")]
    [InlineData("123 !!!", "")]
    [InlineData("!play algo", "")]
    public void FindsTheWords(string line, string words) => Assert.Equal(words, ChatTranslator.WordsOf(Tokens(line)));
}
