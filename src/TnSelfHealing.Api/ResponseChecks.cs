namespace TnSelfHealing.Api;

/// <summary>Rejects an explicit JSON null in a required reference field, which JsonRequired lets through.</summary>
internal static class ResponseChecks
{
    public static bool IsComplete(ManifestResponse manifest) =>
        manifest.MinClientVersion is not null
        && manifest.Playbooks is not null
        && manifest.Playbooks.All(IsComplete);

    private static bool IsComplete(PlaybookEntry playbook) =>
        playbook is not null
        && playbook.Id is not null
        && playbook.Label is not null
        && playbook.Category is not null
        && playbook.Cw is { Type: not null, SubType: not null, Item: not null }
        && playbook.Steps is not null
        && playbook.Steps.All(step => step is { Say: not null });
}
