using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public static class AlignOrders
{
    public static IReadOnlyList<Operation> Run(
        IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources)
    {
        // Заглушка для первого среза. Правило выравнивания уточняется.
        return plan;
    }
}
