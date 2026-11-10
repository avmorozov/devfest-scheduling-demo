using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace DevFest.Scheduling.Engine;

public sealed record ScheduleSnapshot(long Revision, long OrderRevision, IReadOnlyList<Resource> Resources, IReadOnlyList<Operation> Operations, IReadOnlyList<string> PendingOperations);
public sealed record OrderSnapshot(long Revision, IReadOnlyList<Order> Orders);
public sealed record SourceSnapshot(long Revision, IReadOnlyDictionary<string, string> Modules, bool HasDrafts, bool HasOrderGenerator);
public sealed record SourceSaveResult(SourceSnapshot? Snapshot, string[] Diagnostics)
{
    public bool Saved => Snapshot is not null;
}

public sealed class ScheduleWorkspace
{
    private readonly Lock gate = new();
    private readonly string connectionString;
    private WorkspaceState state;
    private CompiledModules active;

    public DateOnly StartDate { get; } = DateOnly.FromDateTime(LocalNow());

    private static DateTime LocalNow() =>
        TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Europe/Astrakhan").DateTime;

    internal DateTime RandomDeadline() =>
        StartDate.ToDateTime(TimeOnly.MinValue).AddMinutes(Random.Shared.Next(ScheduleHorizon.Minutes));

    public ScheduleWorkspace(IWebHostEnvironment environment, IConfiguration configuration)
    {
        var path = Path.GetFullPath(configuration["Scheduling:Database"] ?? "App_Data/demo.sqlite",
            environment.ContentRootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS workspace (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                version INTEGER NOT NULL,
                payload TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();

        command.CommandText = "SELECT payload FROM workspace WHERE id = 1";
        var payload = command.ExecuteScalar() as string;
        var saved = payload is null ? null : JsonSerializer.Deserialize<WorkspaceState>(payload)
            ?? throw new InvalidDataException("Не удалось прочитать состояние демо.");
        var sources = saved?.Sources ?? LoadDefaults();
        var (assembly, diagnostics) = ModuleCompiler.Compile(sources);
        active = assembly ?? throw new InvalidDataException(
            $"Не удалось загрузить рабочие модули. {string.Join(Environment.NewLine, diagnostics)}");

        Order[] initialOrders = [new("1", 12, 1, RandomDeadline()), new("2", 18, 2, RandomDeadline()), new("3", 30, 3, RandomDeadline())];
        state = saved ?? new(0, 0, 0, 0, BuildPlan(initialOrders, 0), initialOrders, sources);
        if (saved is null)
        {
            command.CommandText = "INSERT INTO workspace VALUES (1, 0, $payload)";
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(state));
            command.ExecuteNonQuery();
        }
    }

    public ScheduleSnapshot ReadPlan()
    {
        lock (gate)
            return Snapshot();
    }

    public OrderSnapshot ReadOrders()
    {
        lock (gate)
            return OrderView();
    }

    public OrderSnapshot SaveOrders(long revision, IReadOnlyList<Order> orders)
    {
        lock (gate)
        {
            RequireOrderRevision(revision);
            var next = ValidateOrders(orders);
            if (!state.Orders.SequenceEqual(next))
                Commit(state with { Orders = next, OrderRevision = state.OrderRevision + 1 });
            return OrderView();
        }
    }

    public SourceSnapshot ReadSources()
    {
        lock (gate)
            return SourceView();
    }

    public SourceSaveResult SaveDraft(string name, string source, long revision, bool add = false)
    {
        lock (gate)
        {
            if (revision != state.SourceRevision)
                return SourceConflict();
            if (!ValidSource(name, source))
                return new(null, ["Имя должно иметь вид Helper.cs. Размер исходника — до 100 000 символов."]);

            var current = state.Drafts ?? state.Sources;
            if (add && current.Keys.Contains(name, StringComparer.OrdinalIgnoreCase))
                return new(null, ["Модуль с таким именем уже есть."]);
            if (!add && !current.ContainsKey(name))
                return new(null, ["Модуль не найден."]);

            if (!current.TryGetValue(name, out var previous) || previous != source)
                StoreDrafts(new(current) { [name] = source });
            return new(SourceView(), []);
        }
    }

    public SourceSaveResult ImportSources(IReadOnlyDictionary<string, string> modules, long revision)
    {
        lock (gate)
        {
            if (revision != state.SourceRevision)
                return SourceConflict();
            if (modules.Count == 0 || modules.Any(module => !ValidSource(module.Key, module.Value)))
                return new(null, ["Нужны файлы .cs с именами вида Helper.cs и длиной до 100 000 символов."]);

            return ActivateSources(new(modules));
        }
    }

    public SourceSaveResult Rebuild(long revision)
    {
        lock (gate)
        {
            if (revision != state.SourceRevision)
                return SourceConflict();

            return ActivateSources(state.Drafts ?? state.Sources);
        }
    }

    private SourceSaveResult ActivateSources(Dictionary<string, string> sources)
    {
        var (assembly, diagnostics) = ModuleCompiler.Compile(sources);
        if (assembly is null)
            return new(null, diagnostics);

        try
        {
            if (!ReferenceEquals(sources, state.Sources) || state.Drafts is not null)
                Commit(state with { Sources = sources, Drafts = null, SourceRevision = state.SourceRevision + 1 });
        }
        catch
        {
            assembly.Unload();
            throw;
        }

        var previous = active;
        active = assembly;
        previous.Unload();
        return new(SourceView(), diagnostics);
    }

    private static SourceSaveResult SourceConflict() =>
        new(null, ["Модули изменены в другой вкладке. Скопируйте черновик и обновите страницу."]);

    private static bool ValidSource(string name, string source) =>
        Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]{0,39}\.cs\z") && source.Length <= 100_000;

