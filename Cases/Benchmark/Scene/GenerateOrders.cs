using System;
using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOrders : IOrderGenerator
{
    private static readonly TimeOnly FirstPickupTime = new(12, 30);

    // Сценарий сравнения. Три выдачи на одном календаре для всех наборов.
    public IReadOnlyList<Order> Generate(DateOnly _)
    {
        var firstDay = ScenarioStartDate();
        (int DaysAhead, TimeOnly Due, int[] Portions)[] pickups =
        [
            (0, FirstPickupTime, [6, 80, 32, 32, 40, 52, 24, 24, 4, 12]),
            (0, new(16, 30), [8, 6, 24, 8, 12, 40, 8, 8, 6]),
            (1, new(14, 0), [8, 20, 24, 32, 20, 32, 4, 24, 16]),
        ];
        var orders = new List<Order>();
        foreach (var pickup in pickups)
        {
            var deadline = firstDay.AddDays(pickup.DaysAhead).ToDateTime(pickup.Due);
            foreach (var portions in pickup.Portions)
                orders.Add(new((101 + orders.Count).ToString(), portions, orders.Count + 1, deadline));
        }
        return orders;
    }

    // Календарь ресурсов и дедлайны начинаются в один день. Пропущенную первую выдачу переносим вместе со сценарием.
    internal static DateOnly ScenarioStartDate()
    {
        var now = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Europe/Astrakhan").DateTime;
        var today = DateOnly.FromDateTime(now);
        return TimeOnly.FromDateTime(now) < FirstPickupTime ? today : today.AddDays(1);
    }
}
