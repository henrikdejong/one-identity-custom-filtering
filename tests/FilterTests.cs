using CCC.CompositionApi.CustomFiltering;
using QBM.CompositionApi.Crud;
using QBM.CompositionApi.Definition;

internal static class FilterTests
{
    public static void Run()
    {
        var method = Method.Define("itshop/requests").FromTable("PersonWantsOrg").EnableRead();
        var registry = new CustomFilterRegistry();
        registry.Apply(method);
        registry.Apply(method);
        Check(method.GetCrudModel().Read.ClauseProviders.OfType<CustomFilterEndpoint>().Count() == 1 &&
            method.RouteProviders.OfType<CustomFilterRouteProvider>().Count() == 1,
            "repeated registration installs one stateless handler per endpoint");
        Check(method.GetCrudModel().Read.DynamicFilters.Count == 0,
            "no database filter names or options are registered globally");
        Check(method.Settings.Validators.OfType<CustomFilterParameterValidator>().Count() == 1,
            "repeated registration decorates the OOTB parameter validator exactly once");
        var publicMethod = Method.Define("public").FromTable("Person").EnableRead();
        publicMethod.Settings.AllowUnauthenticated = true;
        registry.Apply(publicMethod);
        Check(!publicMethod.GetCrudModel().Read.ClauseProviders.OfType<CustomFilterEndpoint>().Any(),
            "unauthenticated APIs cannot load filters through the service session");

        var mapped = Make("mapped", "custom_one", endpoint: " /itshop/requests/ ");
        Check(mapped.MethodName == "itshop/requests" && mapped.Options.Count == 1, "database-column mapping");
        ExpectInvalid(() => CustomDynamicFilter.ValidateOptions(Make("duplicate-options", "custom", """
            [{"ParameterValue":"x","Clause":"1=1"},{"ParameterValue":"x","Clause":"1=0"}]
            """)), "duplicate option values");
        ExpectInvalid(() => CustomDynamicFilter.ValidateOptions(Make("null-option", "custom", "[null]")), "null option");
        ExpectInvalid(() => CustomDynamicFilter.ValidateOptions(Make("empty-clause", "custom", """
            [{"ParameterValue":"x","Clause":""}]
            """)), "blank clause");
        ExpectInvalid(() => Make("invalid-json", "custom", "not json"), "malformed options JSON");
        Check(mapped.Operator == CustomFilterOperator.Or, "legacy arrays default to OR");
        var combined = Make("and-json", json: """{"Operator":"AND","Options":[{"ParameterValue":"x","Clause":"1=1"}]}""");
        Check(combined.Operator == CustomFilterOperator.And && combined.Options.Count == 1,
            "per-record operator and options are read from CCC_Options");
        ExpectInvalid(() => Make("object-json", json: "{}"), "object format requires Operator and Options");
        ExpectInvalid(() => Make("bad-operator", json: """{"Operator":"XOR","Options":[]}"""), "unknown operators are rejected");
        ExpectInvalid(() => Make("missing-options", json: """{"Operator":"AND"}"""), "missing Options array is rejected");
        ExpectInvalid(() => Make("null-options", json: """{"Operator":"OR","Options":null}"""), "null Options array is rejected");
        ExpectInvalid(() => CustomDynamicFilter.ValidateOptions(Make("comma-value", json:
            """[{"ParameterValue":"a,b","Clause":"1=1"}]""")), "option identifiers cannot contain the delimiter");
        ExpectInvalid(() => Make("null-json", "custom", "null"), "JSON null is rejected");
    }

    internal static CustomFilter Make(string uid, string parameter = "custom_filter", string? json = null, string endpoint = "itshop/requests") =>
        CustomFilterRepository.FromValues(uid, endpoint, parameter, "Test", "Test filter",
            json ?? """[{"ParameterValue":"mine","DisplayName":"Mine","Clause":"UID_PersonOrdered = %UserID%"}]""");

    internal static void ExpectInvalid(Action action, string name)
    {
        try { action(); }
        catch (InvalidOperationException) { Console.WriteLine("PASS " + name); return; }
        throw new InvalidOperationException("Expected validation failure: " + name);
    }

    internal static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("Failed: " + name);
        Console.WriteLine("PASS " + name);
    }
}
