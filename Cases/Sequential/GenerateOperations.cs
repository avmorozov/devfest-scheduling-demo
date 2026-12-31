#nullable enable
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOperations : IOperationGenerator
{
    // 0 — запуск без лимита. 2 — не больше двух начатых заказов.
    internal static readonly int MaxActiveOrders = 0;

    // Выбираем заказы по сроку и строим цепочку шагов каждого заказа.
    public IReadOnlyList<Operation> Generate(
        IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources)
    {
        var parking = new ResourceParking(resources);
        var admission = new OrderAdmission(MaxActiveOrders);
        var plan = new List<Operation>();
        // При одинаковом дедлайне сначала размещаем длинные цепочки, пока для них есть окна.
        var queue = orders.OrderBy(order => order.Deadline ?? System.DateTime.MaxValue)
            .ThenByDescending(order => order.Portions).ThenBy(order => order.Priority);
        foreach (var order in queue)
        {
            var released = admission.ReleaseBeforeNext();
            var startNotEarlier = released.Select(operation => operation.End).DefaultIfEmpty().Max();
            var placed = new Dictionary<string, Operation>();
            Operation? previous = null;
            foreach (var step in BorschtTechnology.Build(order, resources))
            {
                // Внутри заказа следующий шаг ждёт предыдущий. Связь нужна и при выравнивании.
                var predecessors = step.Predecessors.Select(key => placed[key]).ToList();
                if (previous is not null && !predecessors.Contains(previous))
                    predecessors.Add(previous);
                var earliest = predecessors.Select(operation => operation.End).DefaultIfEmpty(startNotEarlier).Max();
                var (resource, start) = parking.Park(
                    step.AllowedResources, earliest, step.Duration, $"{step.Name}, заказ {order.Id}");

                var stepNumber = placed.Count + 1;
                var operation = new Operation(
                    $"{order.Id}:{stepNumber}", order.Id, stepNumber, step.Name, resource, start, step.Duration,
                    predecessors.Select(predecessor => predecessor.Id).ToArray(), step.AllowedResources);
                placed.Add(step.Key, operation);
                plan.Add(operation);
                previous = operation;
            }
            admission.Add(placed.Values.ToArray());
        }

        return plan;
    }
}

// В режиме с лимитом следующий заказ ждёт полного завершения одного из открытых.
internal sealed class OrderAdmission(int limit)
{
    private readonly PriorityQueue<Operation[], (int End, int Sequence)> active = new();
    private int sequence;

    // При заполненном лимите берём заказ, который завершится первым.
    public IReadOnlyList<Operation> ReleaseBeforeNext() =>
        limit > 0 && active.Count >= limit ? active.Dequeue() : [];

    // Запоминаем финиш заказа и его конечные операции.
    public void Add(IReadOnlyList<Operation> operations)
    {
        if (limit <= 0 || operations.Count == 0)
            return;

        var usedAsPredecessor = operations.SelectMany(operation => operation.Predecessors ?? []).ToHashSet();
        var terminal = operations.Where(operation => !usedAsPredecessor.Contains(operation.Id)).ToArray();
        active.Enqueue(terminal, (operations.Max(operation => operation.End), sequence++));
    }
}
