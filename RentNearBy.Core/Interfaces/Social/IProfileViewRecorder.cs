namespace RentNearBy.Core.Interfaces.Social;

// One profile view per (viewer, viewed, IST day). Redis only (SET NX, then a queue the drain job empties): never a DB write
// on the request path, never throws, Redis down = the view is not recorded. Never self, never across a block (the profile
// read's own SQL decides whether to call it).
public interface IProfileViewRecorder
{
    void Record(Guid viewerId, Guid viewedId);
}
