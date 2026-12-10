namespace RentNearBy.Core.DTOs.Requests;

public record UpdatePhotoSafetyRequest(bool? Enabled, double? Threshold, string? Reason = null);
