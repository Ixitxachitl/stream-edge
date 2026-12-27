// SPDX-License-Identifier: GPL-3.0-or-later
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using StreamEdge.Chat;
using Xunit;

namespace StreamEdge.Tests;

public sealed class LocalTranslatorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("StreamEdge.Tests.").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static byte[] Zip()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            foreach (var name in (string[])["uvx.exe", "uv.exe"])
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write("program "u8);
                entry.Write(System.Text.Encoding.UTF8.GetBytes(name));
            }
        return stream.ToArray();
    }

    private static byte[] TarGz()
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionMode.Compress))
        using (var tar = new TarWriter(gzip))
            foreach (var name in (string[])["uvx", "uv"])
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "uv-some-platform/" + name)
                {
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("program " + name)),
                });
        return stream.ToArray();
    }

    [Theory]
    [InlineData("uv.zip", "program uv.exe")]
    [InlineData("uv.tar.gz", "program uv")]
    public void TakesUvOutOfItsArchive(string name, string content)
    {
        var archive = name.EndsWith("zip") ? Zip() : TarGz();
        var to = Path.Combine(_dir, "uv");
        LocalTranslator.Unpack(archive, name, Convert.ToHexString(SHA256.HashData(archive)), to);
        Assert.Equal(content, File.ReadAllText(to));
        // The zip is only for Windows, which has no such bit.
        if (!OperatingSystem.IsWindows() && name != "uv.zip") Assert.True(File.GetUnixFileMode(to).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public void RefusesAnArchiveThatIsntTheOneExpected()
    {
        var to = Path.Combine(_dir, "uv");
        Assert.Throws<InvalidDataException>(() => LocalTranslator.Unpack(Zip(), "uv.zip", new string('0', 64), to));
        Assert.False(File.Exists(to));
    }

    [Fact]
    public async Task AFailedDownloadSaysWhyAndIsntInstalled()
    {
        using var translator = new LocalTranslator(new HttpClient(new FakeHttp(_ => FakeHttp.Status(System.Net.HttpStatusCode.BadGateway))), Path.Combine(_dir, "new", "translator"));
        if (!translator.IsSupported) return;
        var ex = await Assert.ThrowsAsync<TranslationException>(() => translator.InstallAsync(_ => { }, default));
        Assert.Contains("502", ex.Message);
        Assert.False(translator.IsInstalled);
        translator.Uninstall();
    }
}
