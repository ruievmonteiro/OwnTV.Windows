using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using OwnTV.Backup.Own;
using OwnTV.Core.Ports;

namespace OwnTV.Sync.Local.Tests;

/// <summary>
/// Golden checks against sanitised captures taken from a real paired OwnTV_Core device by
/// <c>OwnTV.Desktop.App.exe --protocol-probe</c>. The captures contain no PIN, secret or session key.
/// </summary>
public sealed class ProtocolFixtureTests
{
    private static readonly string FixturesRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    [Fact]
    public void RealPeerFixturesMatchCoreContract()
    {
        var files = Directory.Exists(FixturesRoot)
            ? Directory.GetFiles(FixturesRoot, "probe.json", SearchOption.AllDirectories)
            : [];
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            AssertFixture(file);
        }
    }

    private static void AssertFixture(string file)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var root = document.RootElement;

        Assert.Equal("core-1.0.72", root.GetProperty("fixtureVersion").GetString());
        var routes = root.GetProperty("routes");
        Assert.Equal(SyncProtocol.CoreHelloPath, routes.GetProperty("hello").GetString());
        Assert.Equal(SyncProtocol.CoreBackupDownloadPath, routes.GetProperty("backup").GetString());
        Assert.Equal(SyncProtocol.CoreAutoHelloPath, routes.GetProperty("signaturePath").GetString());

        var device = root.GetProperty("device");
        Assert.True(device.GetProperty("probedPort").GetInt32() is > 0 and <= 65_535);

        var hello = root.GetProperty("hello");
        Assert.Equal(200, hello.GetProperty("status").GetInt32());
        AssertHeadersLowercase(hello.GetProperty("requestHeaders"));
        AssertHeadersLowercase(hello.GetProperty("responseHeaders"));
        Assert.Equal(
            "<redacted>",
            hello.GetProperty("requestHeaders").GetProperty("x-companion-pin").GetString());
        Assert.Equal(
            SyncProtocol.CorePayloadVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            hello.GetProperty("requestHeaders").GetProperty("x-owntv-schema").GetString());

        var body = hello.GetProperty("sanitizedBody");
        Assert.Equal(SyncProtocol.CorePayloadVersion, body.GetProperty("payload").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("app").GetString()));
        Assert.Matches("^sha256:[0-9a-f]{64}$", body.GetProperty("session").GetString());
        Assert.Equal(device.GetProperty("id").GetString(), body.GetProperty("device").GetString());

        var backup = root.GetProperty("backup");
        Assert.Equal(200, backup.GetProperty("status").GetInt32());
        AssertHeadersLowercase(backup.GetProperty("responseHeaders"));
        Assert.Equal(BackupFormat.EncryptedContainer.ToString(), backup.GetProperty("format").GetString());

        var header = backup.GetProperty("header");
        Assert.Equal("container-aes-gcm", header.GetProperty("scheme").GetString());
        Assert.Equal("PBKDF2WithHmacSHA256", header.GetProperty("kdf").GetString());
        Assert.Equal(210_000, header.GetProperty("iterations").GetInt32());
        Assert.Equal(16, header.GetProperty("saltBytes").GetInt32());
        Assert.Matches("^[0-9a-f]{64}$", backup.GetProperty("sha256").GetString());

        var prefix = Convert.FromBase64String(backup.GetProperty("prefixBase64").GetString()!);
        Assert.True(prefix.Length >= 20);
        Assert.Equal(BackupFormat.EncryptedContainer, new OwnBackupPayloadCodec().Probe(prefix));

        if (backup.TryGetProperty("data", out var data))
        {
            Assert.Equal(28, data.GetProperty("schemaVersion").GetInt32());
            Assert.Contains("FAVORITES", data.GetProperty("sections").EnumerateArray().Select(item => item.GetString()));
            Assert.True(data.GetProperty("facts").GetInt32() >= 0);
            AssertHeadersLowercase(data.GetProperty("kinds"));
            AssertHeadersLowercase(data.GetProperty("blocks"));
        }

        var signature = root.GetProperty("signature");
        Assert.Equal("HMAC-SHA256", signature.GetProperty("algorithm").GetString());
        Assert.True(signature.GetProperty("isLowerHex64").GetBoolean());
        var canonical = string.Join(
            '|',
            "GET",
            SyncProtocol.CoreAutoHelloPath,
            "1700000000000",
            "00000000000000000000000000000001",
            Convert.ToHexStringLower(SHA256.HashData([])));
        Assert.Equal(canonical, signature.GetProperty("canonical").GetString());
    }

    private static void AssertHeadersLowercase(JsonElement headers)
    {
        foreach (var property in headers.EnumerateObject())
        {
            Assert.Equal(property.Name, property.Name.ToLowerInvariant());
        }
    }
}
