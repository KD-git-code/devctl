namespace DevCtl.Core.Security;

public enum ProjectTrustState
{
    Untrusted,
    Trusted
}

public enum CommandRiskLevel
{
    ReadOnly,
    Mutating,
    Destructive
}

public enum GuardrailDecision
{
    Allow,
    RequireTrustAndConfirm,
    RequireConfirm,
    Deny
}

public sealed record PermissionPromptRequest(
    string Title,
    string ActionSummary,
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    CommandRiskLevel RiskLevel,
    bool RequiresTrustApproval,
    string? ProjectName = null,
    string? GitIdentitySummary = null,
    string? WarningNote = null
)
{
    public string FormattedCommandLine
        => Executable + (Arguments.Count > 0 ? " " + string.Join(" ", Arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)) : "");
}

public enum PermissionPromptOutcome
{
    Cancelled,
    AllowOnce,
    TrustAndAllow
}

public static class TrustPolicy
{
    public static GuardrailDecision Evaluate(
        CommandRiskLevel risk,
        bool executesProjectCode,
        ProjectTrustState trustState)
    {
        if (executesProjectCode && trustState != ProjectTrustState.Trusted)
            return GuardrailDecision.RequireTrustAndConfirm;

        return risk switch
        {
            CommandRiskLevel.ReadOnly => GuardrailDecision.Allow,
            CommandRiskLevel.Mutating => GuardrailDecision.RequireConfirm,
            CommandRiskLevel.Destructive => GuardrailDecision.RequireConfirm,
            _ => GuardrailDecision.Deny
        };
    }
}
