using Arrk.Media.Abstractions;
using Arrk.Notifications;

namespace Arrk.Tvarr.Tests;

/// <summary>
/// Satisfies <see cref="INotificationSubscriptionService"/> for services that only need it to
/// construct. No method is ever called in these tests.
/// </summary>
sealed class StubSubscriptionService : INotificationSubscriptionService
{
    static Task<T> Unreachable<T>() =>
        Task.FromException<T>(new NotSupportedException("Subscriptions are not used in this test."));

    public Task<NotificationSubscription> SubscribeAsync(
        int userId, MediaEntityRef entity, NotificationSubscriptionOptions? options = null,
        string source = "manual", string? sourceId = null, CancellationToken ct = default) =>
        Unreachable<NotificationSubscription>();

    public Task<bool> UpdateOptionsAsync(
        long subscriptionId, int userId, NotificationSubscriptionOptions options, CancellationToken ct = default) =>
        Unreachable<bool>();

    public Task<bool> UnsubscribeAsync(int userId, string providerKey, string itemKey, CancellationToken ct = default) =>
        Unreachable<bool>();

    public Task<int> RemoveSourceAsync(string source, string? sourceId, CancellationToken ct = default) =>
        Unreachable<int>();

    public Task<bool> RemoveIfSourceAsync(
        int userId, string providerKey, string itemKey, string source, CancellationToken ct = default) =>
        Unreachable<bool>();

    public Task<NotificationSubscription?> GetAsync(
        int userId, string providerKey, string itemKey, CancellationToken ct = default) =>
        Unreachable<NotificationSubscription?>();

    public Task<bool> IsSubscribedAsync(int userId, string providerKey, string itemKey, CancellationToken ct = default) =>
        Unreachable<bool>();

    public Task<IReadOnlyList<NotificationSubscription>> GetForUserAsync(int userId, CancellationToken ct = default) =>
        Unreachable<IReadOnlyList<NotificationSubscription>>();
}
