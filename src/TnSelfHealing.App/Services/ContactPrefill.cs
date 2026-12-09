using System.Runtime.InteropServices;

namespace TnSelfHealing.App.Services;

/// <summary>Name and email guessed from the Windows account when nothing was saved. Phone is never guessed.</summary>
public interface IContactPrefill
{
    SavedContact Get();
}

public sealed partial class WindowsContactPrefill : IContactPrefill
{
    private const int NameDisplay = 3;
    private const int NameUserPrincipal = 8;

    public SavedContact Get() => new(NameFor(NameDisplay), NameFor(NameUserPrincipal), "");

    private static string NameFor(int format)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "";
        }

        try
        {
            Span<char> buffer = stackalloc char[256];
            uint size = (uint)buffer.Length;
            return GetUserNameExW(format, ref MemoryMarshal.GetReference(buffer), ref size)
                ? new string(buffer[..(int)size])
                : "";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return "";
        }
    }

    [LibraryImport("secur32.dll", EntryPoint = "GetUserNameExW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetUserNameExW(int nameFormat, ref char nameBuffer, ref uint size);
}
