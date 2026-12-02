namespace RentNearBy.Core.Models.Outings;

// What the caller is to one outing, with block and privacy already applied. None = not visible: the route answers 404.
public enum OutingRole
{
    None = 0,
    Owner = 1,
    Joined = 2,
    Invitee = 3,
    Visitor = 4,
}

// The answer of IOutingAccess.RoleAsync. FriendOfOwner drives canJoin on a friends outing (one tap, no request).
public sealed record OutingAccess(OutingRole Role, bool FriendOfOwner, string Visibility, bool Hidden, bool Locked, string State)
{
    public static readonly OutingAccess NotVisible = new(OutingRole.None, false, OutingVisibilities.InviteOnly, false, false, OutingStates.Deleted);

    public bool CanSee => Role != OutingRole.None;

    public bool IsMember => Role is OutingRole.Owner or OutingRole.Joined;

    public string? ViewerRole => Role switch
    {
        OutingRole.Owner => OutingViewerRoles.Owner,
        OutingRole.Joined => OutingViewerRoles.Member,
        OutingRole.Invitee => OutingViewerRoles.Invitee,
        OutingRole.Visitor => OutingViewerRoles.Visitor,
        _ => null,
    };
}
