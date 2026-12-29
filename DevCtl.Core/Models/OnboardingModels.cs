namespace DevCtl.Core.Models;

public enum OnboardingWorkspaceMode
{
    IntegrateExisting,
    CreateFresh
}

public enum PythonEnvStrategy
{
    SharedGlobalVenv,
    LocalVenvsOnly,
    Skip
}

public sealed record WorkspacePreviewReport(
    string Path,
    bool Exists,
    int DetectedRepoCount,
    IReadOnlyList<string> TopFolders,
    IReadOnlyList<string> SampleRepos,
    bool HasSharedVenv,
    bool PythonStubShadowed,
    string? DetectedPythonPath
);

public sealed record OnboardingProfileInput(
    string Id,
    string Label,
    string UserName,
    string UserEmail,
    string GhAccount
);

public sealed record OnboardingApplyRequest(
    string DevRoot,
    string VaultsRoot,
    OnboardingWorkspaceMode WorkspaceMode,
    bool CreateCanonicalSubdirs,
    PythonEnvStrategy PythonStrategy,
    GitIdentityMode GitIdentityMode,
    OnboardingProfileInput? PrimaryProfile,
    OnboardingProfileInput? SecondaryProfile,
    IReadOnlyDictionary<string, string> FolderPins,
    IReadOnlyDictionary<string, bool> ConnectorToggles,
    IReadOnlyList<string> ExtraStarterClusterIds,
    bool AnimationsEnabled
);

public sealed record OnboardingApplyResult(
    bool Ok,
    string Summary,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> CreatedDirectories,
    int DetectedRepoCount
);
