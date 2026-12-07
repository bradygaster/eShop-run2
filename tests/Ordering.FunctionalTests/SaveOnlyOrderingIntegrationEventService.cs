using eShop.EventBus.Events;
using eShop.Ordering.API.Application.IntegrationEvents;

namespace eShop.Ordering.FunctionalTests;

internal sealed class SaveOnlyOrderingIntegrationEventService(OrderingIntegrationEventService inner)
    : IOrderingIntegrationEventService
{
    public Task AddAndSaveEventAsync(IntegrationEvent evt) => inner.AddAndSaveEventAsync(evt);

    // Keep real transactional outbox writes without test-entry-assembly event discovery or broker delivery.
    public Task PublishEventsThroughEventBusAsync(Guid transactionId) => Task.CompletedTask;
}
