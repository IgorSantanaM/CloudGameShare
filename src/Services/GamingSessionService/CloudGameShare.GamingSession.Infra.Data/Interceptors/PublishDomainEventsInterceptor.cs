using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using CloudGameShare.Domain.Core.Models;

namespace CloudGameShare.GamingSession.Infra.Data.Interceptors
{
    public sealed class PublishDomainEventsInterceptor(IPublishEndpoint publisher) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await CollectAndPublishDomainEvents(eventData.Context, cancellationToken);

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private async Task CollectAndPublishDomainEvents(DbContext? context, CancellationToken cancellationToken)
        {
            if (context is null)
                return;

            var entitiesWithEvents = context.ChangeTracker
                .Entries<Entity<Guid>>()
                .Select(e => e.Entity)
                .Where(e => e.DomainEvents.Any())
                .ToList();

            if (entitiesWithEvents.Count == 0)
                return;

            var domainEvents = entitiesWithEvents
                .SelectMany(e => e.DomainEvents)
                .ToList();

            entitiesWithEvents.ForEach(e => e.ClearDomainEvents()); 

            foreach(var domainEvent in domainEvents)
            {
                await publisher.Publish(domainEvent, cancellationToken);
            }
        }
    }
}
