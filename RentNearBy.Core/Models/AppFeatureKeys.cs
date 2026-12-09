namespace RentNearBy.Core.Models;

public static class AppFeatureKeys
{
    public const string PaymentEnabled = "PAYMENT_ENABLED";
    public const string TripExecutionEnabled = "TRIP_EXECUTION_ENABLED";
    public const string MapDiscoveryEnabled = "MAP_DISCOVERY_ENABLED";
    // Kill switches of the photo check; both start OFF (stop new attempts / stop enforcing the gate).
    public const string FaceVerifyEnabled = "FACE_VERIFY_ENABLED";
    public const string FaceGate = "FACE_GATE";
}
