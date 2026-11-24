using System.Runtime.Versioning;
using Meshstead.Connections;

namespace Meshstead.Web.Tests.Connections;

// The box that keeps a connection's secret: a fresh data key per secret, the payload bound to its connection by associated
// data, the data key wrapped by the secrets key. Pure: no host, no database.
[UnsupportedOSPlatform("windows")]
public sealed class SecretBoxTests : IDisposable
{
    private const string Secret = "a-long-lived-access-token-0123456789-abcdefghij";

    private static readonly Guid Org = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid Owner = Guid.Parse("01020304-0506-0708-090a-0b0c0d0e0f10");
    private static readonly Guid ConnectionId = Guid.Parse("f0e0d0c0-b0a0-9080-7060-504030201000");

    private readonly SecretKeyFiles _files = new();

    public void Dispose() => _files.Dispose();

    private static SecretBinding Binding(
        Guid? org = null, Guid? owner = null, Guid? connection = null, string kind = "home_assistant", string account = "Home",
        string[]? origins = null, string? commitName = null, string? commitEmail = null) =>
        new(org ?? Org, owner ?? Owner, connection ?? ConnectionId, kind, account,
            origins ?? ["http://10.0.0.20:8123", "https://ha.example.com:443"], commitName, commitEmail);

    [Fact]
    public void a_sealed_secret_opens_with_its_binding()
    {
        // Given a secret sealed under a connection's binding
        var key = _files.NewKey();
        var sealedSecret = SecretBox.Seal(Secret, Binding(), key);

        // When it is opened with an equal binding, built afresh as the store will build it from the Connection
        var opened = SecretBox.TryOpen(sealedSecret, Binding(), key, out var secret);

        // Then it opens to the secret
        opened.ShouldBeTrue();
        secret.ShouldBe(Secret);
    }

