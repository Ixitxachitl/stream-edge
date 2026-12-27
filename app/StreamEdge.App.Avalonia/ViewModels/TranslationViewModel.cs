// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StreamEdge.Auth;
using StreamEdge.Chat;
using StreamEdge.Ui;

namespace StreamEdge.AvaloniaApp.ViewModels;

/// <summary>What's drawn under a translated line: the translation of someone
/// else's, or what the user typed before theirs was translated.</summary>
public sealed record LineTranslation(string Label, string Text);

/// <summary>Chat translation, both ways, through LibreTranslate: one the app
/// downloads and runs itself, or a server elsewhere. Its settings card, and
/// the work itself. Off until turned on.</summary>
public sealed partial class TranslationViewModel : ObservableObject, IDisposable
{
    /// <summary>Lines translated at once: the server is often this same PC.</summary>
    private const int Workers = 2;

    /// <summary>Lines waiting. Past this the oldest go untranslated, so a
    /// busy chat's translations stay with what's on screen.</summary>
    internal const int MaxWaiting = 40;

    /// <summary>Below this the server is guessing at the language, as it does
    /// with "gg" or a keyboard mash.</summary>
    internal const double MinConfidence = 50;

    /// <summary>How long incoming lines are left alone after the server fails.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);

    private const int CacheSize = 500;

    /// <summary>Twitch's limit for a message.</summary>
    private const int MaxMessage = 500;

    private static readonly TranslationLanguage Detect = new(ChatTranslator.Auto, "Detect automatically");
    private static readonly TranslationLanguage SameAsChat = new(ChatTranslator.Auto, "Same as the chat");

    private readonly AppSettings _settings;
    private readonly IUiDispatcher _ui;
    private readonly ChatTranslator _translator;
    private readonly ILocalTranslator _local;

    private readonly object _gate = new();
    private readonly LinkedList<(ChatEntry Entry, string Words)> _waiting = new();
    private readonly Dictionary<(string From, string To, string Text), TranslatedText> _cache = [];
    private int _working;
    private DateTimeOffset _pausedUntil;
    private bool _reported;

    // One message at a time, so they're sent in the order written.
    private readonly SemaphoreSlim _sending = new(1, 1);

    // What the server elsewhere said it knows.
    private IReadOnlyList<TranslationLanguage> _served = [];
    private IReadOnlyList<TranslationLanguage> _known => OnThisPc ? LocalTranslator.Languages : _served;
    private string? _key;

    public TranslationViewModel(HttpClient http, AppSettings settings, IUiDispatcher ui, ILocalTranslator? local = null)
    {
        _settings = settings;
        _ui = ui;
        _translator = new ChatTranslator(http);
        _local = local ?? new LocalTranslator(http, AppData.LocalPathFor("translator"));
        _serverDraft = settings.TranslateServer;
        if (settings.TranslateChat) Open();
    }

    /// <summary>Gets ready to translate, the way the settings say.</summary>
    private void Open()
    {
        if (OnThisPc)
        {
            if (_local.IsInstalled) _ = StartLocalAsync();
            else Status = "";
            return;
        }
        _key ??= SecretStore.Get(SecretStore.TranslateApiKey);
        OnPropertyChanged(nameof(HasKey));
        _ = ConnectToAsync();
    }

    /// <summary>Incoming translation was turned off: drop what it added.</summary>
    public event Action? IncomingStopped;

    /// <summary>Incoming lines stopped being translated, with why. Said once
    /// until it works again.</summary>
    public event Action<string>? Problem;

    // ----- Settings -------------------------------------------------------

    public bool IsEnabled
    {
        get => _settings.TranslateChat;
        set
        {
            if (!SetProperty(_settings.TranslateChat, value, _settings, (s, v) => s.TranslateChat = v)) return;
            if (value)
            {
                Open();
            }
            else
            {
                Stop();
                _ = StopLocalAsync();
            }
        }
    }

