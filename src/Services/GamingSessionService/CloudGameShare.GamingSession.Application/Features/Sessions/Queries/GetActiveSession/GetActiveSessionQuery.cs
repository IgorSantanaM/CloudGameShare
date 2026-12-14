using CloudGameShare.GamingSession.Application.Features.Sessions.DTOs;
using MediatR;

namespace CloudGameShare.GamingSession.Application.Features.Sessions.Queries.GetActiveSession;

public sealed record GetActiveSessionQuery(string OwnerId, Guid GameId) : IRequest<SessionStatusDto?>;
