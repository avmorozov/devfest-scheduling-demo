using System;
using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOrders : IOrderGenerator
{
    public IReadOnlyList<Order> Generate(DateOnly startDate)
    {
        const int ordersPerDeadline = 12;
        // Размеры партий подобраны так, чтобы линейный план давал паузы
        // утром и после обеда. Часы работы ресурсов задаются отдельно.
        int[][] portionsByDeadline =
        [
            [12, 8, 32, 24, 16, 120, 4, 16, 4, 52, 40, 4],
            [24, 16, 8, 12, 150, 70, 52, 12, 4, 52, 12, 16],
            [24, 70, 120, 4, 6, 180, 12, 52, 40, 16, 24, 180]
        ];
        TimeOnly[] deadlines = [new(12, 30), new(13, 0), new(15, 0)];
        var orders = new List<Order>();
        for (var day = 0; day < deadlines.Length; day++)
        {
            var deadline = startDate.AddDays(day).ToDateTime(deadlines[day]);
            for (var index = 0; index < ordersPerDeadline; index++)
            {
                var number = orders.Count;
                var portions = portionsByDeadline[day][index];
                orders.Add(new((101 + number).ToString(), portions, number + 1, deadline));
            }
        }

        return orders;
    }
}
