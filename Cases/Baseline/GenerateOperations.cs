using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOperations : IOperationGenerator
{
    public IReadOnlyList<Operation> Generate(
        IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources, IOrderAligner aligner)
    {
        var parking = new ResourceParking(resources);
        var plan = new List<Operation>();
        foreach (var order in orders.OrderBy(order => order.Deadline ?? System.DateTime.MaxValue).ThenBy(order => order.Priority))
        {
            var placed = new Dictionary<string, Operation>();
            foreach (var step in BorschtTechnology.Build(order, resources))
            {
                var predecessors = step.Predecessors.Select(key => placed[key]).ToArray();
                var earliest = predecessors.Select(operation => operation.End).DefaultIfEmpty().Max();
                var (resource, start) = parking.Park(
                    step.AllowedResources, earliest, step.Duration, $"{step.Name}, заказ {order.Id}");

                var stepNumber = placed.Count + 1;
                var operation = new Operation(
                    $"{order.Id}:{stepNumber}", order.Id, stepNumber, step.Name, resource, start, step.Duration,
                    predecessors.Select(predecessor => predecessor.Id).ToArray(), step.AllowedResources);
                placed.Add(step.Key, operation);
                plan.Add(operation);
            }
        }

        var resourceOrder = ResourceOrderLink.FromPlan(plan);
        return aligner.Align(plan, resources, resourceOrder);
    }
}
