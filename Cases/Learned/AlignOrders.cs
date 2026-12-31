#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class AlignOrders : IOrderAligner
{
    // Генератор уже выровнял каждую часть плана, включая последнюю.
    public IReadOnlyList<Operation> AlignInitial(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, IReadOnlyList<ResourceOrderLink> resourceOrder) => plan;

    // После ручной правки восстанавливаем места и учитываем переданную очередь стартов.
    public IReadOnlyList<Operation> Align(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, IReadOnlyList<ResourceOrderLink> resourceOrder)
    {
        var parking = new ResourceParking(resources, plan.Count);
        parking.ReadQueues(plan);
        return AlignPlaced(plan, parking.Places, resourceOrder);
    }

    // Выравниваем операции на назначенных местах и сохраняем заданные границы старта.
    internal static List<Operation> AlignPlaced(IReadOnlyList<Operation> plan, IEnumerable<ResourcePlace> places,
        IReadOnlyList<ResourceOrderLink> resourceOrder, IReadOnlyDictionary<string, int>? notBefore = null)
    {
        // Собираем связи технологии и очереди ресурсов.
        var constraints = BuildConstraints(plan, places, resourceOrder);

        // Выбираем готовые операции и размещаем их в допустимые окна.
        return ParkReadyOperations(plan, constraints, notBefore);
    }

    // Объединяем связи рецепта и ограничения очередей в таблицу допустимых стартов.
    private static PlacementConstraints BuildConstraints(IReadOnlyList<Operation> plan,
        IEnumerable<ResourcePlace> places, IReadOnlyList<ResourceOrderLink> resourceOrder)
    {
        var indices = new Dictionary<string, int>(plan.Count);
        var startsAfter = new Dictionary<int, int>[plan.Count];
        for (var index = 0; index < plan.Count; index++)
        {
            indices.Add(plan[index].Id, index);
            startsAfter[index] = [];
        }

        AddTechnologyLinks(plan, indices, startsAfter);
        var assigned = AddPlaceQueues(plan, places, indices, startsAfter);

        // В ручном режиме связь стартов между местами допускает одновременную работу.
        foreach (var link in resourceOrder)
        {
            var previous = indices[link.PreviousId];
            var next = indices[link.NextId];
            startsAfter[next][previous] = Math.Max(link.StartLag, startsAfter[next].GetValueOrDefault(previous));
        }
        return new(startsAfter, assigned);
    }

    // Каждая связь рецепта требует дождаться окончания предшественника.
    private static void AddTechnologyLinks(IReadOnlyList<Operation> plan, Dictionary<string, int> indices,
        Dictionary<int, int>[] startsAfter)
    {
        foreach (var order in plan.GroupBy(operation => operation.Order))
        {
            Operation? previous = null;
            foreach (var operation in order.OrderBy(operation => operation.Step))
            {
                var index = indices[operation.Id];
                foreach (var id in operation.Predecessors ?? (previous is null ? [] : [previous.Id]))
                {
                    var prerequisite = indices[id];
                    startsAfter[index][prerequisite] = plan[prerequisite].Duration;
                }
                previous = operation;
            }
        }
    }

    // Закрепляем место за каждой операцией и добавляем связи с соседями в очереди.
    private static ResourcePlace[] AddPlaceQueues(IReadOnlyList<Operation> plan,
        IEnumerable<ResourcePlace> places, Dictionary<string, int> indices, Dictionary<int, int>[] startsAfter)
    {
        var assigned = new ResourcePlace[plan.Count];
        foreach (var place in places)
        {
            var previous = -1;
            foreach (var id in place.Queue)
            {
                var index = indices[id];
                assigned[index] = place;
                if (previous >= 0)
                    startsAfter[index][previous] = plan[previous].Duration;
                previous = index;
            }
        }
        return assigned;
    }

    // Размещаем готовые операции после предшественников и заданных границ старта.
    private static List<Operation> ParkReadyOperations(IReadOnlyList<Operation> plan, PlacementConstraints constraints,
        IReadOnlyDictionary<string, int>? notBefore)
    {
        var startsAfter = constraints.StartsAfter;
        var successors = new List<int>[plan.Count];
        var waiting = new int[plan.Count];
        var ready = new PriorityQueue<int, (int Start, int Index)>();
        for (var index = 0; index < plan.Count; index++)
            successors[index] = [];

        for (var index = 0; index < plan.Count; index++)
        {
            waiting[index] = startsAfter[index].Count;
            foreach (var prerequisite in startsAfter[index].Keys)
                successors[prerequisite].Add(index);
            if (waiting[index] == 0)
                ready.Enqueue(index, (plan[index].Start, index));
        }

        // Кана: размещённая операция освобождает своих последователей.
        var aligned = new Operation[plan.Count];
        var count = 0;
        while (ready.TryDequeue(out var index, out _))
        {
            var operation = plan[index];
            var earliest = startsAfter[index].Select(link => aligned[link.Key].Start + link.Value).DefaultIfEmpty().Max();
            var start = FindStart(operation, constraints.Assigned[index], earliest, notBefore?.GetValueOrDefault(operation.Id) ?? 0);
            if (start < 0)
                throw new InvalidOperationException($"Для операции «{operation.Name}» нет окна после предшественников.");
            aligned[index] = operation with { Start = start };
            count++;
            foreach (var dependent in successors[index])
            {
                if (--waiting[dependent] == 0)
                    ready.Enqueue(dependent, (plan[dependent].Start, dependent));
            }
        }
        if (count != plan.Count)
            throw new InvalidOperationException("Очередь на месте ресурса противоречит зависимостям операций.");
        return aligned.ToList();
    }

    // Ищем окно нужной длины после обеих нижних границ и до указанного конца.
    internal static int FindStart(Operation operation, ResourcePlace place, int earliest, int notBefore, int until = int.MaxValue) =>
        place.FindStart(Math.Max(earliest, notBefore), operation.Duration, until);

    private sealed record PlacementConstraints(Dictionary<int, int>[] StartsAfter, ResourcePlace[] Assigned);
}
