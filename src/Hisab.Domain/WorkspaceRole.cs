namespace Hisab.Domain;

/// Roles within a workspace. Stored as lowercase text in workspace_members.role.
/// Owner: everything, including member management. Finance: upload + resolve
/// exceptions. Viewer: read-only.
public enum WorkspaceRole { Owner, Finance, Viewer }

public static class WorkspaceRoles
{
    public static string ToDbString(this WorkspaceRole role) => role switch
    {
        WorkspaceRole.Owner => "owner",
        WorkspaceRole.Finance => "finance",
        WorkspaceRole.Viewer => "viewer",
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };

    public static bool TryParse(string? value, out WorkspaceRole role)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "owner": role = WorkspaceRole.Owner; return true;
            case "finance": role = WorkspaceRole.Finance; return true;
            case "viewer": role = WorkspaceRole.Viewer; return true;
            default: role = default; return false;
        }
    }

    /// Finance and above can mutate money data; viewers are read-only.
    public static bool CanWrite(this WorkspaceRole role) => role != WorkspaceRole.Viewer;
}