    private void StoreDrafts(Dictionary<string, string> drafts)
    {
        var matchesActive = drafts.Count == state.Sources.Count &&
            drafts.All(draft => state.Sources.TryGetValue(draft.Key, out var source) && source == draft.Value);
        Commit(state with { Drafts = matchesActive ? null : drafts, SourceRevision = state.SourceRevision + 1 });
    }

    public ScheduleSnapshot Clear(long revision) =>
        ChangePlan(revision, _ => new(state.OrderRevision, [], []));

    public (ScheduleSnapshot Plan, OrderSnapshot Orders) Generate(
        long planRevision, long orderRevision, IReadOnlyList<Order> orders) =>
        GeneratePlan(planRevision, orderRevision, () => orders);

    public (ScheduleSnapshot Plan, OrderSnapshot Orders) GenerateScenario(long planRevision, long orderRevision) =>
        GeneratePlan(planRevision, orderRevision, () =>
        {
            var create = active.CreateOrderGenerator
                ?? throw new InvalidOperationException("В активном кейсе нет генератора заказов.");
            return create().Generate(StartDate)
                ?? throw new InvalidOperationException("Генератор должен вернуть список заказов.");
        });

    private (ScheduleSnapshot Plan, OrderSnapshot Orders) GeneratePlan(
        long planRevision, long orderRevision, Func<IReadOnlyList<Order>> createOrders)
    {
        lock (gate)
        {
            RequirePlanRevision(planRevision);
            RequireOrderRevision(orderRevision);
            var nextOrders = ValidateOrders(createOrders());
            var nextOrderRevision = state.Orders.SequenceEqual(nextOrders)
                ? state.OrderRevision
                : state.OrderRevision + 1;
            var plan = BuildPlan(nextOrders, nextOrderRevision);
            Commit(state with
            {
                Plan = plan,
                PlanRevision = state.PlanRevision + 1,
                Orders = nextOrders,
                OrderRevision = nextOrderRevision
            });
            return (Snapshot(), OrderView());
        }
    }

