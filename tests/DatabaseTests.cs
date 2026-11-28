using CCC.CompositionApi.CustomFiltering;
using Microsoft.Data.SqlClient;
using QBM.CompositionApi.Crud;
using QBM.CompositionApi.Definition;
using QBM.CompositionApi.Dto;

internal static class DatabaseTests
{
    // Opt-in smoke check of stored data through SQL. No writes or API-server deployment.
    public static async Task RunAsync()
    {
        using var connection = new SqlConnection(
            Environment.GetEnvironmentVariable("CUSTOM_FILTER_TEST_CONNECTION") ??
            "Server=localhost;Database=OneIM10;Integrated Security=True;TrustServerCertificate=True;Application Name=CustomFiltering.ReadOnlyTests");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT UID_CCC_CustomFilters, CCC_EndPoint, CCC_UrlParameter, CCC_Title, CCC_Description, CCC_Options
            FROM dbo.CCC_CustomFilters
            WHERE XMarkedForDeletion = 0 OR XMarkedForDeletion IS NULL
            ORDER BY UID_CCC_CustomFilters
            """;
        using var reader = await command.ExecuteReaderAsync();
        var filters = new List<CustomFilter>();
        while (await reader.ReadAsync())
        {
            string Value(int index) => reader.IsDBNull(index) ? string.Empty : reader.GetString(index);
            filters.Add(CustomFilterRepository.FromValues(Value(0), Value(1), Value(2), Value(3), Value(4), Value(5)));
        }
        FilterTests.Check(filters.Count > 0, "database contains active filter records");
        var methods = filters.Select(filter => filter.MethodName).Distinct(StringComparer.Ordinal)
            .Select(endpoint => (IMethod)Method.Define(endpoint).FromTable("PersonWantsOrg").EnableRead()).ToArray();
        foreach (var filter in filters)
            CustomDynamicFilter.ValidateOptions(filter);
        var total = 0;
        foreach (var method in methods)
        {
            var endpoint = new CustomFilterEndpoint(method.GetCrudModel(), (_, _) =>
                Task.FromResult<IReadOnlyList<CustomFilter>>(filters));
            var model = await endpoint.AddToDataModelAsync(new DataModel(),
                RequestPipelineTests.Request(DynamicFilterTests.Session("sql-smoke-user"), method), CancellationToken.None);
            total += model.Filters.Length;
        }
        FilterTests.Check(total == filters.Count, "database rows map to request-scoped datamodel filter groups");
        Console.WriteLine($"PASS {connection.Database}: {filters.Count} record(s), {filters.Sum(filter => filter.Options.Count)} option(s)");
    }
}