    [Theory]
    [InlineData("another org", false)]
    [InlineData("another owner", false)]
    [InlineData("another connection", false)]
    [InlineData("another kind", false)]
    [InlineData("another account", false)]
    [InlineData("an origin added", false)]
    [InlineData("an origin removed", false)]
    [InlineData("an origin's port changed", false)]
    [InlineData("an origin's scheme changed", false)]
    [InlineData("the origins reordered", true)]
    public void it_does_not_open_under_another_binding(string change, bool opens)
    {
        // Given a secret sealed under a connection with two origins
        var key = _files.NewKey();
        var sealedSecret = SecretBox.Seal(Secret, Binding(), key);

        // When it is opened under a binding that differs in one thing
        var other = change switch
        {
            "another org" => Binding(org: Guid.NewGuid()),
            "another owner" => Binding(owner: Guid.NewGuid()),
            "another connection" => Binding(connection: Guid.NewGuid()),
            "another kind" => Binding(kind: "fastmail"),
            "another account" => Binding(account: "Cabin"),
            "an origin added" => Binding(origins: ["http://10.0.0.20:8123", "https://ha.example.com:443", "http://10.0.0.21:8123"]),
            "an origin removed" => Binding(origins: ["http://10.0.0.20:8123"]),
            "an origin's port changed" => Binding(origins: ["http://10.0.0.20:8124", "https://ha.example.com:443"]),
            "an origin's scheme changed" => Binding(origins: ["https://10.0.0.20:8123", "https://ha.example.com:443"]),
            "the origins reordered" => Binding(origins: ["https://ha.example.com:443", "http://10.0.0.20:8123"]),
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        var opened = SecretBox.TryOpen(sealedSecret, other, key, out var secret);

        // Then only a reordering of the same origins opens it
        opened.ShouldBe(opens);
        secret.ShouldBe(opens ? Secret : "");
    }

    [Fact]
    public void every_seal_uses_a_fresh_data_key_and_nonces()
    {
        // Given one value sealed twice under one binding and one key
        var key = _files.NewKey();
        var first = SecretBox.Seal(Secret, Binding(), key);
        var second = SecretBox.Seal(Secret, Binding(), key);

        // When the data keys are unwrapped
        var firstKey = SecretBox.UnwrapForTest(first, key);
        var secondKey = SecretBox.UnwrapForTest(second, key);

        // Then each seal had its own data key, no nonce repeats, and the two ciphertexts differ
        firstKey.Length.ShouldBe(32);
        Convert.ToHexString(firstKey).ShouldNotBe(Convert.ToHexString(secondKey));
        Convert.ToHexString(firstKey).ShouldNotBe(Convert.ToHexString(new byte[32]));
        var nonces = new[] { first.WrapNonce, first.PayloadNonce, second.WrapNonce, second.PayloadNonce };
        nonces.ShouldAllBe(n => n.Length == 12);
        nonces.Select(Convert.ToHexString).Distinct().Count().ShouldBe(4);
        Convert.ToHexString(first.Payload).ShouldNotBe(Convert.ToHexString(second.Payload));
    }

    [Fact]
    public void the_stored_layout_is_pinned()
    {
        // Given a secret with characters outside ASCII, so its UTF-8 is longer than its text
        var secret = "token-\u00e9\u00e8-\u4e2d-0123456789abcdef";
        var key = _files.NewKey();

        // When it is sealed
        var sealedSecret = SecretBox.Seal(secret, Binding(), key);

        // Then each field has the stored length: 12-byte nonces, a 32-byte data key and the secret's UTF-8, each ciphertext
        // with its 16-byte tag. A change here leaves every stored secret unreadable.
        sealedSecret.WrapNonce.Length.ShouldBe(12);
        sealedSecret.WrappedDek.Length.ShouldBe(32 + 16);
        sealedSecret.PayloadNonce.Length.ShouldBe(12);
        sealedSecret.Payload.Length.ShouldBe(System.Text.Encoding.UTF8.GetByteCount(secret) + 16);
        SecretBox.TryOpen(sealedSecret, Binding(), key, out var opened).ShouldBeTrue();
        opened.ShouldBe(secret);
    }

    [Theory]
    [InlineData("WrapNonce", "first")]
    [InlineData("WrapNonce", "last")]
    [InlineData("WrappedDek", "first")]
    [InlineData("WrappedDek", "last")]
    [InlineData("PayloadNonce", "first")]
    [InlineData("PayloadNonce", "last")]
    [InlineData("Payload", "first")]
    [InlineData("Payload", "last")]
    public void a_flipped_bit_anywhere_does_not_open(string field, string where)
    {
        // Given a sealed secret
        var key = _files.NewKey();
        var sealedSecret = SecretBox.Seal(Secret, Binding(), key);

        // When one bit of one field is flipped (the last byte of a ciphertext is in its tag)
        var bytes = Field(sealedSecret, field).ToArray();
        bytes[where == "first" ? 0 : bytes.Length - 1] ^= 0x01;
        var edited = With(sealedSecret, field, bytes);

        // Then it does not open, and nothing is thrown
        SecretBox.TryOpen(edited, Binding(), key, out var secret).ShouldBeFalse();
        secret.ShouldBe("");
    }

    [Theory]
    [InlineData("WrapNonce")]
    [InlineData("WrappedDek")]
    [InlineData("PayloadNonce")]
    [InlineData("Payload")]
    public void a_cut_field_does_not_open_and_does_not_throw(string field)
    {
        // Given a sealed secret
        var key = _files.NewKey();
        var sealedSecret = SecretBox.Seal(Secret, Binding(), key);

        // When one field loses its last byte, and when it is empty
        var cut = With(sealedSecret, field, Field(sealedSecret, field)[..^1]);
        var empty = With(sealedSecret, field, []);

        // Then neither opens, and nothing is thrown
        SecretBox.TryOpen(cut, Binding(), key, out _).ShouldBeFalse();
        SecretBox.TryOpen(empty, Binding(), key, out _).ShouldBeFalse();
    }

    [Fact]
    public void another_key_does_not_open_it_and_does_not_throw()
    {
        // Given a secret sealed under one key
        var key = _files.NewKey();
        var sealedSecret = SecretBox.Seal(Secret, Binding(), key);

        // When it is opened with another key, and with no key at all
        var other = SecretBox.TryOpen(sealedSecret, Binding(), _files.NewKey(), out var secretWithOther);
        var none = SecretBox.TryOpen(sealedSecret, Binding(), _files.AbsentKey(), out var secretWithNone);

        // Then it does not open, and nothing is thrown
        other.ShouldBeFalse();
        secretWithOther.ShouldBe("");
        none.ShouldBeFalse();
        secretWithNone.ShouldBe("");
    }

    [Fact]
    public void nothing_is_sealed_without_a_key()
    {
        // Given no key
        var key = _files.AbsentKey();

        // When a secret is sealed
        // Then it is refused, not stored in some weaker form
        Should.Throw<InvalidOperationException>(() => SecretBox.Seal(Secret, Binding(), key));
    }

    [Theory]
    [InlineData("kind and account", "plain")]
    [InlineData("kind and account", "comma")]
    [InlineData("origins", "plain")]
    [InlineData("origins", "comma")]
    [InlineData("account and origins", "plain")]
    [InlineData("account and origins", "comma")]
    public void the_encoding_cannot_be_confused_by_joining(string where, string joint)
    {
        // Given two bindings whose texts read the same when joined (plainly, or with a comma) but differ
        var (a, b) = (where, joint) switch
        {
            ("kind and account", "plain") => (Binding(kind: "a", account: "bc"), Binding(kind: "ab", account: "c")),
            ("kind and account", "comma") => (Binding(kind: "a,b", account: "c"), Binding(kind: "a", account: "b,c")),
            ("origins", "plain") => (Binding(origins: ["http://a:1", "http://b:2"]), Binding(origins: ["http://a:1http://b:2"])),
            ("origins", "comma") => (Binding(origins: ["http://a:1", "http://b:2"]), Binding(origins: ["http://a:1,http://b:2"])),
            ("account and origins", "plain") => (Binding(account: "x", origins: ["http://a:1"]), Binding(account: "xhttp://a:1", origins: [])),
            ("account and origins", "comma") => (Binding(account: "x", origins: ["http://a:1"]), Binding(account: "x,http://a:1", origins: [])),
            _ => throw new ArgumentOutOfRangeException(nameof(where)),
        };

        // When each is encoded, and a secret sealed under one is opened under the other
        var key = _files.NewKey();
        var opened = SecretBox.TryOpen(SecretBox.Seal(Secret, a, key), b, key, out _);

        // Then the encodings differ and the secret does not open
        Convert.ToHexString(a.Encode()).ShouldNotBe(Convert.ToHexString(b.Encode()));
        opened.ShouldBeFalse();
    }

    [Fact]
    public void the_encoding_is_pinned()
    {
        // Given a binding with known ids, texts and two origins given out of order
        var binding = Binding(origins: ["https://ha.example.com:443", "http://10.0.0.20:8123"]);

        // When it is encoded
        var encoded = binding.Encode();

        // Then it is exactly version 1: the three ids in RFC 4122 byte order, then kind, account, the origin count and
        // the origins sorted ordinal, each text as a 4-byte big-endian length and UTF-8. A change here leaves every
        // stored secret unreadable, so it is a new version, never an edit.
        Convert.ToHexStringLower(encoded).ShouldBe(
            "01" +
            "00112233445566778899aabbccddeeff" + "0102030405060708090a0b0c0d0e0f10" + "f0e0d0c0b0a090807060504030201000" +
            "0000000e" + "686f6d655f617373697374616e74" +
            "00000004" + "486f6d65" +
            "00000002" +
            "00000015" + "687474703a2f2f31302e302e302e32303a38313233" +
            "0000001a" + "68747470733a2f2f68612e6578616d706c652e636f6d3a343433");
    }

    [Fact]
    public void a_secret_sealed_before_identities_still_opens()
    {
        // Given the binding of a connection made before identities: the six members there were, and nothing after them
        var before = new SecretBinding(Org, Owner, ConnectionId, "home_assistant", "Home", ["http://10.0.0.20:8123", "https://ha.example.com:443"]);
        var key = _files.NewKey();
        var sealedSecret = SecretBox.Seal(Secret, before, key);

        // When it is opened with the binding the store builds now, whose identity is absent
        var opened = SecretBox.TryOpen(sealedSecret, Binding(commitName: null, commitEmail: null), key, out var secret);

        // Then it opens, because the encoding is version 1 still, byte for byte (the_encoding_is_pinned holds its bytes)
        opened.ShouldBeTrue();
        secret.ShouldBe(Secret);
        Binding().Encode()[0].ShouldBe((byte)1);
    }

    [Theory]
    [InlineData("the same identity", true)]
    [InlineData("another name", false)]
    [InlineData("another email", false)]
    [InlineData("the name removed", false)]
    [InlineData("the email removed", false)]
    [InlineData("both removed", false)]
    [InlineData("the two swapped", false)]
    public void changing_the_identity_stops_the_secret_opening(string change, bool opens)
    {
        // Given a secret sealed under a connection with a commit identity
        var key = _files.NewKey();
        var sealedSecret = SecretBox.Seal(Secret, Binding(commitName: "octocat", commitEmail: "1+octocat@x.test"), key);

        // When it is opened under a binding that differs in the identity alone
        var other = change switch
        {
            "the same identity" => Binding(commitName: "octocat", commitEmail: "1+octocat@x.test"),
            "another name" => Binding(commitName: "octodog", commitEmail: "1+octocat@x.test"),
            "another email" => Binding(commitName: "octocat", commitEmail: "2+octocat@x.test"),
            "the name removed" => Binding(commitEmail: "1+octocat@x.test"),
            "the email removed" => Binding(commitName: "octocat"),
            "both removed" => Binding(),
            "the two swapped" => Binding(commitName: "1+octocat@x.test", commitEmail: "octocat"),
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        var opened = SecretBox.TryOpen(sealedSecret, other, key, out var secret);

        // Then only the same identity opens it
        opened.ShouldBe(opens, change);
        secret.ShouldBe(opens ? Secret : "");
    }

    [Theory]
    [InlineData("a name added", "octocat", null)]
    [InlineData("an email added", null, "1+octocat@x.test")]
    [InlineData("both added", "octocat", "1+octocat@x.test")]
    [InlineData("an empty name added", "", null)]
    [InlineData("an empty email added", null, "")]
    public void adding_an_identity_stops_the_secret_opening(string change, string? name, string? email)
    {
        // Given a secret sealed under a connection with no commit identity
        var key = _files.NewKey();
        var sealedSecret = SecretBox.Seal(Secret, Binding(), key);

        // Then it does not open once the record has one
        SecretBox.TryOpen(sealedSecret, Binding(commitName: name, commitEmail: email), key, out _).ShouldBeFalse(change);
    }

    [Fact]
    public void the_encoding_with_an_identity_is_pinned()
    {
        // Given a binding with a commit name and no email, and one with both
        var nameOnly = Binding(commitName: "octocat").Encode();
        var both = Binding(commitName: "octocat", commitEmail: "a@b").Encode();

        // Then each is version 2: version 1's fields, then the name and the email, each a length and its UTF-8, an absent one as
        // length -1. A change here leaves every secret sealed with an identity unreadable.
        var fields = Convert.ToHexStringLower(Binding().Encode())[2..];
        Convert.ToHexStringLower(nameOnly).ShouldBe("02" + fields + "00000007" + "6f63746f636174" + "ffffffff");
        Convert.ToHexStringLower(both).ShouldBe("02" + fields + "00000007" + "6f63746f636174" + "00000003" + "614062");
    }

    [Fact]
    public void text_that_is_not_unicode_is_refused_not_blurred()
    {
        // Given two accounts that differ only in a lone surrogate, which a lenient encoder would turn into the same
        // replacement character
        var high = Binding(account: "Home\uD800");
        var low = Binding(account: "Home\uDBFF");

        // When they are encoded, and a secret is opened under one
        var key = _files.NewKey();
        var sealedSecret = SecretBox.Seal(Secret, Binding(), key);

        // Then encoding refuses them, and opening says no instead of throwing
        Should.Throw<ArgumentException>(() => high.Encode());
        Should.Throw<ArgumentException>(() => low.Encode());
        SecretBox.TryOpen(sealedSecret, high, key, out _).ShouldBeFalse();
    }

    private static byte[] Field(SealedSecret s, string field) => field switch
    {
        "WrapNonce" => s.WrapNonce,
        "WrappedDek" => s.WrappedDek,
        "PayloadNonce" => s.PayloadNonce,
        "Payload" => s.Payload,
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private static SealedSecret With(SealedSecret s, string field, byte[] bytes) => field switch
    {
        "WrapNonce" => s with { WrapNonce = bytes },
        "WrappedDek" => s with { WrappedDek = bytes },
        "PayloadNonce" => s with { PayloadNonce = bytes },
        "Payload" => s with { Payload = bytes },
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };
}
