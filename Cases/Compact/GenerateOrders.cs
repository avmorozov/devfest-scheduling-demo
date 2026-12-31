using System;
using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOrders : IOrderGenerator
{
    // Создаём демонстрационные заказы с объёмами и сроками от текущей даты.
    public IReadOnlyList<Order> Generate(DateOnly startDate)
    {
        startDate = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Europe/Astrakhan").DateTime);

        // Уменьшите число заказов, чтобы прогнать сокращённый сценарий.
        const int orderCount = 30;
        // Небольшие заказы чередуются с крупными партиями. На базовом плане видны паузы между варками.
        int[][] portionsByDeadline =
        [
            [6, 80, 32, 32, 40, 52, 24, 24, 4, 12, 8, 6],
            [24, 8, 12, 40, 8, 8, 6, 8, 20, 24, 32, 20],
            [32, 4, 24, 16, 32, 4]
        ];
        (int DaysAhead, TimeOnly Time)[] deadlines = [(1, new(12, 30)), (2, new(13, 0)), (2, new(15, 0))];
        var orders = new List<Order>();
        for (var day = 0; day < deadlines.Length; day++)
        {
            var (daysAhead, time) = deadlines[day];
            var deadline = startDate.AddDays(daysAhead).ToDateTime(time);
            foreach (var portions in portionsByDeadline[day])
            {
                if (orders.Count >= orderCount)
                    return orders;

                var number = orders.Count;
                orders.Add(new((101 + number).ToString(), portions, number + 1, deadline));
            }
        }

        return orders;
    }
}
