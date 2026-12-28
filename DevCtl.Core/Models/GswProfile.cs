namespace DevCtl.Core.Models;

/// <summary>
/// Non-secret Git / GitHub identity profile shared between `gsw.ps1` and DevCtl
/// via %USERPROFILE%\.config\gsw\accounts.json. Never stores tokens or credentials.
/// </summary>
public sealed record GswProfile(
    string Id,
    string Label,
    string UserName,
    string UserEmail,
    string GhAccount,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<string> AutoMatchOwners,
    IReadOnlyList<string> AutoMatchPathFragments,
    bool IsBuiltIn = false
)
{
    public string DisplaySummary => $"{Label} ({GhAccount})";
}