    public ScheduleSnapshot Align(long revision) => ChangePlan(revision, plan => plan with
    {
        Operations = AlignOperations(CopyOperations(plan.Operations), plan.Resources),
        PendingOperations = null
    });

    public ScheduleSnapshot Edit(long revision, string id, string resource, int start, int duration) =>
        ChangePlan(revision, plan =>
        {
            var current = plan.Operations.FirstOrDefault(operation => operation.Id == id)
                ?? throw new InvalidOperationException("Операция больше не существует.");
            var destination = plan.Resources.FirstOrDefault(item => item.Id == resource)
                ?? throw new InvalidOperationException("Ресурс для переноса больше не существует.");
            if (resource != current.Resource && current.AllowedResources is null)
            {
                var origin = plan.Resources.First(item => item.Id == current.Resource);
                if (string.IsNullOrWhiteSpace(origin.Kind) || origin.Kind != destination.Kind)
                    throw new InvalidOperationException(
                        $"Операцию «{current.Name}» нельзя перенести на ресурс «{destination.Name}». Выберите ресурс того же вида.");
            }

            var changed = current with { Resource = resource, Start = start, Duration = duration };
            ValidatePlacement(changed, destination.Name);
            if (changed == current)
                return plan;

            return plan with
            {
                Operations = plan.Operations.Select(operation => operation.Id == id ? changed : operation).ToArray(),
                PendingOperations = (plan.PendingOperations ?? []).Append(id).Distinct().ToArray()
            };
        });

    private PlanData BuildPlan(Order[] orders, long orderRevision)
    {
        var resources = ValidateResources(active.CreateResourceGenerator().Generate());
        var operations = active.CreateOperationGenerator().Generate(orders.ToArray(), CopyResources(resources));
        return new(orderRevision, resources, AlignOperations(operations, resources));
    }

    private Operation[] AlignOperations(IReadOnlyList<Operation>? operations, IReadOnlyList<Resource> resources)
    {
        if (operations is null || operations.Any(operation => operation is null))
            throw new InvalidOperationException("Генератор должен вернуть список операций без пустых элементов.");

        var resourceOrder = ResourceOrderLink.FromPlan(operations);
        var aligned = active.CreateAligner().Align(operations, CopyResources(resources), resourceOrder);
        return ValidateOperations(aligned, resources);
    }

    private ScheduleSnapshot ChangePlan(long revision, Func<PlanData, PlanData> change)
    {
        lock (gate)
        {
            RequirePlanRevision(revision);

            var next = change(state.Plan);
            Commit(state with { Plan = next, PlanRevision = state.PlanRevision + 1 });
            return Snapshot();
        }
    }

    private void RequirePlanRevision(long revision)
    {
        if (revision != state.PlanRevision)
            throw new InvalidOperationException("План уже изменён в другой вкладке. Показан свежий план.");
    }

    private void RequireOrderRevision(long revision)
    {
        if (revision != state.OrderRevision)
            throw new InvalidOperationException("Заказы изменены в другой вкладке. Обновите страницу.");
    }

    private OrderSnapshot OrderView() => new(state.OrderRevision, state.Orders.ToArray());

    private SourceSnapshot SourceView() =>
        new(state.SourceRevision, new Dictionary<string, string>(state.Drafts ?? state.Sources), state.Drafts is not null, active.CreateOrderGenerator is not null);

    private ScheduleSnapshot Snapshot() =>
        new(state.PlanRevision, state.Plan.OrderRevision, CopyResources(state.Plan.Resources),
            CopyOperations(state.Plan.Operations), state.Plan.PendingOperations?.ToArray() ?? []);

    private static Operation[] CopyOperations(IEnumerable<Operation> operations) =>
        operations.Select(operation => operation with
        {
            Predecessors = operation.Predecessors?.ToArray(),
            AllowedResources = operation.AllowedResources?.ToArray()
        }).ToArray();

    private static Resource[] CopyResources(IEnumerable<Resource> resources) =>
        resources.Select(resource => resource with { Periods = resource.Periods.ToArray() }).ToArray();

