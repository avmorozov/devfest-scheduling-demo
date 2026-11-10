using System.Collections.Generic;
using DevFest.Scheduling;

namespace DemoModules;

public static class GenerateOperations
{
    public static IReadOnlyList<Operation> Run() =>
    [
        new("A1", "А", 1, "Нарезка", "Повар 1", 0, 9),
        new("A2", "А", 2, "Варка", "Конфорка 1", 11, 21),
        new("A3", "А", 3, "Розлив", "Повар 1", 34, 8),
        new("B1", "Б", 1, "Нарезка", "Повар 2", 34, 9),
        new("B2", "Б", 2, "Варка", "Конфорка 2", 45, 18),
        new("B3", "Б", 3, "Розлив", "Повар 2", 65, 8),
        new("C1", "В", 1, "Варка", "Конфорка 1", 65, 18),
        new("C2", "В", 2, "Розлив", "Повар 1", 85, 8)
    ];
}
