using System.Text;
using TnSelfHealing.App.ViewModels;

namespace Core.Tests;

public sealed class AppReleaseTests
{
    [Fact]
    public void A_release_build_of_the_app_has_no_dev_mode_types_or_settings()
    {
#if DEBUG
        // Dev mode exists in Debug builds on purpose; the check is about the Release assembly.
        Assert.Contains(typeof(MainViewModel).Assembly.GetTypes(), t => t.Namespace == "TnSelfHealing.App.Dev");
#else
        var assembly = typeof(MainViewModel).Assembly;

        Assert.DoesNotContain(assembly.GetTypes(), t => t.Namespace?.Contains(".Dev", StringComparison.Ordinal) == true);

        // The dev switch and its environment variables are string literals; none may be in the file.
        var bytes = File.ReadAllBytes(assembly.Location);
        Assert.False(Contains(bytes, Encoding.Unicode.GetBytes("TNSH_")), "A TNSH_ dev setting is compiled into the release assembly.");
#endif
    }

#if !DEBUG
    private static bool Contains(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;
#endif
}
