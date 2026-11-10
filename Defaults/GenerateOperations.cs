using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOperations : IOperationGenerator
{
    public IReadOnlyList<Operation> Generate(
        IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources, IOrderAligner aligner)
    {
        var resourceByWork = new Dictionary<KitchenWork, Resource>
        {
            [KitchenWork.Cook] = resources.Single(resource => resource.Id == "cooks"),
            [KitchenWork.Burner] = resources.Single(resource => resource.Id == "burners")
        };

        var available = resources.ToDictionary(resource => resource.Id, BuildCapacity);
        var plan = new List<Operation>();
        foreach (var order in orders.OrderBy(order => order.Priority))
        {
            var earliest = 0;
            var stepNumber = 0;
            foreach (var step in BorschtTechnology.Build(order))
            {
                var resource = resourceByWork[step.Work];
                var start = Reserve(available[resource.Id], earliest, step.Duration);
                if (start < 0)
                    throw new InvalidOperationException(
                        $"Для операции «{step.Name}» заказа «{order.Id}» нет свободного места за трое суток.");

                stepNumber++;
                var operation = new Operation(
                    $"{order.Id}:{stepNumber}", order.Id, stepNumber, step.Name, resource.Id, start, step.Duration);
                plan.Add(operation);
                earliest = operation.End;
            }
        }

        return aligner.Align(plan, resources);
    }

    private static int[] BuildCapacity(Resource resource)
    {
        var capacity = new int[ScheduleHorizon.Minutes];
        foreach (var period in resource.Periods)
            Array.Fill(capacity, period.Capacity, period.Start, period.End - period.Start);
        return capacity;
    }

    private static int Reserve(int[] capacity, int earliest, int duration)
    {
        if (duration < 1)
            throw new InvalidOperationException("Длительность технологической операции должна быть положительной.");

        var consecutive = 0;
        for (var minute = earliest; minute < capacity.Length; minute++)
        {
            consecutive = capacity[minute] > 0 ? consecutive + 1 : 0;
            if (consecutive != duration)
                continue;

            var start = minute + 1 - duration;
            for (var reserved = start; reserved <= minute; reserved++)
                capacity[reserved]--;
            return start;
        }

        return -1;
    }
}