    public bool Incoming
    {
        get => _settings.TranslateIncoming;
        set
        {
            if (SetProperty(_settings.TranslateIncoming, value, _settings, (s, v) => s.TranslateIncoming = v) && !value) Stop();
        }
    }

    public bool Outgoing
    {
        get => _settings.TranslateOutgoing;
        set => SetProperty(_settings.TranslateOutgoing, value, _settings, (s, v) => s.TranslateOutgoing = v);
    }

    public bool TranslatesIncoming => IsEnabled && Incoming;
    public bool TranslatesOutgoing => IsEnabled && Outgoing;

    /// <summary>What the user reads and writes; the system's language until picked.</summary>
    private string Mine => _settings.TranslateMine ?? SystemLanguage;

    private static readonly string SystemLanguage = LanguageOf(CultureInfo.CurrentUICulture);

    /// <summary>LibreTranslate's code for a system language; English if it
    /// doesn't know it.</summary>
    public static string LanguageOf(CultureInfo culture)
    {
        for (var c = culture; c.Name.Length > 0; c = c.Parent)
        {
            var name = c.Name is "nn" or "no" ? "nb" : c.Name;
            if (LocalTranslator.Languages.Any(l => l.Code == name)) return name;
        }
        return "en";
    }

    public IReadOnlyList<TranslationLanguage> Languages => WithPicked(_known, Mine);
    public IReadOnlyList<TranslationLanguage> FromLanguages => WithPicked([Detect, .. _known], _settings.TranslateFrom);
    public IReadOnlyList<TranslationLanguage> ToLanguages => WithPicked([SameAsChat, .. _known], _settings.TranslateTo);

    // A list being replaced clears its box's selection: null isn't a pick.

    public TranslationLanguage? MyLanguage
    {
        get => Languages.First(l => l.Code == Mine);
        set
        {
            if (value is null || value.Code == Mine) return;
            _settings.TranslateMine = value.Code;
            OnPropertyChanged();
            LocalLanguagesChanged();
        }
    }

    public TranslationLanguage? From
    {
        get => FromLanguages.First(l => l.Code == _settings.TranslateFrom);
        set
        {
            if (value is null || value.Code == _settings.TranslateFrom) return;
            _settings.TranslateFrom = value.Code;
            OnPropertyChanged();
            AddLocalLanguage(value.Code);
        }
    }

    public TranslationLanguage? To
    {
        get => ToLanguages.First(l => l.Code == _settings.TranslateTo);
        set
        {
            if (value is null || value.Code == _settings.TranslateTo) return;
            _settings.TranslateTo = value.Code;
            OnPropertyChanged();
            AddLocalLanguage(value.Code);
        }
    }

    /// <summary>The list, with the picked language in it even when the server
    /// hasn't said it knows it (not connected yet, or no longer).</summary>
    private static IReadOnlyList<TranslationLanguage> WithPicked(IReadOnlyList<TranslationLanguage> list, string code) =>
        list.Any(l => l.Code == code) ? list : [.. list, new TranslationLanguage(code, NameOf(code))];

    private static string NameOf(string code)
    {
        try { return CultureInfo.GetCultureInfo(code).EnglishName; }
        catch (CultureNotFoundException) { return code; }
    }

    private string LanguageName(string code) => _known.FirstOrDefault(l => l.Code == code)?.Name ?? NameOf(code);

    // ----- On this PC -----------------------------------------------------

    /// <summary>Translate with the app's own LibreTranslate, not a server's.</summary>
    public bool OnThisPc
    {
        get => _settings.TranslateOnThisPc;
        set
        {
            if (!SetProperty(_settings.TranslateOnThisPc, value, _settings, (s, v) => s.TranslateOnThisPc = v)) return;
            lock (_gate) _cache.Clear();
            if (!value) _ = StopLocalAsync();
            RaiseLanguages();
            RaiseLocal();
            if (IsEnabled) Open();
        }
    }

