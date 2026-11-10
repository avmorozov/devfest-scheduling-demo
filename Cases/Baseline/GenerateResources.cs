using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateResources : IResourceGenerator
{
    public IReadOnlyList<Resource> Generate()
    {
        var shifts = Enumerable.Range(0, ScheduleHorizon.Days)
            .Select(day =>
            {
                var midnight = day * ScheduleHorizon.MinutesPerDay;
                return new CapacityPeriod(midnight + 9 * 60, midnight + 18 * 60, 2);
            })
            .ToArray();

        return
        [
            new("cooks", "Повара", shifts, Kind: "cook"),
            new("burners", "Конфорки", [new(0, ScheduleHorizon.Minutes, 4)], Kind: "burner")
        ];
    }
}
