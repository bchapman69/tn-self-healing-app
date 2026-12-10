using System.Text.Json;
using System.Text.Json.Serialization;

namespace TnSelfHealing.Api;

/// <summary>Writes enum members as their lowercase names ("local", "fixed") and rejects numbers.</summary>
public sealed class LowercaseEnumConverter<T>()
    : JsonStringEnumConverter<T>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    where T : struct, Enum;

/// <summary>Where a playbook step runs.</summary>
[JsonConverter(typeof(LowercaseEnumConverter<RunKind>))]
public enum RunKind
{
    /// <summary>In the app, as the logged-in user.</summary>
    Local,

    /// <summary>The SYSTEM network reset scheduled task.</summary>
    Task,

    /// <summary>A named action sent to <c>session/action</c>.</summary>
    Rewst,
}

[JsonConverter(typeof(LowercaseEnumConverter<StepStatus>))]
public enum StepStatus
{
    Started,
    Success,
    Failed,
}

[JsonConverter(typeof(LowercaseEnumConverter<ActionState>))]
public enum ActionState
{
    Pending,
    Success,
    Failed,
}

[JsonConverter(typeof(LowercaseEnumConverter<SessionOutcome>))]
public enum SessionOutcome
{
    Fixed,
    Escalated,
    Abandoned,
}
