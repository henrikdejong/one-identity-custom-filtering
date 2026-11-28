using CCC.CompositionApi.CustomFiltering;
using Microsoft.Extensions.Primitives;
using QBM.CompositionApi.ApiManager;
using QBM.CompositionApi.Crud;
using QBM.CompositionApi.Definition;
using QBM.CompositionApi.Handling;
using VI.DB.Entities;

internal static class ParameterValidationTests
{
    public static async Task RunAsync()
    {
        var method = Method.Define("itshop/requests").FromTable("PersonWantsOrg").EnableRead();
        method.WithParameter("PageSize", typeof(int));
        method.WithParameter(new RequestParameter("mode")
        {
            IsInQuery = true, Values = new object[] { "valid" }, DefaultValue = "valid"
        });
        var alice = DynamicFilterTests.Session("alice");
        var bob = DynamicFilterTests.Session("bob");
        IReadOnlyList<CustomFilter> rows = [FilterTests.Make("visible")];
        var reads = 0;
        var endpoint = new CustomFilterEndpoint(method.GetCrudModel(), async (session, ct) =>
        {
            Interlocked.Increment(ref reads);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            return ReferenceEquals(session, alice) ? rows : [];
        });
        var original = method.Settings.Validators.Single();
        var request = RequestPipelineTests.Request(alice, method, ("PageSize", "20"), ("custom_filter", "mine"));
        FilterTests.Check((await original.ValidateAsync(request)).Single().ErrorCode == "ApiServer0030",
            "reproduced the observed undefined-parameter failure with the real product validator");

        var extra = RepositoryTests.Stub<IRequestValidator>.Create((member, _) => member.Name switch
        {
            "get_Name" => "ExtraValidator",
            "ValidateAsync" => Task.FromResult<IEnumerable<ValidationError>>([new() { ErrorCode = "extra", Message = "Preserved" }]),
            _ => throw new NotSupportedException(member.Name)
        });
        method.Settings.Validators.Add(extra);
        CustomFilterParameterValidator.Install(method, endpoint);
        var validator = method.Settings.Validators.OfType<CustomFilterParameterValidator>().Single();
        FilterTests.Check(ReferenceEquals(method.Settings.Validators.Last(), extra), "other request validators and their order are preserved");
        FilterTests.Check(!(await validator.ValidateAsync(request)).Any(), "a visible custom parameter passes the real OOTB parameter check");
        FilterTests.Check((await endpoint.GetClausesAsync(request)).Cast<WhereClause>().Single().Where == "UID_PersonOrdered = N'alice'",
            "the validated request reaches the clause provider with its parameter intact");
        FilterTests.Check(reads == 1, "parameter validation and filtering share exactly one database read per request");

        var concurrent = await Task.WhenAll(validator.ValidateAsync(request),
            validator.ValidateAsync(RequestPipelineTests.Request(bob, method, ("custom_filter", "mine"))));
        FilterTests.Check(!concurrent[0].Any() && concurrent[1].Single().ErrorCode == "ApiServer0030",
            "concurrent users cannot inherit each other's permitted parameter names");
        var mixed = await validator.ValidateAsync(RequestPipelineTests.Request(alice, method,
            ("custom_filter", "mine"), ("unknown", "x"), ("mode", "invalid")));
        FilterTests.Check(mixed.Count() == 2 && mixed.Any(error => error.ErrorCode == "ApiServer0007") &&
            mixed.Any(error => error.ErrorCode == "ApiServer0030"), "native invalid values and unrelated unknown names still fail");
        var beforeNative = reads;
        FilterTests.Check(!(await validator.ValidateAsync(RequestPipelineTests.Request(bob, method, ("PageSize", "20")))).Any() &&
            reads == beforeNative, "native-only validation performs no custom database query");
        FilterTests.Check(!(await validator.ValidateAsync(RequestPipelineTests.Request(alice, method, ("CUSTOM_FILTER", "mine")))).Any(),
            "custom parameter names match the clause provider case-insensitively");

        var write = RequestPipelineTests.Request(alice, method, ("custom_filter", "mine"));
        write.Context.Request.Method = "POST";
        write.Route.HttpMethods.Add("POST", write.Route.HttpMethods["GET"]);
        var beforeWrite = reads;
        FilterTests.Check((await validator.ValidateAsync(write)).Single().ErrorCode == "ApiServer0030" && reads == beforeWrite,
            "write requests do not gain custom read parameters");
        var single = RequestPipelineTests.Request(alice, method, ("custom_filter", "mine"));
        ((MethodRoute)single.Route).UrlSuffix = "/{uid}";
        FilterTests.Check((await validator.ValidateAsync(single)).Single().ErrorCode == "ApiServer0030",
            "other routes do not accept a filter they cannot apply");

        request.Context.Request.Query = new Microsoft.AspNetCore.Http.QueryCollection(
            new Dictionary<string, StringValues> { ["custom_filter"] = new(new[] { "mine", "mine" }) });
        var duplicate = RequestPipelineTests.Request(alice, method, ("custom_filter", "mine"));
        // Construct the repeated parameter as it is exposed by ASP.NET's query parser.
        var repeated = RepositoryTests.Stub<IRequest>.Create((member, args) =>
            member.Name == "get_Parameters" ? request.Context.Request.Query : member.Invoke(duplicate, args));
        await DynamicFilterTests.ExpectAsync<System.Web.HttpException>(() => endpoint.GetClausesAsync(repeated),
            "repeated query keys remain invalid; multi-selection uses the delimiter", error => error.GetHttpCode() == 400);

        rows = [FilterTests.Make("renamed", "new_parameter")];
        alice = DynamicFilterTests.Session("alice");
        FilterTests.Check((await validator.ValidateAsync(RequestPipelineTests.Request(alice, method, ("custom_filter", "mine")))).Any() &&
            !(await validator.ValidateAsync(RequestPipelineTests.Request(alice, method, ("new_parameter", "mine")))).Any(),
            "a parameter rename is reflected for a fresh user session without a server restart");
        FilterTests.Check(!method.Settings.Parameters.Any(parameter => parameter.Name is "custom_filter" or "new_parameter"),
            "per-user parameter names are never written to shared route metadata");
    }
}
