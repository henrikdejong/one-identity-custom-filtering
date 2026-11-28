using System.Reflection;
using CCC.CompositionApi.CustomFiltering;
using VI.Base;
using VI.DB;
using VI.DB.Entities;
using VI.DB.Permissions;

internal static class RepositoryTests
{
    public static async Task RunAsync()
    {
        var queryCount = 0;
        var canSee = false;
        IEntity[] visibleRows = [];
        Query lastQuery = default;
        var tablePermissions = Stub<ITablePermissions>.Create((method, _) => method.Name switch
        {
            "get_CanSee" => canSee,
            _ => throw new NotSupportedException(method.Name)
        });
        var permissionProvider = Stub<IPermissionProvider>.Create((method, args) =>
        {
            FilterTests.Check(method.Name == "GetPermissionsAsync" &&
                (string)args![0]! == "CCC_CustomFilters", "checks effective configuration table permissions");
            return Task.FromResult(tablePermissions);
        });
        var emptyRows = Stub<IEntityCollection>.Create((method, _) => method.Name switch
        {
            "get_Count" => visibleRows.Length,
            "GetEnumerator" => ((IEnumerable<IEntity>)visibleRows).GetEnumerator(),
            _ => throw new NotSupportedException(method.Name)
        });
        var source = Stub<IEntitySource>.Create((method, args) =>
        {
            if (method.Name != "GetCollectionAsync") throw new NotSupportedException(method.Name);
            queryCount++;
            lastQuery = (Query)args![0]!;
            return Task.FromResult(emptyRows);
        });
        var identitySession = DynamicFilterTests.Session("repository-user");
        var session = Stub<ISession>.Create((method, _) =>
        {
            if (method.Name == "get_Principal") return identitySession.Principal;
            if (method.Name != "Resolve") throw new NotSupportedException(method.Name);
            var serviceType = method.GetGenericArguments().Single();
            if (serviceType == typeof(IPermissionProvider)) return permissionProvider;
            if (serviceType == typeof(IEntitySource)) return source;
            if (serviceType == typeof(ISqlFormatter)) return identitySession.SqlFormatter();
            throw new NotSupportedException(serviceType.FullName);
        });

        var hidden = await CustomFilterRepository.LoadAsync(session, CancellationToken.None);
        FilterTests.Check(hidden.Count == 0 && queryCount == 0,
            "no table permission hides custom filters without querying or blocking standard APIs");

        canSee = true;
        var filters = await CustomFilterRepository.LoadAsync(session, CancellationToken.None);
        FilterTests.Check(filters.Count == 0 && queryCount == 1,
            "readable empty table remains a valid empty configuration");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await CustomFilterRepository.LoadAsync(session, cancelled.Token);
            throw new InvalidOperationException("Expected cancellation before loading permissions.");
        }
        catch (OperationCanceledException)
        {
            FilterTests.Check(queryCount == 1, "cancelled load does not query the database");
        }

        var values = new Dictionary<string, string>
        {
            ["UID_CCC_CustomFilters"] = "visible-record",
            ["CCC_EndPoint"] = "itshop/requests",
            ["CCC_UrlParameter"] = "custom_filter",
            ["CCC_Title"] = "Custom Filters",
            ["CCC_Description"] = "Description",
            ["CCC_Options"] = """[{"ParameterValue":"mine","DisplayName":"Mine","Clause":"UID_PersonOrdered = %UserID%"}]"""
        };
        visibleRows = [Stub<IEntity>.Create((method, args) => method.Name == "GetValue"
            ? new DbVal(values[(string)args![0]!]) : throw new NotSupportedException(method.Name))];
        var dynamicFilter = new CustomDynamicFilter(DynamicFilterTests.Registration);
        var request = DynamicFilterTests.Request(session);
        var options = await dynamicFilter.GetOptionsAsync(request);
        var clauses = await dynamicFilter.GetClausesAsync(request, "mine");
        FilterTests.Check(options.Single().Value == "mine" &&
            clauses.Cast<WhereClause>().Single().Where == "UID_PersonOrdered = N'repository-user'" && queryCount == 2,
            "one request shares one entity-source read between option loading and clause creation");
        FilterTests.Check(lastQuery.Table.Tablename == "CCC_CustomFilters" &&
            lastQuery.Clauses.OfType<WhereClause>().Any(clause => clause.Where.Contains("XMarkedForDeletion") &&
                clause.Where.Contains("CCC_EndPoint") && clause.Where.Contains("N'itshop/requests'")),
            "repository query filters by active flag and endpoint in the database");
        await dynamicFilter.GetOptionsAsync(DynamicFilterTests.Request(session));
        FilterTests.Check(queryCount == 2, "a new request reuses configuration cached for the same user's session");
        await CustomFilterRepository.LoadAsync(session, "test/quoted'endpoint", CancellationToken.None);
        FilterTests.Check(lastQuery.Clauses.OfType<WhereClause>().Any(clause => clause.Where.Contains("N'test/quoted''endpoint'")),
            "the endpoint comparison uses One Identity SQL escaping");
    }

    public class Stub<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[]?, object?> _invoke = null!;

        public static T Create(Func<MethodInfo, object?[]?, object?> invoke)
        {
            var proxy = DispatchProxy.Create<T, Stub<T>>();
            ((Stub<T>)(object)proxy)._invoke = invoke;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => _invoke(method!, args);
    }
}
