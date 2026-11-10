using System;
using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public enum KitchenWork { Cook, Burner }

public sealed record TechnologyStep(string Name, KitchenWork Work, int Duration);

public static class BorschtTechnology
{
    private const int PortionsPerPot = 20;

    public static IEnumerable<TechnologyStep> Build(Order order)
    {
        yield return new("Подготовка", KitchenWork.Cook, 5 + (order.Portions - 1) / 3);

        for (var remaining = order.Portions; remaining > 0; remaining -= PortionsPerPot)
        {
            var batch = Math.Min(remaining, PortionsPerPot);
            yield return new($"Варка {batch}", KitchenWork.Burner, 12 + (batch + 1) / 2);
        }

        yield return new("Розлив", KitchenWork.Cook, 3 + (order.Portions - 1) / 4);
    }
}
