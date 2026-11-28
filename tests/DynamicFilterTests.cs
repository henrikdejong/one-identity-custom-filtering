using System.Web;
using CCC.CompositionApi.CustomFiltering;
using NLog;
using NLog.Config;
using NLog.Targets;
using QBM.CompositionApi.Handling;
using VI.DB;
using VI.DB.Auth;
using VI.DB.Entities;
using VI.DB.Implementation;

internal static class DynamicFilterTests
{
    internal static readonly CustomFilterRegistration Registration =
        new("itshop/requests", "custom_filter", "Custom Filters", "Custom Filters for Request History");

    public static async Task RunAsync()
    {
        var originalConfig = LogManager.Configuration;
        var target = new MemoryTarget("test") { Layout = "${level}|${message}|${exception:format=message}" };
        var config = new LoggingConfiguration();
        config.AddRule(LogLevel.Trace, LogLevel.Fatal, target, "Custom Filtering");
        LogManager.Configuration = config;
        try
        {
            var expected = await CheckRequestsAsync();
            LogManager.Flush();
            FilterTests.Check(target.Logs.Any(line => line.Contains("Info|CustomFiltering: Loaded 1 options")) &&
                target.Logs.Any(line => line.Contains("Warn|CustomFiltering: Rejected")) &&
                target.Logs.Any(line => line.Contains("Error|CustomFiltering: Configuration loading failed")) &&
                target.Logs.Any(line => line.Contains("Trace|CustomFiltering: Building filter clause")),
                "NLog retains option loading, rejection, error and clause diagnostics");
            FilterTests.Check(target.Logs.Any(line =>
                    line.StartsWith("Info|CustomFiltering: Final custom filter clause") &&
                    line.Contains("endpoint itshop/requests, parameter custom_filter, operator OR, selected options mine,team:") &&
                    line.EndsWith(expected.Or + "|", StringComparison.Ordinal)) &&
                target.Logs.Any(line =>
                    line.StartsWith("Info|CustomFiltering: Final custom filter clause") &&
                    line.Contains("endpoint itshop/requests, parameter custom_filter, operator AND, selected options mine,team:") &&
                    line.EndsWith(expected.And + "|", StringComparison.Ordinal)),
                "NLog Info shows the exact returned OR and AND clauses, selected options and resolved identity");
        }
        finally
        {
            LogManager.Configuration = originalConfig;
        }
    }

