using DevFest.Scheduling.Engine;

// Подготовка отдельного каталога со сценариями доклада из корня репозитория.
if (args.Length != 1)
    throw new ArgumentException("Catalog <новый каталог для sets.sqlite и Models>");

var target = Path.GetFullPath(args[0]);
var database = Path.Combine(target, "sets.sqlite");
if (File.Exists(database))
    throw new IOException($"Каталог уже существует: {database}. Укажите новую папку.");

string Read(string path) => File.ReadAllText(Path.Combine("Cases", path)).ReplaceLineEndings("\n");

Dictionary<string, string> Scenario(string folder)
{
    var sources = new Dictionary<string, string>();
    foreach (var file in Directory.EnumerateFiles(Path.Combine("Cases", folder), "*.cs"))
    {
        var name = Path.GetFileName(file);
        // Общие заказы и календарь позволяют сравнивать разные алгоритмы.
        var source = name is "GenerateOrders.cs" or "GenerateResources.cs" ? "Benchmark/Scene" : folder;
        sources[name] = Read($"{source}/{name}");
    }
    return sources;
}

var early = Scenario("Compact");
early["GenerateOperations.cs"] = Read("StartEarly.cs");
early["AlignOrders.cs"] = Read("Baseline/AlignOrders.cs");
var aligned = new Dictionary<string, string>(early) { ["AlignOrders.cs"] = Read("AlignEarly.cs") };

var learned = Scenario("Learned");
var idleSource = learned["GenerateOperations.cs"].Replace("Models/lateness.onnx", "Models/idle.onnx");
if (idleSource == learned["GenerateOperations.cs"])
    throw new InvalidDataException("Проверьте ModelFile в Cases/Learned/GenerateOperations.cs.");
var idle = new Dictionary<string, string>(learned) { ["GenerateOperations.cs"] = idleSource };

var models = Directory.CreateDirectory(Path.Combine(target, "Models"));
foreach (var file in new[] { "lateness.onnx", "idle.onnx" })
    File.Copy(Path.Combine("Cases", "Learned", "Models", file), Path.Combine(models.FullName, file));

var store = new ScriptSetStore(database);
store.Seed(3, new Dictionary<string, Dictionary<string, string>>
{
    ["Всё пораньше"] = early,
    ["Всё пораньше с выравниванием"] = aligned,
    ["ABC"] = Scenario("Compact"),
    ["Пооперационное выравнивание"] = Scenario("Incremental"),
    ["ML · Просрочка"] = learned,
    ["ML · Простой"] = idle
});
Console.WriteLine($"Наборов для показа: {store.List().Length}. Файл: {database}");
