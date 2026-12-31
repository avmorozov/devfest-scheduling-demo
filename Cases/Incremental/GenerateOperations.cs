using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOperations : IOperationGenerator
{
    // Строим план по одной операции, выравнивая его после каждой вставки.
    public IReadOnlyList<Operation> Generate(IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources)
    {
        // Разворачиваем каждый заказ в операции по рецепту.
        var drafts = DescribeOperations(orders, resources);
        var parking = new ResourceParking(resources, drafts.Count);
        var plan = new List<Operation>();

        foreach (var draft in drafts)
        {
            // Заполняем ближайшее окно, доступное после предшественников.
            plan.Add(PlaceAfterPredecessors(draft, plan, parking));

            // Пересчитываем частичный план по уже выбранной очереди на местах.
            plan = AlignOrders.AlignPlaced(plan, parking.Places, []);
        }
        return plan;
    }

    // Разворачиваем заказы в список операций с длительностями, ресурсами и связями.
    private static List<Operation> DescribeOperations(IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources)
    {
        var recipes = orders.Select(order => (Order: order, Steps: BorschtTechnology.Build(order, resources).ToArray())).ToArray();
        var drafts = new List<Operation>();
        foreach (var (order, steps) in recipes)
        {
            var ids = new Dictionary<string, string>();
            for (var index = 0; index < steps.Length; index++)
            {
                var step = steps[index];
                var predecessors = step.Predecessors.Select(key => ids.TryGetValue(key, out var id) ? id
                    : throw new InvalidOperationException($"У операции «{step.Name}» ещё не размещён предшественник «{key}».")).ToArray();
                var number = index + 1;
                var operationId = $"{order.Id}:{number}";
                ids.Add(step.Key, operationId);
                drafts.Add(new(operationId, order.Id, number, step.Name, "", 0, step.Duration, predecessors, step.AllowedResources));
            }
        }
        return drafts;
    }

    // Ищем окно для операции после завершения всех её предшественников.
    private static Operation PlaceAfterPredecessors(Operation draft, IReadOnlyList<Operation> plan, ResourceParking parking)
    {
        var scheduled = plan.ToDictionary(operation => operation.Id);
        var earliest = draft.Predecessors.Select(id => scheduled[id].End).DefaultIfEmpty().Max();
        return parking.Insert(draft, earliest, scheduled);
    }
}
