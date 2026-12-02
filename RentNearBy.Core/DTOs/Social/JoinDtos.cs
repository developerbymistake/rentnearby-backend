namespace RentNearBy.Core.DTOs.Social;

// POST /trips/join-requests/{requestId}/accept. Rows, bodies and results of the join flow are in DTOs.Outings
// (JoinRequestBody, JoinResultDto, JoinRequestRowDto).
public class JoinAcceptedDto
{
    public Guid MemberId { get; set; }
    public int SeatsLeft { get; set; }
    public Guid RoomId { get; set; }
}
