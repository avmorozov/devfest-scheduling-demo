using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed record TechnologyStep(
    string Key, string Name, IReadOnlyList<string> AllowedResources, int Duration, IReadOnlyList<string> Predecessors);

public static class BorschtTechnology
{
    private const int PortionsPerPot = 20;
    private const int BoilingMinutes = 50;

    // Строим для заказа шаги рецепта и связи между ними.
    public static IEnumerable<TechnologyStep> Build(Order order, IReadOnlyList<Resource> resources)
    {
        var cooks = resources.Where(resource => resource.Kind == "cook").Select(resource => resource.Id).ToArray();
        var burners = resources.Where(resource => resource.Kind == "burner").Select(resource => resource.Id).ToArray();
        var vegetables = new (string Key, string Name, int PortionsPerMinute)[]
        {
            ("beet", "🫜 Нарезка свёклы", 4),
            ("cabbage", "🥬 Нарезка капусты", 5),
            ("potatoes", "🥔 Нарезка картофеля", 4),
            ("carrot", "🥕 Нарезка моркови", 6),
            ("onion", "🧅 Нарезка лука", 8)
        };

        // Нарезки независимы и могут идти одновременно.
        foreach (var vegetable in vegetables)
            yield return new(vegetable.Key, vegetable.Name, cooks,
                3 + (order.Portions - 1) / vegetable.PortionsPerMinute, []);

        var prepared = vegetables.Select(vegetable => vegetable.Key).ToArray();
        var batches = new List<string>();
        // Делим объём по кастрюлям. Каждая варится после всех нарезок.
        for (var remaining = order.Portions; remaining > 0; remaining -= PortionsPerPot)
        {
            var batch = Math.Min(remaining, PortionsPerPot);
            var key = $"boil-{batches.Count + 1}";
            batches.Add(key);
            yield return new(key, $"🍲 Варка {batch}", burners, BoilingMinutes, prepared);
        }

        // Розлив всего заказа ждёт окончания варки во всех кастрюлях.
        yield return new("portion", "🥣 Розлив", cooks, 3 + (order.Portions - 1) / 8, batches);
    }
}
