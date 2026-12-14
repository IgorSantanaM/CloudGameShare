using CloudGameShare.GamingSession.Application.Features.Sessions.Queries.GetActiveSession;
using FluentValidation;

namespace CloudGameShare.GamingSession.Application.Features.Sessions.Validators;

public sealed class GetActiveSessionQueryValidator : AbstractValidator<GetActiveSessionQuery>
{
    public GetActiveSessionQueryValidator()
    {
        RuleFor(query => query.OwnerId).NotEmpty().WithMessage("An authenticated player is required.");
        RuleFor(query => query.GameId).NotEmpty().WithMessage("Game ID is required.");
    }
}
