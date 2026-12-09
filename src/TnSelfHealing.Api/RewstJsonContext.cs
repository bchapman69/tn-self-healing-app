using System.Text.Json.Serialization;

namespace TnSelfHealing.Api;

/// <summary>
/// The only serializer for Rewst payloads. Source-generated because the release build is
/// Native AOT and trimmed, where reflection-based System.Text.Json does not work.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OkResponse))]
[JsonSerializable(typeof(ManifestRequest))]
[JsonSerializable(typeof(ManifestResponse))]
[JsonSerializable(typeof(SessionStartRequest))]
[JsonSerializable(typeof(SessionStartResponse))]
[JsonSerializable(typeof(SessionStepRequest))]
[JsonSerializable(typeof(SessionActionRequest))]
[JsonSerializable(typeof(SessionActionResponse))]
[JsonSerializable(typeof(SessionActionStatusRequest))]
[JsonSerializable(typeof(SessionActionStatusResponse))]
[JsonSerializable(typeof(SessionCloseRequest))]
public sealed partial class RewstJsonContext : JsonSerializerContext;
