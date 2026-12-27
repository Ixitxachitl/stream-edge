// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace StreamEdge.Chat;

/// <summary>A LibreTranslate that StreamEdge installs and runs itself.</summary>
public interface ILocalTranslator : IDisposable
{
    /// <summary>There's a build of it for this computer.</summary>
    bool IsSupported { get; }
    bool IsInstalled { get; }
    bool IsRunning { get; }

    /// <summary>Downloads it; cancelled or failed, the next try starts over.</summary>
    /// <exception cref="TranslationException">With why it couldn't.</exception>
    Task InstallAsync(Action<string> progress, CancellationToken ct);

    /// <summary>Runs it with these languages, downloading the missing ones,
    /// and gives its address once it answers. Restarts it if it's running.</summary>
    /// <exception cref="TranslationException">With why it couldn't.</exception>
    Task<Uri> StartAsync(IReadOnlyList<string> languages, Action<string> progress, CancellationToken ct);

    void Stop();

    /// <summary>Stops it and deletes it, languages and all.</summary>
    void Uninstall();
}

/// <summary>Installs LibreTranslate into a folder of its own and runs it as a
/// hidden process that only this computer can reach.</summary>
/// <remarks>
/// It's a Python program, so this downloads uv (one file, which manages Python
/// environments), and has it fetch a private Python and the packages in
/// requirements.txt. Nothing touches a Python the user has, the PATH or the
/// registry. uv and every package are pinned by hash. Separate from StreamEdge
/// (and AGPL), it's never part of its download.
/// </remarks>
public sealed class LocalTranslator(HttpClient http, string folder) : ILocalTranslator
{
    private const string UvVersion = "0.14.0";
    private const string PythonVersion = "3.12.16";

    /// <summary>When requirements.txt was made: what the few packages built
    /// here are built with is no newer, so it can't change under us.</summary>
    private const string PackagesAsOf = "2026-12-26";

    private sealed record Uv(string Asset, string Sha256);

