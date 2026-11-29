using System.Text;
using OwnTV.Sync.Local;

namespace OwnTV.Sync.Local.Tests;

public sealed class HmacRequestSignerTests
{
    private const string Secret = "0123456789abcdef";
    private readonly HmacRequestSigner _signer = new(TimeProvider.System);

    [Fact]
    public void SignatureIsStableAndHexEncoded()
    {
        var body = Encoding.UTF8.GetBytes("""{"hello":"world"}""");

        var first = _signer.Sign(Secret, "post", "/owntv/v1/sync/negotiate", 1_700_000_000_000, "abc", body);
        var second = _signer.Sign(Secret, "post", "/owntv/v1/sync/negotiate", 1_700_000_000_000, "abc", body);

        Assert.Equal(first, second);
        Assert.Equal(64, first.Length);
        Assert.Matches("^[0-9a-f]+$", first);
    }

    [Fact]
    public void CoreSignatureIgnoresQueryAndUsesHexNonce()
    {
        var body = Encoding.UTF8.GetBytes("{}");
        var signature = _signer.SignCore("secret", "GET", "/sync/auto/export?x=1", 1_700_000_000_000, "nonce", body);
        var expected = _signer.Sign("secret", "GET", "/sync/auto/export", 1_700_000_000_000, "nonce", body);

        Assert.Equal(expected, signature);
        Assert.Equal(64, signature.Length);
        Assert.Equal(32, _signer.NewCoreNonce().Length);
    }

    [Theory]
    [InlineData("GET", "/a", 1_700_000_000_000, "nonce", "{}")]
    [InlineData("post", "/b", 1_700_000_000_000, "nonce", "{}")]
    [InlineData("post", "/a", 1_700_000_000_001, "nonce", "{}")]
    [InlineData("post", "/a", 1_700_000_000_000, "other", "{}")]
    [InlineData("post", "/a", 1_700_000_000_000, "nonce", "{\"x\":1}")]
    public void AnyInputChangeAltersTheSignature(string method, string path, long time, string nonce, string body)
    {
        var baseline = _signer.Sign(Secret, "POST", "/a", 1_700_000_000_000, "nonce", Encoding.UTF8.GetBytes("{}"));
        var changed = _signer.Sign(Secret, method, path, time, nonce, Encoding.UTF8.GetBytes(body));

        Assert.NotEqual(baseline, changed);
    }

    [Fact]
    public void NonceIsUrlSafeAndUnique()
    {
        var first = _signer.NewNonce();
        var second = _signer.NewNonce();

        Assert.NotEqual(first, second);
        Assert.DoesNotContain('+', first);
        Assert.DoesNotContain('/', first);
        Assert.DoesNotContain('=', first);
        Assert.InRange(first.Length, 20, 24);
    }

    [Fact]
    public void ClockWindowIsSymmetricAndBounded()
    {
        const long now = 1_700_000_000_000;
        var fiveMinutes = 5 * 60 * 1000L;

        Assert.True(_signer.IsWithinWindow(now, now));
        Assert.True(_signer.IsWithinWindow(now - fiveMinutes, now));
        Assert.True(_signer.IsWithinWindow(now + fiveMinutes, now));
        Assert.False(_signer.IsWithinWindow(now - fiveMinutes - 1, now));
        Assert.False(_signer.IsWithinWindow(now + fiveMinutes + 1, now));
    }
}
