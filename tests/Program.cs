using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

var productDirectory = Environment.GetEnvironmentVariable("OneIdentityInstallDir") ?? @"E:\One Identity\OneIM10";
AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    if (name.Name == "Microsoft.Data.SqlClient")
    {
        foreach (var framework in new[] { "net10.0", "net9.0", "net8.0" })
        {
            var sqlClient = Path.Combine(productDirectory, "runtimes", "win", "lib", framework, name.Name + ".dll");
            if (File.Exists(sqlClient))
                return AssemblyLoadContext.Default.LoadFromAssemblyPath(sqlClient);
        }
    }
    var path = Path.Combine(productDirectory, name.Name + ".dll");
    return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
};

AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
{
    var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    var path = Path.Combine(productDirectory, "runtimes", "win-" + architecture, "native", name);
    return File.Exists(path) ? NativeLibrary.Load(path) : IntPtr.Zero;
};

return await TestEntry.RunAsync(args);

internal static class TestEntry
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            FilterTests.Run();
            await RequestPipelineTests.RunAsync();
            await ParameterValidationTests.RunAsync();
            await CacheTests.RunAsync();
            await SessionCacheTests.RunAsync();
            await RepositoryTests.RunAsync();
            await DynamicFilterTests.RunAsync();
            if (args.Contains("--database", StringComparer.Ordinal))
                await DatabaseTests.RunAsync();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
