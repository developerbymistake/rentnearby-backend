namespace RentNearBy.Infrastructure.Services.PhotoSafety;

// The photo is refused: 422 PhotoRejected.
public sealed class PhotoRejectedException : Exception
{
    public const string ErrorType = "PhotoRejected";
    public const string UserMessage = "Please choose another photo";

    public PhotoRejectedException(IReadOnlyList<string>? photos = null) : base(UserMessage) => Photos = photos;

    // In a batch: the form names of every refused photo (new1..new3). Null for a single upload.
    public IReadOnlyList<string>? Photos { get; }
}

// The check is configured but could not run: 503 PhotoCheckUnavailable + Retry-After. A photo never passes unchecked.
public sealed class PhotoCheckUnavailableException : Exception
{
    public const string ErrorType = "PhotoCheckUnavailable";
    public const string UserMessage = "Could not check the photo. Please try again.";
    public const int RetryAfterSeconds = 10;

    public PhotoCheckUnavailableException(string reason, Exception? inner = null) : base(reason, inner) { }
}
