using System;
using System.Security.Cryptography;
using MeshWeaver.Mesh.Security;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The post-quantum hybrid envelope (ECDH P-256 + ML-KEM-768) and its negotiation. The cases that seal a hybrid need
/// the operating system's ML-KEM. They skip only off Linux: portals run on Linux, so a Linux host without it fails here.
/// </summary>
public class HybridSecretEnvelopeTest
{
    private const string Secret = "a-secret-that-must-not-travel-in-the-clear";
    private const string Context = "globex|Some--Object";
    private const string NoMlKem = "this operating system offers no ML-KEM";

    [Fact]
    public void AHybridEnvelope_OpensWithBothKeys_AndSurvivesTheWire()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() && !SecretEnvelope.HybridSupported, NoMlKem);
        var (pub, priv) = SecretEnvelope.GenerateKeyPair();
        var (kemPub, kemSeed) = SecretEnvelope.GenerateMlKemKeyPair();

        var envelope = SecretEnvelope.Seal(Secret, pub, kemPub, "k1", Context);
        Assert.Equal(SecretEnvelope.HybridVersion, envelope.Version);

        var read = SecretEnvelope.TryParse(envelope.ToJson());
        Assert.NotNull(read);
        Assert.Equal(Secret, read.Unseal(priv, kemSeed, Context));
    }

    [Fact]
    public void AHybridEnvelope_NeedsBothPrivateKeys_AndTheSameContext()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() && !SecretEnvelope.HybridSupported, NoMlKem);
        var (pub, priv) = SecretEnvelope.GenerateKeyPair();
        var (_, otherPriv) = SecretEnvelope.GenerateKeyPair();
        var (kemPub, kemSeed) = SecretEnvelope.GenerateMlKemKeyPair();
        var (_, otherSeed) = SecretEnvelope.GenerateMlKemKeyPair();
        var envelope = SecretEnvelope.Seal(Secret, pub, kemPub, "k1", Context);

        Assert.Null(envelope.Unseal(priv, Context));
        Assert.Null(envelope.Unseal(priv, otherSeed, Context));
        Assert.Null(envelope.Unseal(otherPriv, kemSeed, Context));
        Assert.Null(envelope.Unseal(priv, kemSeed, "fabrikam|Some--Object"));
        Assert.Null((envelope with { KeyId = "k2" }).Unseal(priv, kemSeed, Context));
    }

    [Fact]
    public void AHybridEnvelope_CannotBeDowngraded_OrItsMlKemPartAltered()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() && !SecretEnvelope.HybridSupported, NoMlKem);
        var (pub, priv) = SecretEnvelope.GenerateKeyPair();
        var (kemPub, kemSeed) = SecretEnvelope.GenerateMlKemKeyPair();
        var envelope = SecretEnvelope.Seal(Secret, pub, kemPub, "k1", Context);

        var stripped = envelope with { Version = SecretEnvelope.CurrentVersion, MlKemCiphertext = null };
        Assert.Null(stripped.Unseal(priv, kemSeed, Context));
        Assert.Null((envelope with { MlKemCiphertext = null }).Unseal(priv, kemSeed, Context));

        var bytes = Convert.FromBase64String(envelope.MlKemCiphertext!);
        bytes[0] ^= 1;
        Assert.Null((envelope with { MlKemCiphertext = Convert.ToBase64String(bytes) }).Unseal(priv, kemSeed, Context));
    }

    [Fact]
    public void TheLargestSecret_StillFitsTheWireBound_AsAHybrid()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() && !SecretEnvelope.HybridSupported, NoMlKem);
        var (pub, priv) = SecretEnvelope.GenerateKeyPair();
        var (kemPub, kemSeed) = SecretEnvelope.GenerateMlKemKeyPair();
        var largest = new string('x', SecretEnvelope.MaxPlaintextBytes);

        var json = SecretEnvelope.Seal(largest, pub, kemPub, new string('k', 64), Context).ToJson();
        Assert.InRange(json.Length, 1, SecretEnvelope.MaxWireChars);
        Assert.Equal(largest, SecretEnvelope.TryParse(json)!.Unseal(priv, kemSeed, Context));
    }

    [Fact]
    public void WithoutAnMlKemKey_TheEnvelopeIsVersionOne_AndItsWireFormIsUnchanged()
    {
        var (pub, priv) = SecretEnvelope.GenerateKeyPair();
        var envelope = SecretEnvelope.Seal(Secret, pub, null, "k1", Context);
        Assert.Equal(1, envelope.Version);
        Assert.DoesNotContain("kem", System.Text.Json.Nodes.JsonNode.Parse(envelope.ToJson())!.AsObject().Select(p => p.Key));
        Assert.Equal(Secret, envelope.Unseal(priv, Context));
        Assert.Equal(Secret, envelope.Unseal(priv, null, Context));
    }

    /// <summary>
    /// An envelope sealed by the version 1 code BEFORE the hybrid existed, recomputed here from primitives: the new
    /// reader must derive the same key and the same associated data, or every value in flight stops opening.
    /// </summary>
    [Fact]
    public void AnEnvelopeFromTheOldWriter_StillOpens()
    {
        var (pub, priv) = SecretEnvelope.GenerateKeyPair();
        using var recipient = ECDiffieHellman.Create();
        recipient.ImportSubjectPublicKeyInfo(pub, out _);
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var epk = ephemeral.ExportSubjectPublicKeyInfo();
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, ephemeral.DeriveRawSecretAgreement(recipient.PublicKey), 32,
            salt, "mw-secret-envelope v1"u8.ToArray());
        byte[] Field(byte[] value) => [0, 0, (byte)(value.Length >> 8), (byte)value.Length, .. value];
        byte[] aad = [.. "mw-secret-envelope v1"u8, .. Field("k1"u8.ToArray()),
            .. Field(System.Text.Encoding.UTF8.GetBytes(Context)), .. Field(epk)];
        var plain = System.Text.Encoding.UTF8.GetBytes(Secret);
        var ct = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plain, ct, tag, aad);

        var old = new SecretEnvelope(1, "k1", Convert.ToBase64String(epk), Convert.ToBase64String(salt),
            Convert.ToBase64String(nonce), Convert.ToBase64String(ct), Convert.ToBase64String(tag));
        Assert.Equal(Secret, SecretEnvelope.TryParse(old.ToJson())!.Unseal(priv, Context));
    }

    [Fact]
    public void AMalformedMlKemKey_Throws_AndNeverDowngrades()
    {
        var (pub, _) = SecretEnvelope.GenerateKeyPair();
        Assert.Throws<ArgumentException>(() => SecretEnvelope.Seal(Secret, pub, [1, 2, 3], "k1", Context));
    }

    [Fact]
    public void AKeyWithoutAnMlKemHalf_IsRotatedOnlyWhereOneCanBeMinted()
    {
        var old = new SecretSealingKey { CurrentId = "k0" };
        Assert.True(SecretSealingKeyService.LacksHybrid(old, hybridSupported: true));
        Assert.False(SecretSealingKeyService.LacksHybrid(old, hybridSupported: false));
        Assert.False(SecretSealingKeyService.LacksHybrid(old with { CurrentMlKemPublicKey = "AQ==" }, hybridSupported: true));
    }

    [Fact]
    public void ARetiredKey_KeepsItsMlKemHalfForTheWindow_AndLosesItAsATombstone()
    {
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var grace = TimeSpan.FromDays(7);
        var k0 = new SecretSealingKey { CurrentId = "k0", ProtectedCurrentPrivateKey = "enc:p0", ProtectedCurrentMlKemPrivateKey = "enc:m0" };
        var k1 = k0.RotatedTo(new SecretSealingKey { CurrentId = "k1", ProtectedCurrentPrivateKey = "enc:p1", ProtectedCurrentMlKemPrivateKey = "enc:m1" }, now, grace);

        Assert.Equal("enc:m1", k1.ProtectedMlKemPrivateKeyFor("k1", now));
        Assert.Equal("enc:m0", k1.ProtectedMlKemPrivateKeyFor("k0", now.AddDays(6)));
        Assert.Null(k1.ProtectedMlKemPrivateKeyFor("k0", now.AddDays(8)));

        var k2 = k1.RotatedTo(new SecretSealingKey { CurrentId = "k2", ProtectedCurrentPrivateKey = "enc:p2" }, now.AddDays(8), grace);
        Assert.DoesNotContain(k2.Retired, r => r.Id == "k0" && (r.ProtectedPrivateKey != "" || r.ProtectedMlKemPrivateKey != ""));
        Assert.Null(k2.ProtectedMlKemPrivateKeyFor("k2", now.AddDays(8)));
    }
}
