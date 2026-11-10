using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DevFest.Scheduling.Engine;

internal static class ModuleCompiler
{
    private static readonly MetadataReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Append(typeof(Operation).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
        .ToArray();

    public static (CompiledModules? Assembly, string[] Diagnostics) Compile(
        IReadOnlyDictionary<string, string> sources)
    {
        var trees = sources.Select(source => CSharpSyntaxTree.ParseText(source.Value, path: source.Key));
        var compilation = CSharpCompilation.Create("DevFest.Modules", trees, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release));

        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        var diagnostics = result.Diagnostics
            .Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning)
            .Select(diagnostic => diagnostic.ToString())
            .ToArray();

        if (!result.Success)
            return (null, diagnostics);

        image.Position = 0;
        var context = new AssemblyLoadContext("DevFest.Modules", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(image);
            var resources = Bind<Func<IReadOnlyList<Resource>>>(assembly, "GenerateResources");
            var operations = Bind<Func<IReadOnlyList<Resource>, IReadOnlyList<Operation>>>(
                assembly, "GenerateOperations");
            var align = Bind<Func<IReadOnlyList<Operation>, IReadOnlyList<Resource>, IReadOnlyList<Operation>>>(
                assembly, "AlignOrders");
            return (new(context, resources, operations, align), diagnostics);
        }
        catch (Exception exception) when (exception is ArgumentException or MissingMethodException
            or TypeLoadException or AmbiguousMatchException or BadImageFormatException)
        {
            context.Unload();
            return (null, [.. diagnostics, exception.Message]);
        }
    }

    private static T Bind<T>(Assembly assembly, string typeName) where T : Delegate
    {
        var name = $"DemoModules.{typeName}";
        var signature = typeof(T).GetMethod("Invoke")!;
        var parameters = signature.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
        var method = assembly.GetType(name)?.GetMethod("Run", BindingFlags.Public | BindingFlags.Static,
            binder: null, types: parameters, modifiers: null);

        if (method is null || method.ReturnType != signature.ReturnType || method.IsGenericMethod)
            throw new MissingMethodException($"Проверьте сигнатуру {name}.Run в стартовом исходнике.");

        return method.CreateDelegate<T>();
    }
}

internal sealed record CompiledModules(
    AssemblyLoadContext Context,
    Func<IReadOnlyList<Resource>> GenerateResources,
    Func<IReadOnlyList<Resource>, IReadOnlyList<Operation>> GenerateOperations,
    Func<IReadOnlyList<Operation>, IReadOnlyList<Resource>, IReadOnlyList<Operation>> Align)
{
    public void Unload() => Context.Unload();
}
