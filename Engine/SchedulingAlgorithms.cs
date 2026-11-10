namespace DevFest.Scheduling;

public interface IResourceGenerator
{
    IReadOnlyList<Resource> Generate();
}

public interface IOperationGenerator
{
    IReadOnlyList<Operation> Generate(
        IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources, IOrderAligner aligner);
}

public interface IOrderAligner
{
    IReadOnlyList<Operation> Align(IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources);
}
