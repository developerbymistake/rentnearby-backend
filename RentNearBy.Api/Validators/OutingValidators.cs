using FluentValidation;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Api.Validators;

// Shape rules of the outing bodies. Every rule's ErrorCode is the wire field of InvalidPlan {field}. Text rules (emoji,
// contact data, lengths after cleaning) and the date / city / venue rules that need "now" or a lookup run in the services.
public sealed class CreateTripRequestValidator : AbstractValidator<CreateTripRequest>
{
    public CreateTripRequestValidator()
    {
        RuleFor(r => r.ClientTripId).NotEqual(Guid.Empty).WithErrorCode(OutingFields.FieldClientTripId);
        RuleFor(r => r.Kind).Must(OutingFields.IsValidKind).WithErrorCode(OutingFields.FieldKind);
        RuleFor(r => r.Visibility).Must(OutingFields.IsValidVisibility).WithErrorCode(OutingFields.FieldVisibility);
        RuleFor(r => r.JoinGender).Must(OutingFields.IsValidJoinGender).WithErrorCode(OutingFields.FieldJoinGender);
        RuleFor(r => r.Seats).Must(OutingFields.IsValidSeats).WithErrorCode(OutingFields.FieldSeats);
        RuleFor(r => r.Title).NotNull().MaximumLength(OutingLimits.TitleMax * 4).WithErrorCode(OutingFields.FieldTitle);
        RuleFor(r => r.About).MaximumLength(OutingLimits.AboutMax * 4).WithErrorCode(OutingFields.FieldAbout);

        When(r => r.Kind == OutingKinds.WirePlan, () =>
        {
            RuleFor(r => r.CityKey).NotNull().GreaterThan(0).WithErrorCode(OutingFields.FieldCityKey);
            RuleFor(r => r.When).NotNull().WithErrorCode(OutingFields.FieldWhen);
            RuleFor(r => r.EventAt).Null().WithErrorCode(OutingFields.FieldEventAt);
            RuleFor(r => r.DevicePoint).Null().WithErrorCode(OutingFields.FieldDevicePoint);
        });
        When(r => r.Kind == OutingKinds.WireEvent, () =>
        {
            RuleFor(r => r.EventAt).NotNull().WithErrorCode(OutingFields.FieldEventAt);
            RuleFor(r => r.CityKey).NotNull().GreaterThan(0).WithErrorCode(OutingFields.FieldCityKey);
            RuleFor(r => r.DevicePoint).NotNull().WithErrorCode(OutingFields.FieldDevicePoint);
            RuleFor(r => r.DevicePoint!).Must(p => p.Latitude is { } lat && p.Longitude is { } lng && OutingFields.IsValidCoordinates(lat, lng))
                .When(r => r.DevicePoint is not null).WithErrorCode(OutingFields.FieldDevicePoint);
            RuleFor(r => r.When).Null().WithErrorCode(OutingFields.FieldWhen);
        });
        When(r => r.Kind == OutingKinds.WireRide, () =>
        {
            RuleFor(r => r.When).Null().WithErrorCode(OutingFields.FieldWhen);
            RuleFor(r => r.DevicePoint).Null().WithErrorCode(OutingFields.FieldDevicePoint);
            RuleFor(r => r.EventAt).NotNull().WithErrorCode(OutingFields.FieldEventAt);
            RuleFor(r => r.CityKey).NotNull().WithErrorCode(OutingFields.FieldCityKey).GreaterThan(0).WithErrorCode(OutingFields.FieldCityKey);
        });
        When(r => r.Kind is OutingKinds.WireEvent or OutingKinds.WireRide, () =>
        {
            RuleFor(r => r.Meet).NotNull().WithErrorCode(OutingFields.FieldMeet);
            RuleFor(r => r.Meet!).Must(m => OutingFields.IsValidMeetPoint(m.Latitude, m.Longitude))
                .When(r => r.Meet is not null).WithErrorCode(OutingFields.FieldMeet);
            RuleFor(r => r.Meet!.Name).NotEmpty().WithErrorCode(OutingFields.FieldMeet).MaximumLength(OutingLimits.MeetNameMax * 4)
                .When(r => r.Meet is not null).WithErrorCode(OutingFields.FieldMeet);
            RuleFor(r => r.Meet!.Landmark).NotEmpty().WithErrorCode(OutingFields.FieldMeetLandmark).MaximumLength(OutingLimits.MeetLandmarkMax * 4)
                .When(r => r.Meet is not null).WithErrorCode(OutingFields.FieldMeetLandmark);
        });
        RuleFor(r => r.Meet).Null().When(r => r.Kind == OutingKinds.WirePlan).WithErrorCode(OutingFields.FieldMeet);
    }
}

public sealed class UpdateTripRequestValidator : AbstractValidator<UpdateTripRequest>
{
    public UpdateTripRequestValidator()
    {
        RuleFor(r => r.Version).GreaterThan(0).WithErrorCode(OutingFields.FieldVersion);
        RuleFor(r => r.Title).MaximumLength(OutingLimits.TitleMax * 4).WithErrorCode(OutingFields.FieldTitle);
        RuleFor(r => r.About).MaximumLength(OutingLimits.AboutMax * 4).WithErrorCode(OutingFields.FieldAbout);
        RuleFor(r => r.Seats!.Value).Must(OutingFields.IsValidSeats).When(r => r.Seats is not null).WithErrorCode(OutingFields.FieldSeats);
    }
}

public sealed class PutPlacesRequestValidator : AbstractValidator<PutPlacesRequest>
{
    public PutPlacesRequestValidator()
    {
        RuleFor(r => r.Version).GreaterThanOrEqualTo(0).WithErrorCode(OutingFields.FieldVersion);
        RuleFor(r => r.Places).NotNull().Must(p => p.Count <= OutingLimits.MaxPlaces).WithErrorCode(OutingFields.FieldPlaces);
        RuleForEach(r => r.Places).Must(p => !string.IsNullOrWhiteSpace(p.SpotId) && p.SpotId.Length <= OutingLimits.SpotIdMax)
            .WithErrorCode(OutingFields.FieldPlaces);
        RuleForEach(r => r.Places).Must(p => p.Day is null or (>= 1 and <= OutingLimits.MaxDayNumber)).WithErrorCode(OutingFields.FieldDay);
    }
}

public sealed class NearestCityRequestValidator : AbstractValidator<NearestCityRequest>
{
    public NearestCityRequestValidator()
    {
        RuleFor(r => r).Must(r => OutingFields.IsValidCoordinates(r.Latitude, r.Longitude)).WithErrorCode(OutingFields.FieldDevicePoint);
    }
}
