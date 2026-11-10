using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public static class GenerateResources
{
    public static IReadOnlyList<Resource> Run() =>
    [
        new("cook-1", "Повар 1", [new(0, 1440, 1)]),
        new("cook-2", "Повар 2", [new(0, 1440, 1)]),
        new("burner-1", "Конфорка 1", [new(0, 90, 2), new(90, 1440, 1)]),
        new("burner-2", "Конфорка 2", [new(0, 1440, 1)])
    ];
}
