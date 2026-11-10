#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class AlignOrders : IOrderAligner
{
    public IReadOnlyList<Operation> Align(IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources)
    {
        var byId = plan.ToDictionary(operation => operation.Id);
        var predecessors = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var order in plan.GroupBy(operation => operation.Order))
        {
            Operation? previous = null;
            foreach (var operation in order.OrderBy(operation => operation.Step))
            {
                predecessors.Add(operation.Id, operation.Predecessors ?? (previous is null ? [] : [previous.Id]));
                previous = operation;
            }
        }

        var successors = plan.ToDictionary(operation => operation.Id, _ => new List<string>());
        foreach (var (id, dependencies) in predecessors)
        {
            foreach (var predecessor in dependencies)
            {
                if (!successors.TryGetValue(predecessor, out var dependents))
                    throw new InvalidOperationException($"У операции «{byId[id].Name}» неизвестный предшественник.");
                dependents.Add(id);
            }
        }

        var waiting = predecessors.ToDictionary(pair => pair.Key, pair => pair.Value.Count);
        var orderIndex = plan.Select((operation, index) => (operation.Id, index))
            .ToDictionary(entry => entry.Id, entry => entry.index);
        var ready = new PriorityQueue<Operation, (int Start, int Index)>();
        foreach (var operation in plan.Where(operation => waiting[operation.Id] == 0))
            ready.Enqueue(operation, (operation.Start, orderIndex[operation.Id]));

        var parked = new Dictionary<string, Operation>();
        var parking = new ResourceParking(resources);
        while (ready.TryDequeue(out var operation, out _))
        {
            var earliest = predecessors[operation.Id].Select(id => parked[id].End).DefaultIfEmpty().Max();
            var (_, start) = parking.Park([operation.Resource], earliest, operation.Duration, operation.Name);
            parked.Add(operation.Id, operation with { Start = start });

            foreach (var id in successors[operation.Id])
            {
                if (--waiting[id] == 0)
                    ready.Enqueue(byId[id], (byId[id].Start, orderIndex[id]));
            }
        }

        if (parked.Count != plan.Count)
            throw new InvalidOperationException("Не удалось выровнять план. Проверьте циклические зависимости.");

        return plan.Select(operation => parked[operation.Id]).ToArray();
    }
}
