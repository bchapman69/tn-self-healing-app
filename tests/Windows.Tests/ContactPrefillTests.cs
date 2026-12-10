using System.Runtime.Versioning;
using TnSelfHealing.App.Services;

namespace Windows.Tests;

[SupportedOSPlatform("windows")]
public sealed class ContactPrefillTests
{
    [Fact]
    public void The_real_account_lookup_returns_without_throwing_and_never_guesses_a_phone()
    {
        // A local runner account may have no display name or UPN; the lookup then yields blanks.
        var contact = new WindowsContactPrefill().Get();

        Assert.NotNull(contact.Name);
        Assert.NotNull(contact.Email);
        Assert.Equal("", contact.Phone);
    }
}
