using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOperations : IOperationGenerator
{
    // Строим черновик по доступной мощности и записываем связи рецепта для проверки и выравнивания.
    public IReadOnlyList<Operation> Generate(IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources)
    {
        var parking = new ResourceParking(resources);
        var plan = new List<Operation>();
        foreach (var order in orders)
            PlaceOrder(order, resources, parking, plan);
        return plan;
    }

    // Добавляем шаги одного заказа в свободные окна и записываем связи рецепта.
    private static void PlaceOrder(Order order, IReadOnlyList<Resource> resources, ResourceParking parking, List<Operation> plan)
    {
        var operationIds = new Dictionary<string, string>();
        foreach (var step in BorschtTechnology.Build(order, resources))
        {
            // Ищем первое свободное окно от начала календаря.
            var (resource, start) = parking.Park(step.AllowedResources, 0, step.Duration,
                $"{step.Name}, заказ {order.Id}");

            // Переводим связи рецепта в идентификаторы операций плана.
            var number = operationIds.Count + 1;
            var id = $"{order.Id}:{number}";
            var predecessors = step.Predecessors.Select(key => operationIds[key]).ToArray();
            var operation = new Operation(id, order.Id, number, step.Name, resource, start, step.Duration,
                Predecessors: predecessors, AllowedResources: step.AllowedResources);
            operationIds.Add(step.Key, operation.Id);
            plan.Add(operation);
        }
    }
}
