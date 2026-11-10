using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public enum KitchenWork { Cook, Burner }

public sealed record TechnologyStep(
    string Key, string Name, KitchenWork Work, int Duration, IReadOnlyList<string> Predecessors);

public static class BorschtTechnology
{
    private const int PortionsPerPot = 20;
    private const int BoilingMinutes = 40;

    public static IEnumerable<TechnologyStep> Build(Order order)
    {
        var vegetables = new (string Key, string Name, int PortionsPerMinute)[]
        {
            ("beet", "Нарезка свёклы", 4),
            ("cabbage", "Нарезка капусты", 5),
            ("potatoes", "Нарезка картофеля", 4),
            ("carrot", "Нарезка моркови", 6),
            ("onion", "Нарезка лука", 8)
        };

        foreach (var vegetable in vegetables)
            yield return new(vegetable.Key, vegetable.Name, KitchenWork.Cook,
                3 + (order.Portions - 1) / vegetable.PortionsPerMinute, []);

        var prepared = vegetables.Select(vegetable => vegetable.Key).ToArray();
        var batches = new List<string>();
        for (var remaining = order.Portions; remaining > 0; remaining -= PortionsPerPot)
        {
            var batch = Math.Min(remaining, PortionsPerPot);
            var key = $"boil-{batches.Count + 1}";
            batches.Add(key);
            yield return new(key, $"Варка {batch}", KitchenWork.Burner, BoilingMinutes, prepared);
        }

        yield return new("portion", "Розлив", KitchenWork.Cook, 3 + (order.Portions - 1) / 8, batches);
    }
}
