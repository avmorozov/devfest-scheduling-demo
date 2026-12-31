using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using DevFest.Scheduling;
using DevFest.Scheduling.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;

const int MinutesPerDay = 1440;
const int Warmups = 2;
const int Repeats = 7;

if (args.Length is < 2 or > 3)
    throw new ArgumentException("Benchmark <каталог со снимком sets.sqlite и Models> <каталог результатов> [--capture | --search | --search-spread | --pick=ключ | --fixture=имя]");
var snapshot = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
var mode = args.Length == 3 ? args[2] : "";
var capture = mode == "--capture";
if (mode is not ("" or "--capture" or "--search" or "--search-spread")
    && !mode.StartsWith("--pick=", StringComparison.Ordinal) && !mode.StartsWith("--fixture=", StringComparison.Ordinal))
    throw new ArgumentException("Неизвестный режим сравнения.");
var sourceDatabase = Path.Combine(snapshot, "sets.sqlite");
var temporary = Directory.CreateTempSubdirectory("DevFestComparison-").FullName;
var copiedDatabase = Path.Combine(temporary, "sets.sqlite");
var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
Directory.CreateDirectory(output);

CopyCatalog(sourceDatabase, copiedDatabase);
Environment.SetEnvironmentVariable("Scheduling__ScriptSets", copiedDatabase);
Environment.SetEnvironmentVariable("DEVFEST_POLICY_ROOT", snapshot);
var host = WebApplication.CreateBuilder();
host.Configuration["Scheduling:Database"] = Path.Combine(temporary, "workspace.sqlite");
host.Configuration["Scheduling:ScriptSets"] = copiedDatabase;
var workspace = new ScheduleWorkspace(host.Environment, host.Configuration);

string[] names = ["Всё пораньше с выравниванием", "ABC", "Пооперационное выравнивание", "ML · Просрочка", "ML · Простой"];
if (!workspace.ReadScriptSets().Where(names.Contains).SequenceEqual(names))
    throw new InvalidDataException("Порядок штатных наборов отличается от состава сравнения.");