    private static Order[] ValidateOrders(IReadOnlyList<Order> orders)
    {
        if (orders.Count > 50)
            throw new InvalidOperationException("В песочнице можно создать до 50 заказов.");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validated = new Order[orders.Count];
        for (var index = 0; index < orders.Count; index++)
        {
            var order = orders[index];
            var id = order.Id.Trim();
            if (id.Length is < 1 or > 40 || !ids.Add(id))
                throw new InvalidOperationException("Имя заказа должно быть уникальным и содержать от 1 до 40 символов.");
            if (order.Portions < 1 || order.Priority < 1)
                throw new InvalidOperationException($"У заказа «{id}» число порций и приоритет должны быть положительными.");
            validated[index] = order with { Id = id };
        }

        return validated;
    }

    private static Resource[] ValidateResources(IReadOnlyList<Resource>? candidate)
    {
        if (candidate is null || candidate.Count > 150)
            throw new InvalidOperationException("Модуль должен вернуть список из 0–150 ресурсов.");

        var resources = new List<Resource>(candidate.Count);
        var ids = new HashSet<string>();
        foreach (var resource in candidate)
        {
            if (resource is null || !ValidLabel(resource.Id) || !ValidLabel(resource.Name) ||
                resource.Periods is null || resource.Periods.Any(period => period is null))
                throw new InvalidOperationException("У ресурса должны быть ID, название и список периодов ёмкости.");
            if (!ids.Add(resource.Id))
                throw new InvalidOperationException($"Идентификатор ресурса «{resource.Id}» повторяется.");

            var periods = resource.Periods.OrderBy(period => period.Start).ToArray();
            var previousEnd = 0;
            foreach (var period in periods)
            {
                if (period.Start < previousEnd || period.End <= period.Start || period.End > ScheduleHorizon.Minutes || period.Capacity < 0)
                    throw new InvalidOperationException(
                        $"Периоды ёмкости ресурса «{resource.Name}» должны лежать в пределах трёх суток и не пересекаться. Ёмкость должна быть неотрицательной.");
                previousEnd = period.End;
            }

            resources.Add(resource with { Periods = periods });
        }

        return resources.ToArray();
    }

    internal string[] FindPlanViolations(ScheduleSnapshot plan)
    {
        if (plan.PendingOperations.Count == 0)
            return [];

        var pending = plan.PendingOperations.ToHashSet();
        var operations = plan.Operations.OrderBy(operation => pending.Contains(operation.Id));
        return ScheduleViolations(operations, plan.Resources).ToArray();
    }

    private Operation[] ValidateOperations(IReadOnlyList<Operation>? candidate, IReadOnlyList<Resource> resources)
    {
        if (candidate is null)
            throw new InvalidOperationException("Модуль должен вернуть список операций.");

        var resourcesById = resources.ToDictionary(resource => resource.Id);
        var plan = candidate.ToArray();
        var ids = new HashSet<string>();
        foreach (var item in plan)
        {
            if (item is null || !ValidLabel(item.Id) || !ValidLabel(item.Order) ||
                !ValidLabel(item.Name) || !ValidLabel(item.Resource) || item.Step < 1)
                throw new InvalidOperationException("У операции должны быть ID, заказ, шаг, название и ресурс.");
            if (!ids.Add(item.Id))
                throw new InvalidOperationException("Идентификаторы операций должны быть уникальными.");
            if (!resourcesById.TryGetValue(item.Resource, out var resource))
                throw new InvalidOperationException($"Ресурс «{item.Resource}» для операции «{item.Name}» не найден.");
            ValidatePlacement(item, resource.Name);
        }

        if (ScheduleViolations(plan, resources).FirstOrDefault() is { } violation)
            throw new InvalidOperationException(violation);
        return CopyOperations(plan);
    }

