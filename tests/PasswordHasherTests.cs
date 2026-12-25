using Friheim.Api;
using Xunit;

public class PasswordHasherTests
{
    [Fact]
    public void HashIsArgon2idPhcAndVerifies()
    {
        var hash = PasswordHasher.Hash("correct horse battery staple");
        Assert.StartsWith("$argon2id$v=19$m=19456,t=2,p=1$", hash);
        Assert.True(PasswordHasher.Verify("correct horse battery staple", hash));
        Assert.False(PasswordHasher.Verify("wrong password", hash));
    }

    [Fact]
    public void SamePasswordGetsDifferentSalts()
    {
        Assert.NotEqual(PasswordHasher.Hash("same-password"), PasswordHasher.Hash("same-password"));
    }

    [Fact]
    public void VerifiesLibargon2EncodedHash()
    {
        // Produced by libargon2 argon2id_hash_encoded (the login-server
        // verifier) for "panel-test-pass": cross-implementation proof.
        const string encoded =
            "$argon2id$v=19$m=19456,t=2,p=1$AAECAwQFBgcICQoLDA0ODw$F4XwW7THYmBobg3Ie30N9dKOanCcKAqjPU6/ox2KA3M";
        Assert.True(PasswordHasher.Verify("panel-test-pass", encoded));
        Assert.False(PasswordHasher.Verify("panel-test-pasx", encoded));
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain-text-password")]
    [InlineData("$argon2id$v=19$m=999999999,t=2,p=1$AAAA$AAAA")]
    [InlineData("$argon2i$v=19$m=19456,t=2,p=1$AAECAwQFBgcICQoLDA0ODw$F4XwW7THYmBobg3Ie30N9dKOanCcKAqjPU6/ox2KA3M")]
    public void RejectsMalformedOrAbsurdHashes(string encoded) =>
        Assert.False(PasswordHasher.Verify("panel-test-pass", encoded));
}
