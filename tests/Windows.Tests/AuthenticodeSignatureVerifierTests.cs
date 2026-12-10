using System.Runtime.Versioning;
using TnSelfHealing.Core;

namespace Windows.Tests;

[SupportedOSPlatform("windows")]
public sealed class AuthenticodeSignatureVerifierTests(SigningFixture fixture) : IClassFixture<SigningFixture>
{
    private const string Body = "Write-Output 'AAAA marker'\nexit 0\n";

    private string Script(string name)
    {
        var path = fixture.NewScriptPath(name);
        File.WriteAllText(path, Body);
        return path;
    }

    [Fact]
    public void A_script_signed_by_the_trusted_certificate_passes_when_its_thumbprint_is_pinned()
    {
        var path = fixture.SignWithTrusted(Script("pinned.ps1"));

        Assert.True(new AuthenticodeSignatureVerifier([fixture.TrustedThumbprint]).Verify(path));
    }

    [Fact]
    public void A_pinned_thumbprint_may_be_lowercase_and_spaced()
    {
        var path = fixture.SignWithTrusted(Script("spaced.ps1"));
        var spaced = string.Join(' ', fixture.TrustedThumbprint.ToLowerInvariant().Chunk(4).Select(c => new string(c)));

        Assert.True(new AuthenticodeSignatureVerifier([spaced]).Verify(path));
    }

    [Fact]
    public void A_validly_signed_script_is_rejected_when_the_signer_is_not_pinned()
    {
        var path = fixture.SignWithTrusted(Script("not-pinned.ps1"));

        Assert.False(new AuthenticodeSignatureVerifier([fixture.UntrustedThumbprint]).Verify(path));
    }

    [Fact]
    public void An_empty_pin_list_rejects_everything()
    {
        var path = fixture.SignWithTrusted(Script("empty-pins.ps1"));

        Assert.False(new AuthenticodeSignatureVerifier([]).Verify(path));
    }

    [Fact]
    public void An_unsigned_script_is_rejected_even_with_the_pin()
    {
        var path = Script("unsigned.ps1");

        Assert.False(new AuthenticodeSignatureVerifier([fixture.TrustedThumbprint]).Verify(path));
    }

    [Fact]
    public void A_script_changed_by_one_byte_after_signing_is_rejected()
    {
        var path = fixture.SignWithTrusted(Script("tampered.ps1"));
        var verifier = new AuthenticodeSignatureVerifier([fixture.TrustedThumbprint]);
        Assert.True(verifier.Verify(path));

        SigningFixture.TamperWith(path, "AAAA");

        Assert.False(verifier.Verify(path));
    }

    [Fact]
    public void A_script_signed_by_a_certificate_the_machine_does_not_trust_is_rejected_even_when_pinned()
    {
        var path = fixture.SignWithUntrusted(Script("untrusted.ps1"));

        Assert.False(new AuthenticodeSignatureVerifier([fixture.UntrustedThumbprint]).Verify(path));
    }

    [Fact]
    public void A_missing_file_is_rejected()
    {
        var path = fixture.NewScriptPath("missing.ps1");

        Assert.False(new AuthenticodeSignatureVerifier([fixture.TrustedThumbprint]).Verify(path));
    }
}
