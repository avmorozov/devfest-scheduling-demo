using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

public static class GenerateOperations
{
    public static IReadOnlyList<Operation> Run(IReadOnlyList<Resource> resources)
    {
        var cook1 = resources.Single(resource => resource.Id == "cook-1").Id;
        var cook2 = resources.Single(resource => resource.Id == "cook-2").Id;
        var burner1 = resources.Single(resource => resource.Id == "burner-1").Id;
        var burner2 = resources.Single(resource => resource.Id == "burner-2").Id;

        return
        [
            new("A1", "А", 1, "Нарезка", cook1, 0, 9),
            new("A2", "А", 2, "Варка", burner1, 11, 21),
            new("A3", "А", 3, "Розлив", cook1, 34, 8),
            new("B1", "Б", 1, "Нарезка", cook2, 34, 9),
            new("B2", "Б", 2, "Варка", burner2, 45, 18),
            new("B3", "Б", 3, "Розлив", cook2, 65, 8),
            new("C1", "В", 1, "Варка", burner1, 65, 18),
            new("C2", "В", 2, "Розлив", cook1, 85, 8)
        ];
    }
}