Select("ABC");
var activeModules = typeof(ScheduleWorkspace).GetField("active", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(workspace)!;
var createResources = (Func<IResourceGenerator>)activeModules.GetType().GetProperty("CreateResourceGenerator")!.GetValue(activeModules)!;
var anchor = createResources().StartDate;
var midnight = anchor.ToDateTime(TimeOnly.MinValue);
if (capture)
{
    var generated = workspace.GenerateOrders(workspace.ReadOrders().Revision);
    var first = Build(generated.Orders);
    var referenceOrders = generated.Orders.Select(order => new InputOrder(order.Id, order.Portions, order.Priority,
        order.Deadline is { } due ? checked((int)(due - midnight).TotalMinutes) : null)).ToArray();
    if (referenceOrders.Length != 30 || referenceOrders.Any(order => order.DueMinute is null or < MinutesPerDay))
        throw new InvalidOperationException("Ожидалось 30 штатных заказов со сроками не раньше вторых суток.");
    Write("reference.json", new Fixture("Штатный сценарий", first.Resources, referenceOrders));
    // Сценарий задан до измерений. Заказчик переносит все три выдачи на день раньше.
    Write("pressure.json", new Fixture("Выдачи на сутки раньше", first.Resources,
        referenceOrders.Select(order => order with { DueMinute = order.DueMinute - MinutesPerDay }).ToArray()));
}

if (mode is "--search" or "--search-spread")
{
    RunSearch(mode == "--search-spread");
    return;
}
if (mode.StartsWith("--pick=", StringComparison.Ordinal))
{
    var candidate = CandidateSet().Single(variant => variant.Key == mode[7..]);
    Write("demo.json", candidate.Fixture);
    Console.WriteLine($"Сценарий «{candidate.Key}» записан в demo.json.");
    return;
}

var signatures = new Dictionary<string, string>();
var results = new List<FixtureResult>();
var fixtureFiles = new List<string> { "reference.json", "pressure.json" };
if (File.Exists(Path.Combine(output, "demo.json")))
    fixtureFiles.Add("demo.json");
var singleFixture = mode.StartsWith("--fixture=", StringComparison.Ordinal) ? mode[10..] + ".json" : null;
if (singleFixture is not null && !fixtureFiles.Contains(singleFixture))
    throw new InvalidDataException("Неизвестный сценарий.");
foreach (var filename in fixtureFiles.Where(filename => singleFixture is null || filename == singleFixture))
{
    var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(Path.Combine(output, filename)), json)
        ?? throw new InvalidDataException(filename);
    var orders = fixture.Orders.Select(order => new Order(order.Id, order.Portions, order.Priority,
        order.DueMinute is { } due ? midnight.AddMinutes(due) : null)).ToArray();
    var expectedCalendar = Fingerprint(fixture.Resources);
    var rows = new List<MethodResult>();
    string? commonRecipe = null;
    foreach (var name in names)
    {
        Select(name);
        signatures[name] = Fingerprint(workspace.ReadSources().Modules.OrderBy(pair => pair.Key, StringComparer.Ordinal));
        if (filename == "demo.json" && !workspace.GenerateOrders(workspace.ReadOrders().Revision).Orders.SequenceEqual(orders))
            throw new InvalidOperationException($"{name}: генератор в сохранённом наборе не воспроизвёл demo.json.");
        var warm = Build(orders);
        for (var pass = 1; pass < Warmups; pass++)
            warm = Build(orders);

        if (warm.StartDate != anchor || Fingerprint(warm.Resources) != expectedCalendar
            || !workspace.ReadOrders().Orders.SequenceEqual(orders))
            throw new InvalidOperationException($"{name}: сравнение требует одних и тех же заказов и календаря.");
        var recipe = Fingerprint(warm.Operations.OrderBy(operation => operation.Id, StringComparer.Ordinal)
            .Select(operation => new { operation.Id, operation.Order, operation.Step, operation.Duration, operation.Predecessors }));
        commonRecipe ??= recipe;
        if (recipe != commonRecipe)
            throw new InvalidOperationException($"{name}: состав или технология операций отличаются.");

        var expected = Fingerprint(warm.Operations);
        var elapsed = new double[Repeats];
        for (var pass = 0; pass < Repeats; pass++)
        {
            var planRevision = workspace.ReadPlan().Revision;
            var orderRevision = workspace.ReadOrders().Revision;
            var started = Stopwatch.GetTimestamp();
            var measured = workspace.Generate(planRevision, orderRevision, orders).Plan;
            elapsed[pass] = Stopwatch.GetElapsedTime(started).TotalSeconds;

            if (Fingerprint(measured.Operations) != expected)
                throw new InvalidOperationException($"{name}: повторное построение дало другой план.");
        }

        var metrics = Measure(name, warm, orders, elapsed);
        rows.Add(metrics);
        Console.WriteLine($"{fixture.Name} | {name} | {metrics.Orders}/{metrics.Operations} | " +
            $"{metrics.MedianSeconds:F3} сек | {metrics.FinishLabel} | {metrics.IdleMinutes} | " +
            $"{metrics.IdlePercent:F1}% | {metrics.LateOrders} | технологических {metrics.TechnologyWarnings}");
    }
    results.Add(new(fixture.Name, filename, expectedCalendar, rows));
}

var modelHashes = new[] {"lateness.onnx", "idle.onnx"}.ToDictionary(name => name,
    name => FileHash(Path.Combine(snapshot, "Models", name)));
var resultName = singleFixture is null ? "results.json" : $"results-{singleFixture}";
Write(resultName, new { measurementDate = anchor, runtime = Environment.Version.ToString(),
    platform = System.Runtime.InteropServices.RuntimeInformation.OSDescription, warmups = Warmups,
    measuredRepeats = Repeats, sourcesSha256 = signatures, modelsSha256 = modelHashes, scenarios = results });
SqliteConnection.ClearAllPools();

