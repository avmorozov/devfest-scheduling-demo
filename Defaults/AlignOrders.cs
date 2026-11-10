using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class AlignOrders : IOrderAligner
{
    public IReadOnlyList<Operation> Align(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources)
    {
        // Правило выравнивания уточняется.
        return plan;
    }
}
