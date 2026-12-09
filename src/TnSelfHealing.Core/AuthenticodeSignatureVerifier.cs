using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TnSelfHealing.Core;

/// <summary>
/// WinVerifyTrust (the Authenticode chain and file hash) plus a check that the signing certificate
/// is one of the pinned publisher's. Exercised on Windows only.
/// </summary>
/// <param name="pinnedThumbprints">
/// Leaf-certificate thumbprints that may sign scripts. A set, so a renewed certificate can be added
/// to the app before the old one expires.
/// </param>
[SupportedOSPlatform("windows")]
public sealed partial class AuthenticodeSignatureVerifier(IEnumerable<string> pinnedThumbprints) : ISignatureVerifier
{
    private const uint UiNone = 2;
    private const uint RevokeNone = 0;
    private const uint ChoiceFile = 1;
    private const uint StateVerify = 1;
    private const uint StateClose = 2;
    private const uint CacheOnlyUrlRetrieval = 0x1000;

    // WINTRUST_ACTION_GENERIC_VERIFY_V2
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private readonly HashSet<string> _pinned = pinnedThumbprints
        .Select(Normalize)
        .Where(t => t.Length > 0)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public bool Verify(string path)
    {
        if (!File.Exists(path) || _pinned.Count == 0)
        {
            return false;
        }

        return ChainIsValid(path) && SignerIsPinned(path);
    }

    private static bool ChainIsValid(string path)
    {
        var pathPointer = Marshal.StringToHGlobalUni(path);
        var filePointer = Marshal.AllocHGlobal(Unsafe.SizeOf<WinTrustFileInfo>());
        var action = GenericVerifyV2;
        var data = new WinTrustData
        {
            Size = (uint)Unsafe.SizeOf<WinTrustData>(),
            UiChoice = UiNone,
            RevocationChecks = RevokeNone,
            UnionChoice = ChoiceFile,
            File = filePointer,
            StateAction = StateVerify,
            ProviderFlags = CacheOnlyUrlRetrieval,
        };

        try
        {
            Marshal.StructureToPtr(
                new WinTrustFileInfo { Size = (uint)Unsafe.SizeOf<WinTrustFileInfo>(), FilePath = pathPointer },
                filePointer,
                fDeleteOld: false);

            // INVALID_HANDLE_VALUE as the window handle means "no UI".
            var result = WinVerifyTrust(new IntPtr(-1), in action, ref data);

            data.StateAction = StateClose;
            _ = WinVerifyTrust(new IntPtr(-1), in action, ref data);
            return result == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(filePointer);
            Marshal.FreeHGlobal(pathPointer);
        }
    }

    private bool SignerIsPinned(string path)
    {
        try
        {
            using var signer = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
            return _pinned.Contains(Normalize(signer.Thumbprint));
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static string Normalize(string thumbprint) => thumbprint.Replace(" ", "", StringComparison.Ordinal);

    [LibraryImport("wintrust.dll")]
    private static partial int WinVerifyTrust(IntPtr window, in Guid action, ref WinTrustData data);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public uint Size;
        public IntPtr FilePath;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }
}
