using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Emptor.Buying;

namespace Emptor.Testing;

/// <summary>The plugin's orders and trips, read and cancelled on the framework thread.</summary>
internal sealed class PluginTestWork(OrderQueue orders, TripRunner trips) : ISelfTestWork
{
    public Task<IReadOnlyCollection<string>> Open()
        => Plugin.Framework.RunOnFrameworkThread<IReadOnlyCollection<string>>(() => orders.OpenIds().Concat(trips.OpenIds()).ToList());

    // Trips first: a trip's own orders end with it.
    public Task Cancel(IReadOnlyCollection<string> ids) => Plugin.Framework.RunOnFrameworkThread(() =>
    {
        foreach (var id in ids)
            trips.Cancel(id);
        foreach (var id in ids)
            orders.Cancel(id);
    });
}