void RunSearch(bool spread)
{
    var variants = CandidateSet().Where(candidate => candidate.Key.StartsWith("spread", StringComparison.Ordinal) == spread).ToArray();
    var measured = variants.ToDictionary(candidate => candidate.Key, _ => new List<SearchResult>());
    foreach (var name in names)
    {
        Select(name);
        foreach (var variant in variants)
        {
            var orders = variant.Fixture.Orders.Select(order => new Order(order.Id, order.Portions, order.Priority,
                midnight.AddMinutes(order.DueMinute!.Value))).ToArray();
            var plan = Build(orders);
            if (Fingerprint(plan.Resources) != Fingerprint(variant.Fixture.Resources)
                || !workspace.ReadOrders().Orders.SequenceEqual(orders))
                throw new InvalidOperationException("Изменился календарь или набор заказов при поиске сценария.");
            var result = Measure(name, plan, orders, [0]);
            measured[variant.Key].Add(new(name, result.Orders, result.Operations, result.FinishLabel,
                result.IdleMinutes, result.IdlePercent, result.LateOrders, result.TechnologyWarnings, result.CapacityWarnings,
                result.InvalidDependencyWarnings));
        }
        Console.WriteLine($"Оценено {variants.Length} сценариев для «{name}»");
    }

    Write(spread ? "search-spread.json" : "search.json", variants.Select(variant => new { variant.Key, variant.Slots,
        orderCount = variant.Fixture.Orders.Length, methods = measured[variant.Key] }));
}

IEnumerable<ScenarioCandidate> CandidateSet()
{
    var original = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(Path.Combine(output, "reference.json")), json)
        ?? throw new InvalidDataException("Нет данных штатного сценария.");
    var slotPatterns = new Dictionary<string, int[]>
    {
        ["lunch"] = [11 * 60 + 30, 12 * 60 + 30, 14 * 60],
        ["service"] = [12 * 60, 13 * 60 + 30, 15 * 60],
        ["lateLunch"] = [12 * 60 + 30, 14 * 60, 15 * 60 + 30],
        ["nextMorning"] = [11 * 60 + 30, 14 * 60, MinutesPerDay + 12 * 60],
        ["nextLunch"] = [12 * 60 + 30, 15 * 60, MinutesPerDay + 13 * 60],
        ["spreadFirst"] = [13 * 60, 16 * 60, MinutesPerDay + 12 * 60 + 30],
        ["spreadLunch"] = [12 * 60 + 30, 16 * 60 + 30, MinutesPerDay + 14 * 60],
        ["spreadAfternoon"] = [14 * 60, 17 * 60, MinutesPerDay + 12 * 60]
    };
    foreach (var count in new[] { 12, 16, 20, 24, 28, 30 })
    {
        foreach (var (pattern, slots) in slotPatterns)
        {
            if (pattern.StartsWith("spread", StringComparison.Ordinal) && count is 12 or 30)
                continue;
            // Берём первые N штатных заказов. Каждой трети назначаем одну из трёх выдач.
            var orders = original.Orders.Take(count).Select((order, index) =>
                order with { DueMinute = slots[Math.Min(2, index * 3 / count)] }).ToArray();
            yield return new($"{pattern}-{count}", slots, new("Сценический сценарий", original.Resources, orders));
        }
    }
}

void Select(string name)
{
    var loaded = workspace.LoadScriptSet(name, workspace.ReadSources().Revision);
    if (!loaded.Saved || loaded.Diagnostics.Length != 0)
        throw new InvalidOperationException($"{name}: {string.Join(Environment.NewLine, loaded.Diagnostics)}");
}

ScheduleSnapshot Build(IReadOnlyList<Order> orders) =>
    workspace.Generate(workspace.ReadPlan().Revision, workspace.ReadOrders().Revision, orders).Plan;

void Write<T>(string filename, T value) =>
    File.WriteAllText(Path.Combine(output, filename), JsonSerializer.Serialize(value, json) + Environment.NewLine);

string Fingerprint<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, json)));

static string FileHash(string filename)
{
    using var stream = File.OpenRead(filename);
    return Convert.ToHexString(SHA256.HashData(stream));
}

static void CopyCatalog(string source, string destination)
{
    using var sourceConnection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    using var targetConnection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = destination, Pooling = false }.ToString());
    sourceConnection.Open();
    using var check = sourceConnection.CreateCommand();
    check.CommandText = "PRAGMA quick_check";
    if (!Equals(check.ExecuteScalar(), "ok"))
        throw new InvalidDataException("Снимок каталога повреждён.");
    targetConnection.Open();
    sourceConnection.BackupDatabase(targetConnection);
}