    public bool IsSupported => _local.IsSupported;
    public bool IsInstalled => _local.IsInstalled;

    /// <summary>The download button shows, with what it will take.</summary>
    public bool OffersInstall => OnThisPc && IsSupported && !IsInstalled && !IsInstalling;
    public bool IsUnsupported => OnThisPc && !IsSupported;
    public bool OffersUninstall => OnThisPc && IsInstalled && !IsInstalling;

    /// <summary>Its languages can be picked: before installing, to say which
    /// to download, and after.</summary>
    public bool ShowsLocalLanguages => OnThisPc && IsSupported && !IsInstalling;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OffersInstall), nameof(OffersUninstall), nameof(ShowsLocalLanguages), nameof(IsWorking))]
    private bool _isInstalling;

    /// <summary>Starting up, languages downloading included.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    private bool _isStarting;

    public bool IsWorking => IsInstalling || IsStarting;

    private void RaiseLocal()
    {
        OnPropertyChanged(nameof(IsInstalled));
        OnPropertyChanged(nameof(OffersInstall));
        OnPropertyChanged(nameof(OffersUninstall));
        OnPropertyChanged(nameof(IsUnsupported));
        OnPropertyChanged(nameof(ShowsLocalLanguages));
    }

    // One install, start, stop or removal at a time; the newest wins.
    private readonly SemaphoreSlim _localTurn = new(1, 1);
    private readonly object _localGate = new();
    private CancellationTokenSource? _localWork;
    private Uri? _localServer;

    /// <summary>Cancels what the local translator was doing for something new.</summary>
    private CancellationTokenSource? NextLocalWork(bool stopping = false)
    {
        lock (_localGate)
        {
            _localWork?.Cancel();
            _localServer = null;
            return _localWork = stopping ? null : new CancellationTokenSource();
        }
    }

    private bool IsCurrent(CancellationTokenSource? work)
    {
        lock (_localGate) return _localWork == work;
    }

    /// <summary>Downloads the translator, then starts it.</summary>
    [RelayCommand]
    private async Task InstallAsync()
    {
        if (!OnThisPc || !IsSupported || IsInstalling) return;
        var work = NextLocalWork()!;
        IsInstalling = true;
        var done = false;
        var problem = "";
        try
        {
            await _localTurn.WaitAsync(work.Token).ConfigureAwait(false);
            try
            {
                await Task.Run(() => _local.InstallAsync(s => Report(work, s), work.Token)).ConfigureAwait(false);
                done = true;
            }
            finally
            {
                _localTurn.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (TranslationException ex)
        {
            problem = "Couldn't install it: " + ex.Message;
        }
        _ui.Post(() =>
        {
            IsInstalling = false;
            RaiseLocal();
            if (!IsCurrent(work)) return;
            Status = problem;
            if (done && IsEnabled) _ = StartLocalAsync();
        });
    }

    [RelayCommand]
    private void CancelInstall()
    {
        _ = StopLocalAsync();
        Status = "";
    }

    /// <summary>Deletes the translator and its languages from this PC.</summary>
    [RelayCommand]
    private async Task UninstallAsync()
    {
        NextLocalWork(stopping: true);
        Status = "Removing…";
        var result = "";
        await _localTurn.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(_local.Uninstall).ConfigureAwait(false);
        }
        catch (TranslationException ex)
        {
            result = ex.Message;
        }
        finally
        {
            _localTurn.Release();
        }
        _ui.Post(() =>
        {
            IsStarting = false;
            Status = result;
            RaiseLocal();
        });
    }

    private async Task StartLocalAsync()
    {
        var work = NextLocalWork()!;
        IsStarting = true;
        Status = "Starting…";
        var problem = "";
        Uri? server = null;
        string[] languages = [.. new[] { "en", Mine }.Concat(_settings.TranslateLanguages).Distinct()];
        try
        {
            await _localTurn.WaitAsync(work.Token).ConfigureAwait(false);
            try
            {
                server = await Task.Run(() => _local.StartAsync(languages, s => Report(work, s), work.Token)).ConfigureAwait(false);
            }
            finally
            {
                _localTurn.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (TranslationException ex)
        {
            problem = "Not translating: " + ex.Message;
        }
        lock (_localGate)
        {
            if (_localWork != work) return;
            _localServer = server;
        }
        lock (_gate) _pausedUntil = default;
        _ui.Post(() =>
        {
            if (!IsCurrent(work)) return;
            IsStarting = false;
            Status = server is null ? problem : Ready;
        });
    }

    private const string Ready = "Ready. Chat is translated on this computer and isn't sent anywhere.";

    private async Task StopLocalAsync()
    {
        NextLocalWork(stopping: true);
        IsStarting = false;
        await _localTurn.WaitAsync().ConfigureAwait(false);
        try
        {
            // Unless it was wanted again meanwhile.
            if (IsCurrent(null)) await Task.Run(_local.Stop).ConfigureAwait(false);
        }
        finally
        {
            _localTurn.Release();
        }
    }

    private void Report(CancellationTokenSource work, string step) =>
        _ui.Post(() => { if (IsCurrent(work)) Status = step; });

    /// <summary>The app's own translator died: start it again.</summary>
    private void RestartIfDied()
    {
        lock (_localGate)
            if (!OnThisPc || _localServer is null || _local.IsRunning) return;
        _ui.Post(() => { if (IsEnabled && OnThisPc) _ = StartLocalAsync(); });
    }

    /// <summary>The downloaded languages, besides English and the user's.</summary>
    public IReadOnlyList<TranslationLanguage> LocalLanguages =>
        [.. LocalTranslator.Languages.Where(l => _settings.TranslateLanguages.Contains(l.Code) && !IsAlwaysThere(l.Code))];

    public IReadOnlyList<TranslationLanguage> OtherLanguages =>
        [.. LocalTranslator.Languages.Where(l => !_settings.TranslateLanguages.Contains(l.Code) && !IsAlwaysThere(l.Code))];

    private bool IsAlwaysThere(string code) => code == "en" || code == Mine;

    /// <summary>Picked in the "Add a language" box, which lists what isn't
    /// there yet and so empties again.</summary>
    public TranslationLanguage? LanguageToAdd
    {
        get => null;
        set { if (value is not null) AddLocalLanguage(value.Code); }
    }

    private void AddLocalLanguage(string code)
    {
        if (!OnThisPc || code == ChatTranslator.Auto || _settings.TranslateLanguages.Contains(code) || IsAlwaysThere(code)) return;
        _settings.TranslateLanguages.Add(code);
        LocalLanguagesChanged();
    }

    [RelayCommand]
    private void RemoveLanguage(string code)
    {
        if (!_settings.TranslateLanguages.Remove(code)) return;
        if (_settings.TranslateFrom == code) _settings.TranslateFrom = ChatTranslator.Auto;
        if (_settings.TranslateTo == code) _settings.TranslateTo = ChatTranslator.Auto;
        OnPropertyChanged(nameof(From));
        OnPropertyChanged(nameof(To));
        LocalLanguagesChanged();
    }

    private void LocalLanguagesChanged()
    {
        OnPropertyChanged(nameof(LocalLanguages));
        OnPropertyChanged(nameof(OtherLanguages));
        OnPropertyChanged(nameof(LanguageToAdd));
        // It downloads what's new as it starts.
        if (IsEnabled && OnThisPc && IsInstalled && !IsInstalling) _ = StartLocalAsync();
    }

    public void Dispose()
    {
        NextLocalWork(stopping: true);
        _local.Dispose();
    }

    // ----- Server ---------------------------------------------------------

    [ObservableProperty]
    private string _serverDraft;

    [ObservableProperty]
    private string _keyDraft = "";

    public bool HasKey => _key is not null;

    /// <summary>"Connected…", or what's wrong.</summary>
    [ObservableProperty]
    private string _status = "";

    /// <summary>Takes the address and key as typed. A key belongs to the
    /// server it was entered for: another address doesn't get the old one.</summary>
    [RelayCommand]
    private Task ConnectAsync()
    {
        if (ChatTranslator.ParseServer(ServerDraft) is not { } server)
        {
            Status = "That isn't a server address.";
            return Task.CompletedTask;
        }
        var typed = KeyDraft.Trim();
        var moved = ChatTranslator.ParseServer(_settings.TranslateServer)?.Authority != server.Authority;
        if (typed.Length > 0 || moved)
        {
            _key = typed.Length > 0 ? typed : null;
            SecretStore.Set(SecretStore.TranslateApiKey, _key);
            KeyDraft = "";
            OnPropertyChanged(nameof(HasKey));
        }
        _settings.TranslateServer = ServerDraft.Trim();
        return ConnectToAsync();
    }

    private async Task ConnectToAsync()
    {
        if (OnThisPc) return;
        if (Server is not { } server)
        {
            Status = "That isn't a server address.";
            return;
        }
        lock (_gate)
        {
            _cache.Clear();
            _pausedUntil = default;
        }
        Status = "Connecting…";
        try
        {
            var languages = await _translator.LanguagesAsync(server, CancellationToken.None).ConfigureAwait(false);
            _ui.Post(() =>
            {
                if (Server != server) return;
                _served = languages;
                RaiseLanguages();
                Status = $"Connected: {languages.Count} languages";
            });
        }
        catch (TranslationException ex)
        {
            _ui.Post(() => { if (Server == server) Status = "Not connected: " + ex.Message; });
        }
    }

    private void RaiseLanguages()
    {
        OnPropertyChanged(nameof(Languages));
        OnPropertyChanged(nameof(FromLanguages));
        OnPropertyChanged(nameof(ToLanguages));
        OnPropertyChanged(nameof(MyLanguage));
        OnPropertyChanged(nameof(From));
        OnPropertyChanged(nameof(To));
    }

    /// <summary>Where to ask now; null while there's nothing to.</summary>
    private Uri? Server
    {
        get
        {
            if (!OnThisPc) return ChatTranslator.ParseServer(_settings.TranslateServer);
            lock (_localGate) return _localServer;
        }
    }

    /// <summary>The key, for the server it's for.</summary>
    private string? Key => OnThisPc ? null : _key;

    private void Stop()
    {
        lock (_gate) _waiting.Clear();
        IncomingStopped?.Invoke();
    }

    // ----- Incoming -------------------------------------------------------

    /// <summary>A line just arrived: its translation is drawn under it once
    /// known. Call on the UI thread.</summary>
    public void Translate(ChatEntry entry)
    {
        if (!TranslatesIncoming || entry.IsFromSelf
            || entry.Message.Kind is not (ChatMessageKind.Message or ChatMessageKind.Action)) return;
        var words = ChatTranslator.WordsOf(entry.Tokens);
        if (words.Length == 0) return;
        lock (_gate)
        {
            if (DateTimeOffset.UtcNow < _pausedUntil) return;
            _waiting.AddLast((entry, words));
            if (_waiting.Count > MaxWaiting) _waiting.RemoveFirst();
            if (_working >= Workers) return;
            _working++;
        }
        _ = Task.Run(WorkAsync);
    }

    private async Task WorkAsync()
    {
        while (true)
        {
            (ChatEntry Entry, string Words) next;
            lock (_gate)
            {
                if (_waiting.First is not { } first)
                {
                    _working--;
                    return;
                }
                next = first.Value;
                _waiting.RemoveFirst();
            }
            var (from, to) = (_settings.TranslateFrom, Mine);
            try
            {
                if (Server is not { } server) continue;
                if (from == to) continue;
                var result = await CachedAsync(server, next.Words, from, to).ConfigureAwait(false);
                // Back after an outage: say so, and list its languages again.
                if (_reported)
                {
                    _reported = false;
                    _ui.Post(() =>
                    {
                        if (OnThisPc) Status = Ready;
                        else _ = ConnectToAsync();
                    });
                }
                if (result.From == to || result.Confidence < MinConfidence || Same(result.Text, next.Words)) continue;
                _ui.Post(() =>
                {
                    if (TranslatesIncoming) next.Entry.Translation = new LineTranslation(LanguageName(result.From), result.Text);
                });
            }
            catch (TranslationException ex) when (ex.ServerDown)
            {
                lock (_gate)
                {
                    _waiting.Clear();
                    _pausedUntil = DateTimeOffset.UtcNow + Pause;
                }
                RestartIfDied();
                _ui.Post(() =>
                {
                    Status = "Not translating: " + ex.Message;
                    if (_reported || !TranslatesIncoming) return;
                    _reported = true;
                    Problem?.Invoke(ex.Message);
                });
            }
            catch (TranslationException)
            {
                // Just this line: it stays as it is.
            }
        }
    }

    private async Task<TranslatedText> CachedAsync(Uri server, string text, string from, string to)
    {
        lock (_gate)
            if (_cache.TryGetValue((from, to, text), out var known)) return known;
        var result = await _translator.TranslateAsync(server, Key, text, from, to, CancellationToken.None).ConfigureAwait(false);
        lock (_gate)
        {
            if (_cache.Count >= CacheSize) _cache.Clear();
            _cache[(from, to, text)] = result;
        }
        return result;
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    // ----- Outgoing -------------------------------------------------------

    /// <summary>A message the user wrote, as it should be sent: translated
    /// around its emotes, links and names, or unchanged when the chat is
    /// already in their language (or can't be told).</summary>
    /// <param name="tokens">The message, cut up as it would be drawn.</param>
    /// <param name="sample">What to tell the chat's language from.</param>
    /// <exception cref="TranslationException">With why it can't be.</exception>
    public async Task<string> TranslateOutgoingAsync(string text, IReadOnlyList<ChatToken> tokens, string sample)
    {
        if (ChatTranslator.WordsOf(tokens).Length == 0) return text;
        if (Server is not { } server)
            throw new TranslationException(!OnThisPc ? "no server is set"
                : IsWorking ? "the translator is still getting ready"
                : IsInstalled ? "the translator isn't running"
                : "the translator isn't downloaded yet (⚙, Translation)", serverDown: true);
        RestartIfDied();
        var mine = Mine;
        var to = _settings.TranslateTo;
        if (to == ChatTranslator.Auto)
        {
            if (sample.Length == 0) return text;
            var detected = await _translator.DetectAsync(server, Key, sample, CancellationToken.None).ConfigureAwait(false);
            if (detected is not { } chat || chat.Confidence < MinConfidence) return text;
            to = chat.Language;
        }
        if (to == mine) return text;
        var sent = new System.Text.StringBuilder();
        foreach (var (piece, translate) in ChatTranslator.Pieces(tokens))
            sent.Append(translate ? (await CachedAsync(server, piece, mine, to).ConfigureAwait(false)).Text.Trim() : piece);
        // A line break would end the message early.
        var result = sent.ToString().ReplaceLineEndings(" ").Trim();
        if (result.Length > MaxMessage)
            throw new TranslationException($"the translation is longer than Twitch's {MaxMessage} characters", serverDown: false);
        return result.Length == 0 ? text : result;
    }

    /// <summary>Waits for messages written earlier; dispose to let the next go.</summary>
    public async Task<IDisposable> TakeTurnAsync()
    {
        await _sending.WaitAsync();
        return new Turn(_sending);
    }

    private sealed class Turn(SemaphoreSlim sending) : IDisposable
    {
        public void Dispose() => sending.Release();
    }
}
