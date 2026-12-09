using System.Runtime.Loader;

internal static class Program
{
    private static int Main()
    {
        var root = (string?)AppContext.GetData("RimStream.GamePath") ?? throw new InvalidOperationException();
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            if (name.Name is not { Length: > 0 } simpleName || Path.GetFileName(simpleName) != simpleName)
                return null;
            var path = Path.Combine(root, simpleName + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        return NativeChecks.Run();
    }
}