    private static readonly Uv? Build = (OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), RuntimeInformation.OSArchitecture) switch
    {
        // On ARM too, where Windows runs x64 programs.
        (true, _, Architecture.X64 or Architecture.Arm64) =>
            new("uv-x86_64-pc-windows-msvc.zip", "4599e5fcab7f4eb1c1524c2ead0a95f825971b5d32015cdc22477193b4b7e27f"),
        (_, true, Architecture.Arm64) =>
            new("uv-aarch64-apple-darwin.tar.gz", "9f29a3f22aff771cb5695eb5e3f77e359177e6d09ea0278b0aa3928ec6b63fb1"),
        (false, false, Architecture.X64) =>
            new("uv-x86_64-unknown-linux-gnu.tar.gz", "5ef099434875a9c9178db4c6d058b829f9b0619aaf9258ee38dec848acc216b9"),
        (false, false, Architecture.Arm64) =>
            new("uv-aarch64-unknown-linux-gnu.tar.gz", "8c02faed8eca1fba99194a9ee56c4795ff78d894bb28559cc2898257d7a88fef"),
        _ => null,
    };

    private readonly object _gate = new();
    private Process? _server;
    private bool _disposed;

    private string In(string name) => Path.Combine(folder, name);
    private string UvPath => In(OperatingSystem.IsWindows() ? "uv.exe" : "uv");
    private string PythonPath => OperatingSystem.IsWindows()
        ? Path.Combine(In("venv"), "Scripts", "python.exe")
        : Path.Combine(In("venv"), "bin", "python");

    /// <summary>Written last, naming what was installed: without it, or after
    /// an update that wants other versions, it's installed again.</summary>
    private string Marker => In("installed");
    private static string Installed => _installed ??=
        $"{PythonVersion} {Convert.ToHexString(SHA256.HashData(Resource("requirements.txt")))}";
    private static string? _installed;

    public bool IsSupported => Build is not null;

    public bool IsInstalled => File.Exists(Marker) && File.ReadAllText(Marker) == Installed;

    public bool IsRunning
    {
        get { lock (_gate) return _server is { HasExited: false }; }
    }

    // ----- Installing -----------------------------------------------------

    public async Task InstallAsync(Action<string> progress, CancellationToken ct)
    {
        if (Build is not { } build) throw new TranslationException("there's no translator for this kind of computer", serverDown: true);
        try
        {
            Stop();
            Directory.CreateDirectory(folder);
            // Languages already downloaded (in "data") are kept.
            File.Delete(Marker);
            foreach (var part in (string[])["venv", "python", "cache"]) Remove(In(part));

            progress("Downloading the installer (1 of 3)…");
            await FetchUvAsync(build, ct).ConfigureAwait(false);
            progress("Downloading Python (2 of 3)…");
            await RunUvAsync(["venv", "--managed-python", "--python", PythonVersion, In("venv")], ct).ConfigureAwait(false);
            progress("Downloading LibreTranslate (3 of 3)…");
            await File.WriteAllBytesAsync(In("requirements.txt"), Resource("requirements.txt"), ct).ConfigureAwait(false);
            await RunUvAsync(["pip", "install", "--python", PythonPath, "--require-hashes",
                "--exclude-newer", PackagesAsOf, "-r", In("requirements.txt")], ct).ConfigureAwait(false);
            // Only needed to install, and as big as what it installed.
            Remove(In("cache"));
            await File.WriteAllTextAsync(Marker, Installed, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                       or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            throw new TranslationException(ex.Message, serverDown: true);
        }
    }

    private async Task FetchUvAsync(Uv build, CancellationToken ct)
    {
        var url = $"https://github.com/astral-sh/uv/releases/download/{UvVersion}/{build.Asset}";
        using var packed = new MemoryStream();
        using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            await response.Content.CopyToAsync(packed, ct).ConfigureAwait(false);
        }
        Unpack(packed.ToArray(), build.Asset, build.Sha256, UvPath);
    }

    /// <summary>Takes uv's program out of its archive, if the archive is the
    /// one expected.</summary>
    internal static void Unpack(byte[] archive, string name, string sha256, string to)
    {
        if (!Convert.ToHexString(SHA256.HashData(archive)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("the download was damaged");
        using var stream = new MemoryStream(archive);
        if (name.EndsWith(".zip", StringComparison.Ordinal))
        {
            using var zip = new ZipArchive(stream);
            var entry = zip.Entries.FirstOrDefault(e => e.Name == "uv.exe") ?? throw new InvalidDataException("the download has no uv in it");
            entry.ExtractToFile(to, overwrite: true);
            return;
        }
        using var unzipped = new GZipStream(stream, CompressionMode.Decompress);
        using var tar = new TarReader(unzipped);
        while (tar.GetNextEntry() is { } entry)
        {
            if (Path.GetFileName(entry.Name) != "uv" || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
            // Keeps the archive's "executable" bit.
            entry.ExtractToFile(to, overwrite: true);
            return;
        }
        throw new InvalidDataException("the download has no uv in it");
    }

    private async Task RunUvAsync(string[] args, CancellationToken ct)
    {
        var start = Hidden(UvPath, ["--no-config", "--no-progress", .. args]);
        // Whatever uv the user has set up is theirs: none of it applies here.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("UV_", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);
        start.Environment["UV_CACHE_DIR"] = In("cache");
        start.Environment["UV_PYTHON_INSTALL_DIR"] = In("python");
        start.Environment["UV_PYTHON_INSTALL_BIN"] = "0";
        start.Environment["UV_PYTHON_INSTALL_REGISTRY"] = "0";
        using var process = Process.Start(start) ?? throw new IOException("the installer didn't start");
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
        await output.ConfigureAwait(false);
        var said = await errors.ConfigureAwait(false);
        if (process.ExitCode == 0) return;
        Trace.TraceWarning($"Translator install: {said}");
        var why = said.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("error:", StringComparison.Ordinal))?[6..].Trim();
        throw new IOException(why ?? "the installer failed");
    }

    public void Uninstall()
    {
        Stop();
        try
        {
            if (File.Exists(Marker)) File.Delete(Marker);
            Remove(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The marker went first: what's left is overwritten by the next
            // install, or removed by trying again.
            throw new TranslationException("some files are still in use: " + ex.Message, serverDown: true);
        }
    }

    private static void Remove(string directory)
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    // ----- Running --------------------------------------------------------

    public async Task<Uri> StartAsync(IReadOnlyList<string> languages, Action<string> progress, CancellationToken ct)
    {
        Stop();
        var port = FreePort();
        var address = new Uri($"http://127.0.0.1:{port}/");
        Process process;
        string? why = null;
        try
        {
            var launcher = In("launcher.py");
            await File.WriteAllBytesAsync(launcher, Resource("launcher.py"), ct).ConfigureAwait(false);
            // -I: isolated from any other Python's settings and packages.
            var start = Hidden(PythonPath, ["-I", "-X", "utf8", launcher, port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), string.Join(',', languages), In("data")]);
            foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("LT_", StringComparison.OrdinalIgnoreCase)
                                                                   || k.StartsWith("ARGOS_", StringComparison.OrdinalIgnoreCase)).ToList())
                start.Environment.Remove(name);
            start.Environment["XDG_DATA_HOME"] = In("data");
            start.Environment["XDG_CONFIG_HOME"] = In("data");
            start.Environment["XDG_CACHE_HOME"] = In("data");
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                process = _server = Process.Start(start) ?? throw new IOException("it didn't start");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new TranslationException("the translator didn't start: " + ex.Message, serverDown: true);
        }
        // Read all along: a full pipe would stall it.
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is ['@', .. var step]) progress(step);
            else if (e.Data is ['!', .. var reason]) why = reason;
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line) Trace.WriteLine("Translator: " + line); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            while (true)
            {
                if (process.HasExited)
                {
                    // Its last words may still be on their way.
                    await process.WaitForExitAsync(ct).ConfigureAwait(false);
                    throw new TranslationException(why ?? "the translator stopped while starting", serverDown: true);
                }
                if (await AnswersAsync(address, ct).ConfigureAwait(false)) return address;
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
        catch (InvalidOperationException)
        {
            // Stopped (and disposed of) meanwhile.
            throw new OperationCanceledException();
        }
    }

    private async Task<bool> AnswersAsync(Uri address, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(new Uri(address, "languages"), ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Stop()
    {
        Process? process;
        lock (_gate) (process, _server) = (_server, null);
        if (process is null) return;
        Kill(process);
        process.Dispose();
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Stop();
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            // Its files can be deleted once it's gone.
            process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // Already gone.
        }
    }

    private ProcessStartInfo Hidden(string program, IEnumerable<string> args)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            WorkingDirectory = folder,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private static byte[] Resource(string name)
    {
        using var stream = typeof(LocalTranslator).Assembly.GetManifestResourceStream("StreamEdge.Translator." + name)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // ----- Languages ------------------------------------------------------

    /// <summary>What it can be given, A to Z. All go through English, which
    /// is always there.</summary>
    public static IReadOnlyList<TranslationLanguage> Languages { get; } =
    [
        new("sq", "Albanian"), new("ar", "Arabic"), new("az", "Azerbaijani"), new("eu", "Basque"), new("bn", "Bengali"),
        new("bg", "Bulgarian"), new("ca", "Catalan"), new("zh-Hans", "Chinese"), new("zh-Hant", "Chinese (traditional)"),
        new("cs", "Czech"), new("da", "Danish"), new("nl", "Dutch"), new("en", "English"), new("eo", "Esperanto"),
        new("et", "Estonian"), new("fi", "Finnish"), new("fr", "French"), new("gl", "Galician"), new("de", "German"),
        new("el", "Greek"), new("he", "Hebrew"), new("hi", "Hindi"), new("hu", "Hungarian"), new("id", "Indonesian"),
        new("ga", "Irish"), new("it", "Italian"), new("ja", "Japanese"), new("ko", "Korean"), new("ky", "Kyrgyz"),
        new("lv", "Latvian"), new("lt", "Lithuanian"), new("ms", "Malay"), new("nb", "Norwegian"), new("fa", "Persian"),
        new("pl", "Polish"), new("pt", "Portuguese"), new("pt-BR", "Portuguese (Brazil)"), new("ro", "Romanian"),
        new("ru", "Russian"), new("sk", "Slovak"), new("sl", "Slovenian"), new("es", "Spanish"), new("sw", "Swahili"),
        new("sv", "Swedish"), new("tl", "Tagalog"), new("th", "Thai"), new("tr", "Turkish"), new("uk", "Ukrainian"),
        new("ur", "Urdu"), new("vi", "Vietnamese"),
    ];
}