MethodResult Measure(string name, ScheduleSnapshot plan, Order[] orders, double[] elapsed)
{
    var operationsByOrder = plan.Operations.ToLookup(operation => operation.Order);
    if (operationsByOrder.Count != orders.Length || orders.Any(order => !operationsByOrder.Contains(order.Id)))
        throw new InvalidOperationException("План содержит не все заказы.");

    // Максимальный End каждой группы. Отдельно храним результаты для каждого заказа, включая непросроченные.
    var completions = orders.Select(order =>
    {
        var deadline = order.Deadline!.Value;
        var finish = operationsByOrder[order.Id].Max(operation => operation.End);
        return new OrderResult(order.Id, (int)(deadline - midnight).TotalMinutes, finish,
            midnight.AddMinutes(finish) > deadline);
    }).ToArray();
    var checkedLate = plan.Operations.GroupBy(operation => operation.Order)
        .Count(group => plan.StartDate.ToDateTime(TimeOnly.MinValue).AddMinutes(group.OrderByDescending(operation => operation.End).First().End)
            > orders.Single(order => order.Id == group.Key).Deadline);
    if (checkedLate != completions.Count(order => order.Late))
        throw new InvalidOperationException("Два расчёта просроченных заказов дали разные результаты.");

    var scheduleAssembly = typeof(ScheduleWorkspace).Assembly;
    var measureIdle = scheduleAssembly.GetType("DevFest.Scheduling.Engine.ScheduleMetrics")!.GetMethod("Measure")!;
    var byResource = plan.Operations.ToLookup(operation => operation.Resource);
    long idle = 0, capacity = 0;
    foreach (var resource in plan.Resources)
    {
        var usage = measureIdle.Invoke(null, [resource, byResource[resource.Id], plan.HorizonMinutes])!;
        idle += (long)usage.GetType().GetProperty("IdleCapacityMinutes")!.GetValue(usage)!;
        capacity += (long)usage.GetType().GetProperty("TotalCapacityMinutes")!.GetValue(usage)!;
    }

    var findWarnings = typeof(ScheduleWorkspace).GetMethod("FindPlanViolations", BindingFlags.NonPublic | BindingFlags.Instance)!;
    var violations = ((Array)findWarnings.Invoke(workspace, [plan])!).Cast<object>()
        .Select(warning => warning.GetType().GetProperty("Kind")!.GetValue(warning)!.ToString()).ToArray();
    var finishMinute = plan.Operations.Max(operation => operation.End);
    return new(name, orders.Length, plan.Operations.Count, elapsed.Order().ElementAt(elapsed.Length / 2),
        elapsed, finishMinute, Label(finishMinute), idle, capacity, capacity == 0 ? 0 : 100.0 * idle / capacity,
        checkedLate, completions.Sum(order => Math.Max(0, order.FinishMinute - order.DueMinute)),
        violations.Count(kind => kind == "Technology"), violations.Count(kind => kind == "Capacity"),
        violations.Count(kind => kind == "InvalidDependency"), completions);
}

string Label(int minute)
{
    var days = new[] {"первый день", "второй день", "третий день", "четвёртый день", "пятый день",
        "шестой день", "седьмой день", "восьмой день", "девятый день", "десятый день"};
    var day = minute / MinutesPerDay;
    var clock = midnight.AddMinutes(minute).ToString("HH:mm", CultureInfo.InvariantCulture);
    var label = day < days.Length ? days[day] : $"сутки №{day + 1}";
    return $"{label}, {clock}";
}

internal sealed record ScenarioCandidate(string Key, int[] Slots, Fixture Fixture);
internal sealed record SearchResult(string Name, int Orders, int Operations, string Finish, long IdleMinutes, double IdlePercent,
    int LateOrders, int TechnologyWarnings, int CapacityWarnings, int InvalidDependencyWarnings);
internal sealed record InputOrder(string Id, int Portions, int Priority, int? DueMinute);
internal sealed record Fixture(string Name, IReadOnlyList<Resource> Resources, InputOrder[] Orders);
internal sealed record FixtureResult(string Name, string Input, string CalendarSha256, List<MethodResult> Methods);
internal sealed record OrderResult(string Id, int DueMinute, int FinishMinute, bool Late);
internal sealed record MethodResult(string Name, int Orders, int Operations, double MedianSeconds, double[] SampleSeconds,
    int FinishMinute, string FinishLabel, long IdleMinutes, long CapacityMinutes, double IdlePercent,
    int LateOrders, int LateMinutes, int TechnologyWarnings, int CapacityWarnings, int InvalidDependencyWarnings,
    OrderResult[] OrderResults);
