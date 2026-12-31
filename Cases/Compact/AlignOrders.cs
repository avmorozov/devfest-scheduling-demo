#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class AlignOrders : IOrderAligner
{
    // Из связей получаем порядок готовности, затем ищем свободное окно для каждого шага.
    public IReadOnlyList<Operation> Align(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, IReadOnlyList<ResourceOrderLink> resourceOrder)
    {
        var byId = plan.ToDictionary(operation => operation.Id);
        var predecessors = BuildDependencies(plan, byId);
        AddResourceOrder(predecessors, resourceOrder);
        var successors = FindSuccessors(plan, byId, predecessors);
        return ParkInDependencyOrder(plan, resources, byId, predecessors, successors);
    }

    // Собираем технологические связи и, если задан лимит, ожидаем финиша предыдущего заказа.
    private static Dictionary<string, List<(string Id, int Lag)>> BuildDependencies(
        IReadOnlyList<Operation> plan, IReadOnlyDictionary<string, Operation> byId)
    {
        var predecessors = new Dictionary<string, List<(string Id, int Lag)>>();
        var admission = new OrderAdmission(GenerateOperations.MaxActiveOrders);
        foreach (var order in plan.GroupBy(operation => operation.Order))
        {
            var released = admission.ReleaseBeforeNext();
            var steps = order.OrderBy(operation => operation.Step).ToArray();
            Operation? previous = null;
            foreach (var operation in steps)
            {
                IReadOnlyList<string> dependencies = operation.Predecessors ?? (previous is null ? [] : [previous.Id]);
                var links = new List<(string Id, int Lag)>();
                foreach (var id in dependencies)
                {
                    if (!byId.TryGetValue(id, out var prerequisite))
                        throw new InvalidOperationException($"У операции «{operation.Name}» неизвестный предшественник.");
                    links.Add((id, prerequisite.Duration));
                }

                // Ожидание относится лишь к стартовым шагам заказа.
                if (dependencies.Count == 0)
                    links.AddRange(released.Select(prerequisite => (prerequisite.Id, prerequisite.Duration)));

                predecessors.Add(operation.Id, links);
                previous = operation;
            }
            admission.Add(steps);
        }

        return predecessors;
    }

    // Учитываем очерёдность стартов на общих ресурсах.
    private static void AddResourceOrder(
        Dictionary<string, List<(string Id, int Lag)>> predecessors, IReadOnlyList<ResourceOrderLink> resourceOrder)
    {
        // Чтобы выравнивать без очереди на ресурсах, закомментируйте следующие две строки.
        foreach (var link in resourceOrder)
            predecessors[link.NextId].Add((link.PreviousId, link.StartLag));
    }

    // Для каждого шага находим те, которые он сможет разблокировать после размещения.
    private static Dictionary<string, List<string>> FindSuccessors(
        IReadOnlyList<Operation> plan, IReadOnlyDictionary<string, Operation> byId,
        IReadOnlyDictionary<string, List<(string Id, int Lag)>> predecessors)
    {
        var successors = plan.ToDictionary(operation => operation.Id, _ => new List<string>());
        foreach (var (id, dependencies) in predecessors)
        {
            foreach (var (predecessor, _) in dependencies)
            {
                if (!successors.TryGetValue(predecessor, out var dependents))
                    throw new InvalidOperationException($"У операции «{byId[id].Name}» неизвестный предшественник.");
                dependents.Add(id);
            }
        }

        return successors;
    }

    // Готовые операции идут по прежнему времени старта, равные старты — по порядку плана.
    private static Operation[] ParkInDependencyOrder(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources,
        IReadOnlyDictionary<string, Operation> byId,
        IReadOnlyDictionary<string, List<(string Id, int Lag)>> predecessors,
        IReadOnlyDictionary<string, List<string>> successors)
    {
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
            // Ищем окно после всех ограничений старта и освобождаем следующие шаги.
            var earliest = predecessors[operation.Id].Select(link => parked[link.Id].Start + link.Lag).DefaultIfEmpty().Max();
            var (_, start) = parking.Park([operation.Resource], earliest, operation.Duration, operation.Name);
            parked.Add(operation.Id, operation with { Start = start });
            foreach (var id in successors[operation.Id])
            {
                if (--waiting[id] == 0)
                    ready.Enqueue(byId[id], (byId[id].Start, orderIndex[id]));
            }
        }

        if (parked.Count != plan.Count)
            throw new InvalidOperationException("Не удалось выровнять план. Очередь на ресурсе противоречит зависимостям операций.");

        return plan.Select(operation => parked[operation.Id]).ToArray();
    }
}