    private IEnumerable<string> ScheduleViolations(IEnumerable<Operation> plan, IReadOnlyList<Resource> resources)
    {
        var capacityByResource = new Dictionary<string, (string Name, int[] Capacity)>();
        foreach (var resource in resources)
        {
            var capacity = new int[ScheduleHorizon.Minutes];
            foreach (var period in resource.Periods)
                Array.Fill(capacity, period.Capacity, period.Start, period.End - period.Start);
            capacityByResource.Add(resource.Id, (resource.Name, capacity));
        }

        foreach (var item in plan)
        {
            var resource = capacityByResource[item.Resource];
            int? firstOverload = null;
            for (var minute = item.Start; minute < item.End; minute++)
            {
                if (resource.Capacity[minute]-- <= 0)
                    firstOverload ??= minute;
            }

            if (firstOverload is { } start)
            {
                var time = StartDate.ToDateTime(TimeOnly.MinValue).AddMinutes(start);
                yield return $"Заказ №{item.Order}, «{item.Name}» (шаг {item.Step}): не хватает ёмкости ресурса «{resource.Name}» с {time:dd.MM HH:mm}.";
            }
        }

        foreach (var order in plan.GroupBy(item => item.Order))
        {
            var operations = order.ToDictionary(item => item.Id);
            Operation? previous = null;
            foreach (var item in order.OrderBy(item => item.Step))
            {
                if (previous?.Step == item.Step)
                    yield return $"Заказ №{order.Key}: несколько операций с номером шага {item.Step}.";

                IReadOnlyList<string> predecessors = item.Predecessors ?? (previous is null ? [] : [previous.Id]);
                foreach (var id in predecessors.Distinct())
                {
                    if (string.IsNullOrEmpty(id) || !operations.TryGetValue(id, out var prerequisite))
                    {
                        yield return $"Заказ №{item.Order}, «{item.Name}» (шаг {item.Step}): неизвестный предшественник.";
                    }
                    else if (prerequisite.End > item.Start)
                    {
                        yield return $"Заказ №{item.Order}, «{item.Name}» (шаг {item.Step}): начинается до завершения «{prerequisite.Name}» (шаг {prerequisite.Step}).";
                    }
                }

                previous = item;
            }
        }
    }

    private static void ValidatePlacement(Operation operation, string resourceName)
    {
        if (operation.Start is < 0 or >= ScheduleHorizon.Minutes || operation.Duration < 1 ||
            operation.Duration > ScheduleHorizon.Minutes - operation.Start)
            throw new InvalidOperationException("Операция должна длиться хотя бы минуту и помещаться в пределах трёх суток.");
        if (operation.AllowedResources is { } allowed && !allowed.Contains(operation.Resource, StringComparer.Ordinal))
            throw new InvalidOperationException($"Ресурс «{resourceName}» не подходит для операции «{operation.Name}».");
    }

    private static bool ValidLabel(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 80;

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private void Commit(WorkspaceState next)
    {
        next = next with { Version = state.Version + 1 };
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE workspace SET version = $next, payload = $payload
            WHERE id = 1 AND version = $previous
            """;
        command.Parameters.AddWithValue("$next", next.Version);
        command.Parameters.AddWithValue("$previous", state.Version);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(next));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("База изменена другим процессом. Перезапустите демо с отдельной базой.");

        state = next;
    }

    private static Dictionary<string, string> LoadDefaults()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return new[] { "GenerateOrders.cs", "GenerateResources.cs", "GenerateOperations.cs", "AlignOrders.cs", "BorschtTechnology.cs", "ResourceParking.cs" }.ToDictionary(name => name, name =>
        {
            using var stream = assembly.GetManifestResourceStream($"Defaults.{name}")!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        });
    }

    private sealed record PlanData(long OrderRevision, Resource[] Resources, Operation[] Operations,
        string[]? PendingOperations = null);

    private sealed record WorkspaceState(long Version, long PlanRevision, long SourceRevision, long OrderRevision,
        PlanData Plan, Order[] Orders, Dictionary<string, string> Sources, Dictionary<string, string>? Drafts = null);
}
