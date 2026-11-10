using System;
using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOrders : IOrderGenerator
{
    public IReadOnlyList<Order> Generate(DateOnly startDate)
    {
        const int ordersPerDeadline = 12;
        TimeOnly[] deadlines = [new(12, 30), new(13, 0), new(15, 0)];
        var orders = new List<Order>();
        for (var day = 0; day < deadlines.Length; day++)
        {
            var deadline = startDate.AddDays(day).ToDateTime(deadlines[day]);
            for (var index = 0; index < ordersPerDeadline; index++)
            {
                var number = orders.Count;
                var portions = number switch
                {
                    // Заказы 104 и 126 — партии на мероприятия. Для сравнения
                    // перетащите их после 112 и 136 соответственно и постройте план заново.
                    3 => 140,
                    25 => 200,
                    _ when number % 7 == 0 => 8,
                    _ when number % 5 == 0 => 12,
                    _ => 4 + number % 3
                };
                orders.Add(new((101 + number).ToString(), portions, number + 1, deadline));
            }
        }

        return orders;
    }
}
