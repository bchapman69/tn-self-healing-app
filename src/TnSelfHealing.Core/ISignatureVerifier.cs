namespace TnSelfHealing.Core;

public interface ISignatureVerifier
{
    /// <summary>True only when the file at <paramref name="path"/> carries a valid signature from the pinned publisher.</summary>
    bool Verify(string path);
}
