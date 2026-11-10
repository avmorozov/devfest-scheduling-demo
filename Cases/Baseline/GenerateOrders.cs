using System;
using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOrders : IOrderGenerator
{
    public IReadOnlyList<Order> Generate(DateOnly startDate) =>
    [
        new("1", 4, 1, startDate.ToDateTime(new TimeOnly(9, 45))),
        new("2", 160, 2, startDate.ToDateTime(new TimeOnly(13, 30)))
    ];
}
