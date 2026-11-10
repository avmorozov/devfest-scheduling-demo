namespace DevFest.Scheduling;

public interface IOrderGenerator
{
    IReadOnlyList<Order> Generate(DateOnly startDate);
}

public interface IResourceGenerator
{
    IReadOnlyList<Resource> Generate();
}

public interface IOperationGenerator
{
    IReadOnlyList<Operation> Generate(
        IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources);
}

public interface IOrderAligner
{
    IReadOnlyList<Operation> Align(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, IReadOnlyList<ResourceOrderLink> resourceOrder);
}

public sealed record ResourceOrderLink(string PreviousId, string NextId, int StartLag)
{
    public static IReadOnlyList<ResourceOrderLink> FromPlan(IReadOnlyList<Operation> plan)
    {
        var links = new List<ResourceOrderLink>();
        foreach (var resourceQueue in plan.GroupBy(operation => operation.Resource))
        {
            Operation? previous = null;
            foreach (var operation in resourceQueue.OrderBy(operation => operation.Start))
            {
                if (previous is not null)
                {
                    // Different starts must stay ordered. Simultaneous starts may stay simultaneous.
                    var lag = operation.Start == previous.Start ? 0 : 1;
                    links.Add(new(previous.Id, operation.Id, lag));
                }
                previous = operation;
            }
        }

        return links;
    }
}
