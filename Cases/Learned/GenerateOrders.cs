using System;
using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOrders : IOrderGenerator
{
    // Из отдельной демонстрационной выборки. Три заказа нужны сегодня, три — завтра.
    public IReadOnlyList<Order> Generate(DateOnly startDate)
    {
        (int Portions, int Priority, int DaysAhead, TimeOnly Due)[] requests =
        [
            (20, 3, 0, new(15, 0)),
            (64, 4, 0, new(12, 30)),
            (64, 6, 0, new(12, 0)),
            (80, 5, 1, new(13, 30)),
            (16, 1, 1, new(14, 0)),
            (64, 2, 1, new(13, 0))
        ];
        var orders = new Order[requests.Length];
        for (var index = 0; index < requests.Length; index++)
        {
            var (portions, priority, daysAhead, due) = requests[index];
            orders[index] = new((101 + index).ToString(), portions, priority, startDate.AddDays(daysAhead).ToDateTime(due));
        }
        return orders;
    }
}
