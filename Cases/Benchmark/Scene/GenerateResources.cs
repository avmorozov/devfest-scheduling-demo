using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateResources : IResourceGenerator
{
    private const int CalendarDays = 40;
    private const int MinutesPerDay = 24 * 60;

    // Нулевая минута календаря — полночь первого дня сценария.
    public DateOnly StartDate { get; } = GenerateOrders.ScenarioStartDate();

    // Поваров ставим в рабочие смены, конфорки доступны круглосуточно.
    public IReadOnlyList<Resource> Generate()
    {
        var shifts = Enumerable.Range(0, CalendarDays)
            .Select(day =>
            {
                var midnight = day * MinutesPerDay;
                return new CapacityPeriod(midnight + 9 * 60, midnight + 18 * 60, 2);
            })
            .ToArray();

        return
        [
            new("cooks", "Повара", shifts, Kind: "cook"),
            new("burners", "Конфорки", [new(0, CalendarDays * MinutesPerDay, 4)], Kind: "burner")
        ];
    }
}
