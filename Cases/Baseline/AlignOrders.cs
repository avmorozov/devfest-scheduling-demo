using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class AlignOrders : IOrderAligner
{
    // Возвращаем исходную расстановку для сравнения с выравниванием.
    public IReadOnlyList<Operation> Align(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, IReadOnlyList<ResourceOrderLink> resourceOrder) => plan;
}
