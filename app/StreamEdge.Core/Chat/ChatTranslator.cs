// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StreamEdge.Chat.Emotes;

namespace StreamEdge.Chat;

/// <summary>A language the server knows, in its own codes.</summary>
public sealed record TranslationLanguage(string Code, string Name);

/// <summary>A translated text and the language it was in, with how sure the
/// server is of that (0–100; 100 when the language was given).</summary>
public sealed record TranslatedText(string Text, string From, double Confidence);

/// <summary>A translation that didn't happen, with why, to show the user.</summary>
/// <param name="serverDown">The server is unreachable or refuses everything
/// (no key, too many requests), rather than just this text.</param>
public sealed class TranslationException(string message, bool serverDown) : Exception(message)
{
    public bool ServerDown { get; } = serverDown;
}

/// <summary>Client for a LibreTranslate server: usually the user's own, which
/// needs no key, or a hosted one that does.</summary>
public sealed class ChatTranslator(HttpClient http)
{
    /// <summary>"Work the language out yourself", as the API spells it.</summary>
    public const string Auto = "auto";

    /// <summary>Generous: a server loads a language's model the first time
    /// it's used.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>The server address as typed ("localhost:5000" will do), or
    /// null if it isn't one. Always ends in a slash.</summary>
    public static Uri? ParseServer(string? typed)
    {
        typed = typed?.Trim().TrimEnd('/') ?? "";
        if (typed.Length == 0) return null;
        if (!typed.Contains("://", StringComparison.Ordinal)) typed = "http://" + typed;
        return Uri.TryCreate(typed + "/", UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.Host.Length > 0
            ? url : null;
    }

    /// <summary>What the server can translate, A to Z.</summary>
    public async Task<IReadOnlyList<TranslationLanguage>> LanguagesAsync(Uri server, CancellationToken ct)
    {
        var root = await SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(server, "languages")), ct).ConfigureAwait(false);
        var languages = JsonRead.Items(root as JsonArray)
            .Select(l => (Code: l.Str("code"), Name: l.Str("name")))
            .Where(l => l.Code is not null)
            .Select(l => new TranslationLanguage(l.Code!, l.Name ?? l.Code!))
            .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return languages.Count > 0 ? languages : throw NotLibreTranslate();
    }

    /// <param name="from">A language code, or <see cref="Auto"/>.</param>
    /// <exception cref="TranslationException">With why not.</exception>
    public async Task<TranslatedText> TranslateAsync(Uri server, string? key, string text, string from, string to, CancellationToken ct)
    {
        var body = new JsonObject { ["q"] = text, ["source"] = from, ["target"] = to, ["format"] = "text" };
        var root = await PostAsync(server, "translate", key, body, ct).ConfigureAwait(false);
        var translated = root.Str("translatedText") ?? throw NotLibreTranslate();
        return from == Auto && root.Obj("detectedLanguage") is { } detected && detected.Str("language") is { } language
            ? new TranslatedText(translated, language, Confidence(detected))
            : new TranslatedText(translated, from, from == Auto ? 0 : 100);
    }

    /// <summary>The language a text is most likely in, or null if the server
    /// can't say.</summary>
    /// <exception cref="TranslationException">With why not.</exception>
    public async Task<(string Language, double Confidence)?> DetectAsync(Uri server, string? key, string text, CancellationToken ct)
    {
        var root = await PostAsync(server, "detect", key, new JsonObject { ["q"] = text }, ct).ConfigureAwait(false);
        return JsonRead.Items(root as JsonArray).FirstOrDefault() is { } best && best.Str("language") is { } language
            ? (language, Confidence(best))
            : null;
    }

    private static double Confidence(JsonNode node) =>
        node.Get("confidence") is JsonValue v && v.TryGetValue<double>(out var c) ? c : 0;

    private Task<JsonNode?> PostAsync(Uri server, string path, string? key, JsonObject body, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(key)) body["api_key"] = key;
        return SendAsync(new HttpRequestMessage(HttpMethod.Post, new Uri(server, path))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        }, ct);
    }

    private async Task<JsonNode?> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var _ = request;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            using var response = await http.SendAsync(request, limit.Token).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return JsonRead.Parse(json);
            var why = ErrorIn(json) ?? $"the server answered {(int)response.StatusCode}";
            // A missing key is a 400, like a text it can't take.
            var refusesAll = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                                 or HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests
                                 or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                             || why.Contains("API key", StringComparison.OrdinalIgnoreCase);
            throw new TranslationException(why, refusesAll);
        }
        catch (JsonException)
        {
            throw NotLibreTranslate();
        }
        catch (HttpRequestException)
        {
            throw new TranslationException($"can't reach {request.RequestUri!.Authority}", serverDown: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TranslationException($"{request.RequestUri!.Authority} took too long to answer", serverDown: true);
        }
    }

    private static TranslationException NotLibreTranslate() =>
        new("that address doesn't answer like a LibreTranslate server", serverDown: true);

    private static string? ErrorIn(string json)
    {
        try { return JsonRead.Parse(json).Str("error"); }
        catch (JsonException) { return null; }
    }

    // ----- What to translate ------------------------------------------------

    /// <summary>The words of a line, for reading: no emotes, links, GIFs or
    /// names. Empty if there's nothing to translate, bot commands included.</summary>
    public static string WordsOf(IReadOnlyList<ChatToken> tokens)
    {
        var words = string.Join(' ', tokens.Where(t => t.Kind == ChatTokenKind.Text)
            .Select(t => t.Text.Trim()).Where(t => t.Length > 0));
        return words.StartsWith('!') || !HasLetters(words) ? "" : words;
    }

    /// <summary>A line cut into what to translate and what must arrive as
    /// typed (emotes, links, names); joined, it's the line again.</summary>
    public static IReadOnlyList<(string Text, bool Translate)> Pieces(IReadOnlyList<ChatToken> tokens)
    {
        var pieces = new List<(string, bool)>();
        foreach (var token in tokens)
        {
            if (token.Kind != ChatTokenKind.Text)
            {
                // The space before a zero-width emote isn't in the tokens.
                pieces.Add((string.Join(' ', token.Overlays.Select(o => o.Code).Prepend(token.Text)), false));
                continue;
            }
            // The spaces around it stay out: servers trim them.
            var core = token.Text.Trim();
            var start = token.Text.IndexOf(core, StringComparison.Ordinal);
            if (start > 0) pieces.Add((token.Text[..start], false));
            if (core.Length > 0) pieces.Add((core, HasLetters(core)));
            if (start + core.Length < token.Text.Length) pieces.Add((token.Text[(start + core.Length)..], false));
        }
        return pieces;
    }

    private static bool HasLetters(string text) => text.Any(char.IsLetter);
}
