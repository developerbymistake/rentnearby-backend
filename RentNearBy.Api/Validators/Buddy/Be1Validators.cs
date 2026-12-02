using FluentValidation;
using RentNearBy.Core.DTOs.Friends;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Friends;

namespace RentNearBy.Api.Validators.Buddy;

public class FindFriendRequestValidator : AbstractValidator<FindFriendRequest>
{
    public FindFriendRequestValidator()
    {
        RuleFor(x => x.Query).NotEmpty().WithMessage("Enter a username.")
            .MaximumLength(BuddyLimits.FindQueryMax).WithMessage("Enter a username.");
        RuleFor(x => x.Source).Must(s => s is null || FriendRequestSources.FromWire(s) is not null).WithMessage("Invalid source.");
    }
}

public class SendFriendRequestBodyValidator : AbstractValidator<SendFriendRequestBody>
{
    public SendFriendRequestBodyValidator()
    {
        RuleFor(x => x.ToUserId).NotEmpty().WithMessage("Pick a person.");
        RuleFor(x => x.ClientRequestId).NotEmpty().WithMessage("Missing request id.");
        RuleFor(x => x.Source).Must(s => s is null || FriendRequestSources.FromWire(s) is not null).WithMessage("Invalid source.");
    }
}

public class BlockPersonRequestValidator : AbstractValidator<BlockPersonRequest>
{
    public BlockPersonRequestValidator()
    {
        RuleFor(x => x.Context).Must(c => c is null || UserReportContexts.All.Contains(c)).WithMessage("Invalid context.");
        When(x => x.AlsoReport is not null, () =>
        {
            RuleFor(x => x.AlsoReport!.Note).MaximumLength(BuddyLimits.ReportNoteMax)
                .WithMessage($"Keep the note under {BuddyLimits.ReportNoteMax} characters.");
        });
    }
}

public class ReportPersonRequestValidator : AbstractValidator<ReportPersonRequest>
{
    public ReportPersonRequestValidator()
    {
        RuleFor(x => x.Note).MaximumLength(BuddyLimits.ReportNoteMax)
            .WithMessage($"Keep the note under {BuddyLimits.ReportNoteMax} characters.");
        RuleFor(x => x.Context).Must(c => c is null || UserReportContexts.All.Contains(c)).WithMessage("Invalid context.");
    }
}
