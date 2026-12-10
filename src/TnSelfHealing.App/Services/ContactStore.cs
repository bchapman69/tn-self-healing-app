using System.Text.Json;
using System.Text.Json.Serialization;

namespace TnSelfHealing.App.Services;

public sealed record SavedContact(string Name, string Email, string Phone);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SavedContact))]
internal sealed partial class ContactJsonContext : JsonSerializerContext;

/// <summary>The contact details from the last run, so the user does not retype them.</summary>
public interface IContactStore
{
    SavedContact? Load();

    void Save(SavedContact contact);
}

public sealed class FileContactStore(string path) : IContactStore
{
    public SavedContact? Load()
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path), ContactJsonContext.Default.SavedContact);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Save(SavedContact contact)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, JsonSerializer.Serialize(contact, ContactJsonContext.Default.SavedContact));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not being able to remember the details is not worth interrupting the user for.
        }
    }
}