    private static async Task<(string Or, string And)> CheckRequestsAsync()
    {
        var alice = Session("alice'quoted");
        var bob = Session("bob");
        var aliceRequest = Request(alice);
        var bobRequest = Request(bob);
        var aliceFilter = FilterTests.Make("alice-record");
        var bobFilter = FilterTests.Make("bob-record", json:
            """[{"ParameterValue":"team","DisplayName":"My team","Clause":"UID_PersonHead = %UserID%"}]""");
        IReadOnlyList<CustomFilter> aliceRows = [aliceFilter];
        IReadOnlyList<CustomFilter> bobRows = [bobFilter];
        var queryCount = 0;
        var filter = new CustomDynamicFilter(Registration, async (session, ct) =>
        {
            Interlocked.Increment(ref queryCount);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (ReferenceEquals(session, alice)) return aliceRows;
            if (ReferenceEquals(session, bob)) return bobRows;
            throw new InvalidOperationException("The request session must reach the repository unchanged.");
        });
        FilterTests.Check(queryCount == 0, "constructing a dynamic filter does not read configuration");
        var results = await Task.WhenAll(filter.GetOptionsAsync(aliceRequest), filter.GetOptionsAsync(bobRequest));
        FilterTests.Check(results[0].Single().Value == "mine" && results[1].Single().Value == "team",
            "concurrent users receive options from their own sessions");
        var clauses = (await filter.GetClausesAsync(aliceRequest, "mine")).Cast<WhereClause>().ToArray();
        FilterTests.Check(clauses.Single().Where == "UID_PersonOrdered = N'alice''quoted'",
            "selected clause uses current identity and real One Identity SQL escaping");
        await ExpectAsync<HttpException>(() => filter.GetClausesAsync(bobRequest, "mine"),
            "another user's option is rejected", error => error.GetHttpCode() == 400);
        await ExpectAsync<HttpException>(() => filter.GetClausesAsync(aliceRequest, "mine,team"),
            "a selection containing a hidden option is rejected as a whole", error => error.GetHttpCode() == 400);

        const string options = """[{"ParameterValue":"mine","Clause":"UID_PersonOrdered = %UserID% OR Flag = 1"},{"ParameterValue":"team","Clause":"UID_PersonHead = %UserID%"}]""";
        aliceRows = [FilterTests.Make("multiple", json: options)];
        aliceRequest = Request(alice = Session("alice'quoted"));
        var orClause = (await filter.GetClausesAsync(aliceRequest, "mine,team")).Cast<WhereClause>().Single().Where;
        FilterTests.Check(orClause == "((UID_PersonOrdered = N'alice''quoted' OR Flag = 1) OR (UID_PersonHead = N'alice''quoted'))",
            "multiple selections combine with OR and preserve SQL expression grouping");
        aliceRows = [FilterTests.Make("multiple", json: "{\"Operator\":\"AND\",\"Options\":" + options + "}")];
        aliceRequest = Request(alice = Session("alice'quoted"));
        var andClause = (await filter.GetClausesAsync(aliceRequest, "mine,team")).Cast<WhereClause>().Single().Where;
        FilterTests.Check(andClause == "((UID_PersonOrdered = N'alice''quoted' OR Flag = 1) AND (UID_PersonHead = N'alice''quoted'))",
            "a fresh login session reads the changed operator");
        FilterTests.Check((await filter.GetClausesAsync(aliceRequest, "team,team")).Cast<WhereClause>().Single().Where ==
            "UID_PersonHead = N'alice''quoted'", "duplicate selected values are applied once");
        foreach (var invalid in new[] { "mine,", ",mine", "mine,,team", "mine,unknown", "mine,team OR 1=1" })
            await ExpectAsync<HttpException>(() => filter.GetClausesAsync(aliceRequest, invalid),
                "malformed or forged multi-selection is rejected: " + invalid, error => error.GetHttpCode() == 400);

        aliceRows = [];
        aliceRequest = Request(alice = Session("alice'quoted"));
        FilterTests.Check((await filter.GetOptionsAsync(aliceRequest)).Count == 0,
            "a fresh session sees deletion or loss of row visibility");
        await ExpectAsync<HttpException>(() => filter.GetClausesAsync(aliceRequest, "mine"),
            "a previously selected but deleted option cannot run unfiltered", error => error.GetHttpCode() == 400);
        aliceRows = [FilterTests.Make("other-endpoint", endpoint: "other/endpoint"), FilterTests.Make("other-parameter", "other")];
        aliceRequest = Request(alice = Session("alice'quoted"));
        FilterTests.Check((await filter.GetOptionsAsync(aliceRequest)).Count == 0,
            "only the registered endpoint and parameter supply options");
        aliceRows = [aliceFilter, FilterTests.Make("duplicate", "CUSTOM_FILTER")];
        aliceRequest = Request(alice = Session("alice'quoted"));
        await ExpectAsync<InvalidOperationException>(() => filter.GetOptionsAsync(aliceRequest),
            "duplicate visible configuration records fail with context", error => error.Message.Contains("duplicate"));
        aliceRows = [FilterTests.Make("bad-options", json: "[null]")];
        aliceRequest = Request(alice = Session("alice'quoted"));
        await ExpectAsync<InvalidOperationException>(() => filter.GetOptionsAsync(aliceRequest),
            "invalid options fail during a user request", error => error.Message.Contains("bad-options"));
        aliceRows = [aliceFilter];
        aliceRequest = Request(alice = Session("alice'quoted"));
        var beforeCancel = queryCount;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ExpectAsync<OperationCanceledException>(() => filter.GetOptionsAsync(aliceRequest, cancelled.Token),
            "cancelled request does not load options");
        FilterTests.Check(queryCount == beforeCancel, "cancelled request never enters the repository");
        FilterTests.Check(CustomDynamicFilter.BuildClause(Session(""), "UID_PersonOrdered = %UserID%") == "1=0",
            "absent identity matches no records");

        var denied = new CustomDynamicFilter(Registration, (_, _) =>
            throw new UnauthorizedAccessException("Test read denied"));
        await ExpectAsync<UnauthorizedAccessException>(() => denied.GetOptionsAsync(Request(alice)),
            "permission failure is propagated instead of falling back to cached options");
        FilterTests.Check((await filter.GetOptionsAsync(bobRequest)).Single().Value == "team",
            "another user's empty or invalid configuration does not mutate shared filters");
        return (orClause, andClause);
    }

    internal static IRequest Request(ISession session) => RepositoryTests.Stub<IRequest>.Create((method, _) =>
        method.Name switch
        {
            "get_Session" => session,
            "get_SessionGroup" or "get_MethodSet" => null,
            _ => throw new NotSupportedException(method.Name)
        });

    internal static ISession Session(string uid)
    {
        var user = RepositoryTests.Stub<IUserIdentity>.Create((method, _) =>
            method.Name == "get_Uid" ? uid : throw new NotSupportedException(method.Name));
        var principal = RepositoryTests.Stub<IExtendedPrincipal>.Create((method, _) =>
            method.Name == "get_User" ? user : throw new NotSupportedException(method.Name));
        var formatter = new MicrosoftSqlFormatter();
        return RepositoryTests.Stub<ISession>.Create((method, _) =>
        {
            if (method.Name == "get_Principal") return principal;
            if (method.Name == "Resolve" && method.GetGenericArguments().Single() == typeof(ISqlFormatter)) return formatter;
            throw new NotSupportedException(method.Name);
        });
    }

    internal static async Task ExpectAsync<T>(Func<Task> action, string name, Func<T, bool>? predicate = null) where T : Exception
    {
        try { await action(); }
        catch (T error) when (predicate == null || predicate(error))
        {
            Console.WriteLine("PASS " + name);
            return;
        }
        throw new InvalidOperationException("Expected failure: " + name);
    }
}
