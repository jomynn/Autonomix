using Autonomix.Platform.Persistence;

namespace Autonomix.Platform.Agents;

public enum ToolKind { Read, Write, Execute, Review, Delegate }

public static class ToolNames
{
    public const string ListFiles = "list_files";
    public const string ReadFile = "read_file";
    public const string SearchFiles = "search_files";
    public const string WriteFile = "write_file";
    public const string ReplaceInFile = "replace_in_file";
    public const string RunProfile = "run_profile";
    public const string GetDiff = "get_diff";
    public const string GetVerification = "get_verification";
    public const string SubmitReview = "submit_review";
    public const string HandOff = "hand_off";

    public static readonly IReadOnlyDictionary<string, ToolKind> Kinds = new Dictionary<string, ToolKind>
    {
        [ListFiles] = ToolKind.Read,
        [ReadFile] = ToolKind.Read,
        [SearchFiles] = ToolKind.Read,
        [GetDiff] = ToolKind.Read,
        [GetVerification] = ToolKind.Read,
        [WriteFile] = ToolKind.Write,
        [ReplaceInFile] = ToolKind.Write,
        [RunProfile] = ToolKind.Execute,
        [SubmitReview] = ToolKind.Review,
        [HandOff] = ToolKind.Delegate,
    };

    /// <summary>
    /// Role ceilings. They are checked when an agent is saved and again on every tool call,
    /// so a stored grant can never exceed what the role allows.
    /// </summary>
    public static bool RoleMayUse(AgentRole role, string tool) =>
        Kinds.TryGetValue(tool, out var kind) && role switch
        {
            AgentRole.Reviewer => kind is ToolKind.Read or ToolKind.Review,
            AgentRole.Developer => kind is not ToolKind.Review and not ToolKind.Delegate,
            _ => kind is not ToolKind.Review,
        };
}
