#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class AlignOrders : IOrderAligner
{
    private readonly record struct StartConstraint(string PreviousId, int StartLag);

    private sealed record Technology(
        Dictionary<string, Operation> Operations,
        Dictionary<string, List<StartConstraint>> Predecessors,
        HashSet<string> RestoredOrders);

    // При первом пересчёте сохраняем очереди на параллельных местах ресурса.
    public IReadOnlyList<Operation> AlignInitial(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, IReadOnlyList<ResourceOrderLink> resourceOrder) =>
        Rebuild(plan, resources, resourceOrder, preservePlaces: true);

    // Повторно выравниваем план по текущим очередям на ресурсах.
    public IReadOnlyList<Operation> Align(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, IReadOnlyList<ResourceOrderLink> resourceOrder) =>
        Rebuild(plan, resources, resourceOrder, preservePlaces: false);

    // Собираем технологические и ресурсные ограничения, затем пересчитываем старты.
    private static IReadOnlyList<Operation> Rebuild(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, IReadOnlyList<ResourceOrderLink> resourceOrder,
        bool preservePlaces)
    {
        var technology = ReadTechnology(plan, resources);
        AddResourceConstraints(plan, resources, resourceOrder, preservePlaces, technology);
        return PlaceInDependencyOrder(plan, resources, technology);
    }

    // Для каждой связи рецепта выдерживаем длительность предыдущей операции.
    private static Technology ReadTechnology(IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources)
    {
        var original = plan.ToDictionary(operation => operation.Id);
        var operations = new Dictionary<string, Operation>();
        var predecessors = new Dictionary<string, List<StartConstraint>>();
        var restoredOrders = new HashSet<string>();
        foreach (var order in plan.GroupBy(operation => operation.Order))
        {
            var steps = order.OrderBy(operation => operation.Step).ToArray();
            if (steps.All(operation => operation.Predecessors is { Count: 0 }))
            {
                steps = RestoreRecipe(steps, resources);
                restoredOrders.Add(order.Key);
            }

            Operation? previous = null;
            foreach (var operation in steps)
            {
                operations.Add(operation.Id, operation);
                IReadOnlyList<string> dependencies = operation.Predecessors ?? (previous is null ? [] : [previous.Id]);
                var links = new List<StartConstraint>();
                foreach (var id in dependencies.Distinct())
                {
                    if (!original.TryGetValue(id, out var prerequisite))
                        throw new InvalidOperationException($"У операции «{operation.Name}» неизвестный предшественник.");
                    links.Add(new(id, prerequisite.Duration));
                }
                predecessors.Add(operation.Id, links);
                previous = operation;
            }
        }

        return new(operations, predecessors, restoredOrders);
    }

    // Восстанавливаем связи рецепта для старых планов без записанных предшественников.
    private static Operation[] RestoreRecipe(Operation[] steps, IReadOnlyList<Resource> resources)
    {
        const int cuttingSteps = 5;
        const int stepsPerPot = 2;
        const int portionsPerPot = 20;

        // Для связей важны количество кастрюль и номера шагов. Длительности берём из плана.
        var cookingSteps = steps.Length - cuttingSteps;
        var order = steps[0].Order;
        if (cookingSteps <= 0 || cookingSteps % stepsPerPot != 0)
            throw new InvalidOperationException($"У заказа №{order} состав операций не соответствует рецепту борща.");

        var portions = cookingSteps / stepsPerPot * portionsPerPot;
        var recipe = BorschtTechnology.Build(new Order(order, portions, 1), resources).ToArray();
        if (recipe.Length != steps.Length || steps.Where((step, index) =>
                step.Step != index + 1 || RecipeStepName(step.Name) != RecipeStepName(recipe[index].Name)).Any())
            throw new InvalidOperationException($"У заказа №{order} состав операций не соответствует рецепту борща.");

        var ids = recipe.Select((step, index) => (step.Key, steps[index].Id))
            .ToDictionary(entry => entry.Key, entry => entry.Id);
        return steps.Select((operation, index) => operation with
        {
            Predecessors = recipe[index].Predecessors.Select(key => ids[key]).ToArray()
        }).ToArray();
    }

    // Убираем количество порций из названия, чтобы сопоставить шаги рецепта.
    private static string RecipeStepName(string name)
    {
        var suffix = name.LastIndexOf(" · ", StringComparison.Ordinal);
        return suffix < 0 ? name : name[..suffix];
    }

    // Добавляем ограничения очередей с учётом восстановленных связей и возможных циклов.
    private static void AddResourceConstraints(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, IReadOnlyList<ResourceOrderLink> resourceOrder,
        bool preservePlaces, Technology technology)
    {
        var queue = preservePlaces ? PlaceQueues(plan, resources).Concat(resourceOrder) : resourceOrder;
        if (preservePlaces)
        {
            // Сначала закрепляем связи между заказами, затем проверяем связи внутри заказа на цикл.
            queue = queue.OrderBy(link => technology.Operations[link.PreviousId].Order == technology.Operations[link.NextId].Order);
        }

        foreach (var link in queue)
        {
            var previousOrder = technology.Operations[link.PreviousId].Order;
            var nextOrder = technology.Operations[link.NextId].Order;
            // У старых заказов после восстановления рецепта сохраняем прежний старт как приоритет.
            if (technology.RestoredOrders.Contains(previousOrder) || technology.RestoredOrders.Contains(nextOrder))
                continue;
            if (preservePlaces && previousOrder == nextOrder &&
                DependsOn(link.PreviousId, link.NextId, technology.Predecessors))
                continue;

            technology.Predecessors[link.NextId].Add(new(link.PreviousId, link.StartLag));
        }
    }

    // Восстанавливаем из черновика очередь на каждом месте ресурса.
    private static IEnumerable<ResourceOrderLink> PlaceQueues(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources)
    {
        var capacities = resources.ToDictionary(resource => resource.Id,
            resource => resource.Periods.Select(period => period.Capacity).DefaultIfEmpty().Max());
        foreach (var operations in plan.GroupBy(operation => operation.Resource))
        {
            var tails = new Operation?[Math.Min(capacities[operations.Key], operations.Count())];
            foreach (var operation in operations.OrderBy(operation => operation.Start))
            {
                var place = Array.FindIndex(tails, tail => tail is null || tail.End <= operation.Start);
                if (place < 0)
                    throw new InvalidOperationException("В черновике превышена доступная мощность ресурса.");
                if (tails[place] is { } previous)
                    yield return new(previous.Id, operation.Id, previous.Duration);
                tails[place] = operation;
            }
        }
    }

    // Проверяем, есть ли путь к предшественнику по уже добавленным связям.
    private static bool DependsOn(string operationId, string prerequisiteId,
        Dictionary<string, List<StartConstraint>> predecessors)
    {
        var pending = new Stack<string>();
        var visited = new HashSet<string>();
        pending.Push(operationId);
        while (pending.TryPop(out var current))
        {
            if (current == prerequisiteId)
                return true;
            if (visited.Add(current))
                foreach (var link in predecessors[current])
                    pending.Push(link.PreviousId);
        }
        return false;
    }

    // Алгоритм Кана берёт готовую операцию, размещает её и открывает доступ к следующим.
    private static IReadOnlyList<Operation> PlaceInDependencyOrder(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, Technology technology)
    {
        var (operations, predecessors, _) = technology;
        var successors = BuildSuccessors(plan, predecessors);
        var waiting = predecessors.ToDictionary(pair => pair.Key, pair => pair.Value.Count);
        var originalIndex = plan.Select((operation, index) => (operation.Id, index))
            .ToDictionary(entry => entry.Id, entry => entry.index);

        // Среди готовых выбираем самый ранний старый старт, при равенстве берём первую по исходному списку.
        var ready = new PriorityQueue<Operation, (int Start, int Index)>();
        foreach (var item in plan)
        {
            if (waiting[item.Id] == 0)
                Enqueue(item.Id);
        }

        var parked = new Dictionary<string, Operation>();
        var parking = new ResourceParking(resources);
        while (ready.TryDequeue(out var operation, out _))
        {
            // Ищем свободное окно после выполнения всех ограничений старта.
            var earliest = predecessors[operation.Id]
                .Select(link => parked[link.PreviousId].Start + link.StartLag).DefaultIfEmpty().Max();
            var (_, start) = parking.Park([operation.Resource], earliest, operation.Duration, operation.Name);
            parked.Add(operation.Id, operation with { Start = start });

            foreach (var id in successors[operation.Id])
            {
                if (--waiting[id] == 0)
                    Enqueue(id);
            }
        }

        if (parked.Count != plan.Count)
            throw new InvalidOperationException("Не удалось выровнять план. Очередь на ресурсе противоречит зависимостям операций.");

        return plan.Select(operation => parked[operation.Id]).ToArray();

        // Ставим готовую операцию в очередь по прежнему старту и позиции в плане.
        void Enqueue(string id) => ready.Enqueue(operations[id], (operations[id].Start, originalIndex[id]));
    }

    // По спискам предшественников строим обратный список разблокируемых операций.
    private static Dictionary<string, List<string>> BuildSuccessors(
        IReadOnlyList<Operation> plan, Dictionary<string, List<StartConstraint>> predecessors)
    {
        var successors = plan.ToDictionary(operation => operation.Id, _ => new List<string>());
        foreach (var (id, links) in predecessors)
        {
            foreach (var link in links)
                successors[link.PreviousId].Add(id);
        }
        return successors;
    }
}
