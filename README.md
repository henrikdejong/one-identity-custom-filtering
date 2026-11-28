# One Identity Custom Filtering

User-aware filtering for the One Identity Manager 10 Portal API. Define filter
groups in the database, show each user the groups they are allowed to read,
and apply selections on the server using configurable AND/OR rules.

- [Concept and business benefits](custom-filtering-overview.md)
- [Development manual](developmentmanual.md)
- [Dutch developer manual](ONTWIKKELAARSHANDLEIDING.md)
- [Manual database extension](database/readme.md)
- [Product dependencies and repository contents](DEPENDENCIES.md)

## Quick start

Download the compiled plugin DLL from [release v1.0.0](https://github.com/henrikdejong/one-identity-custom-filtering/releases/tag/v1.0.0).
It requires your own licensed One Identity Manager 10 installation; product DLLs
are supplied by the API Server. Follow the [manual database extension guide](database/readme.md)
and the deployment section below.

To build from source instead, also install the .NET 10 SDK:

```powershell
git clone https://github.com/henrikdejong/one-identity-custom-filtering.git
cd one-identity-custom-filtering
$env:OneIdentityInstallDir = 'C:\Path\To\OneIdentity\10'
dotnet build .\OneIdentityCustomFiltering.sln -c Release
dotnet run --project .\tests\CustomFiltering.Tests.csproj -c Release --no-build
```

The default regression suite does not access your live database. Before
deployment, configure the custom table and permissions described in the
[database guide](database/readme.md), then follow the deployment section below.

## What the plugin does

Version 1.0.0 for the One Identity Manager 10 Portal API. All data from
`CCC_CustomFilters` is read through the authenticated user's session:
endpoint, parameter name, title, description, and options. The plugin does not
use a service account to read this table and reads nothing from this table
during `Build()`.

## Per-user behavior

The One Identity object layer determines which records a user may read.
A user sees only filter groups from their own visible records.
Without table read permission or visible records, they receive no custom
filters; the standard functionality remains available.

1. `Build()` connects general handlers to existing, authenticated
   CRUD read endpoints. These handlers contain no database configuration.
2. For `<endpoint>/datamodel`, the plugin first checks the configuration cache
   for this user session and endpoint. Only if it is missing or
   expired does it read `CCC_CustomFilters` through `request.Session`. The
   OOTB datamodel is then extended with the visible filter groups.
   Standard filters and other datamodel information are preserved.
3. For a GET request to the read endpoint, OOTB parameter validation remains
   active. `CustomFilterParameterValidator` allows additional parameter names
   only when they appear in the configuration visible to `request.Session`.
   Unknown or hidden names and invalid native values remain errors.
4. An `IClauseProvider` uses the same configuration snapshot as
   parameter validation, checks every selected option, and combines the selections
   using the operator configured in that record. New HTTP requests also use
   this configuration while the session cache remains valid.

The additional parameter validation resolves `The request contains undefined parameters
(custom_filter)`. That error occurred before the filter clauses were executed.
The plugin does not disable `ThrowExceptionOnUnknownUrlParameters` or modify
shared parameter lists. The extension applies to the GET read route;
write requests and other routes retain their own parameter validation.

`CustomDynamicFilter` still implements `IDynamicFilter`. Instances
are now created within the user request, using data from that
request. They are not stored in the global `DynamicFilters` list.
This is necessary because the number of filter groups and their parameter names
can differ per user; a global list would share that information.

The configuration cache has a fixed lifetime of **five minutes**, measured
from a successful database read. A cache hit does not extend this period.
The key consists of the actual authenticated One Identity session,
the login group, the API project, and the endpoint. Empty results are also
retained for five minutes. A new login/session receives its own cache.

Concurrent requests for the same key share one in-flight database read.
When an entry expires, the next request waits for a new read through
the authenticated user. Read errors and cancellations are not cached as empty
results; expired data is not returned when a read fails.
The cache resides in the API process's memory. An API restart
clears it; different API processes have their own caches.

Within one `IRequest`, the selected snapshot remains fixed, even if
the five minutes elapse during that request. This keeps parameter validation
and filter application consistent. The database query used to populate
the cache includes both the deletion marker and `CCC_EndPoint = <endpoint>`;
the One Identity object layer applies the current user's read permissions.

Ordinary data requests do not read custom configuration and retain the existing
response cache. Only requests with a visible custom filter parameter bypass
that cache. For a datamodel, the configuration cache is checked first:
without visible filter options, the standard response cache remains active; with
visible options, a current, user-specific response is built.
Shared cache settings are not changed during requests.

This configuration cache is separate from the response cache: only the
filter definitions are retained for five minutes, not the filtered results.

Registration remains general: all authenticated CRUD read endpoints
receive an integration hook. No endpoint names are read through a technical session.
Only visible database records for the relevant endpoint
produce custom filters. An endpoint without visible records receives no
additional filter groups or SQL clauses; its existing datamodel and
response cache are preserved. This allows new configurations
without a restart while all database reads continue to use the user session.

## Database and permissions

The database follows the current user session; the plugin has no connection
string or password of its own. In this environment, the database is `OneIM10`.

| Column | Purpose |
| --- | --- |
| `UID_CCC_CustomFilters` | Record identification and context in error messages. |
| `CCC_EndPoint` | Existing relative endpoint within `portal`, for example `itshop/requests`. |
| `CCC_UrlParameter` | Parameter for this filter, for example `custom_filter`. |
| `CCC_Title` | Group name in the datamodel for this user. |
| `CCC_Description` | Description in the filter definition. |
| `CCC_Options` | JSON object with `Operator` (`OR`/`AND`) and an `Options` array. An existing standalone array remains supported with `OR`. |
| `XMarkedForDeletion` | Only records with `0` or `NULL` are read. |

Example of `CCC_Options`:

```json
{
  "Operator": "OR",
  "Options": [
    {
      "ParameterValue": "myRequests",
      "DisplayName": "Requests for me",
      "Clause": "UID_PersonOrdered = %UserID%"
    },
    {
      "ParameterValue": "requestedByMe",
      "DisplayName": "Requested by me",
      "Clause": "UID_PersonInserted = %UserID%"
    }
  ]
}
```

The operator is configured **per filter record** in `CCC_Options`:

- `OR`: a result satisfies at least one selected option.
- `AND`: a result satisfies all selected options.

The frontend shows the operator after the filter title,
for example `Custom Filters (OR)` or `Custom Filters (AND)`. The plugin adds
this when the datamodel is requested, based on the operator in the
visible filter record. After an operator change, the title is updated when
the page/datamodel is refreshed once the configuration cache
has expired or a new user session has started.

No new database column is required. In the object format, `Operator`
and `Options` are mandatory; other operators are rejected. The existing standalone
JSON array continues to work and uses `OR`. Different filter groups
(different URL parameters) produce separate clauses and are
combined by One Identity using `AND`.

`IDynamicFilter.Delimiter` is now `,`. This enables multiple selections
in the standard frontend. With six options, it may still appear as a dropdown,
but multiple options can be checked within it. A request looks like this:

```text
/portal/itshop/requests?custom_filter=myRequests,requestedByMe
```

`configuration/CustomFilterOptions.json` contains the complete example with
six options and `Operator: "OR"`. To change the operator, edit `Operator` in
the record's `CCC_Options` JSON through your One Identity administrative tools,
preserving the `Options` array. Follow the [manual database extension guide](database/readme.md)
to create the table, permissions, and records. The plugin supports both the
standalone JSON array and the object format with an explicit operator.
Subsequent operator changes do not require a restart.

In Designer, configure table, column, and any record-dependent
read permissions for portal users/permission groups. This allows
user A to see a record that user B cannot see. Only administrators
of filter configuration should be able to change the stored SQL clauses.
The plugin does not add its own role or user columns to the table.

The previously described permissions for the API service account are not required
for this version. There is no fallback to another identity. Ordinary database
or configuration errors remain errors; they are logged with NLog and propagated.
After changing One Identity permissions, signing in again may be necessary
to refresh the user session.

`%UserID%` is replaced with the identity from the current request, with
SQL escaping through the One Identity SQL formatter. Without an identity, the
clause becomes `1=0`. Existing authorization on the results remains in effect.

## Adding and changing filters

Add a visible, active record to `CCC_CustomFilters` with an existing
endpoint, an unused parameter name, a title, and valid options. Do not include
a server address or `portal/` prefix in `CCC_EndPoint`. Store the exact relative
endpoint, without surrounding spaces or leading/trailing `/` characters.
The endpoint must be an
existing, authenticated CRUD read endpoint. To display choices in the
standard frontend, it must provide an OOTB datamodel API.

New records, different endpoints, parameter names, titles, or options require
no code change, rebuild, or API restart. Changes, deletions,
and changes in filter record visibility may remain covered by the old
configuration snapshot for up to five minutes. This also applies
if no filters previously existed for the endpoint. The first request
after the cache expires reads again; there is no background refresh.
Then refresh the page/datamodel to see the new choices. Signing in again
with a new session also triggers a new read. The plugin does not create
new CRUD endpoints.

Multiple filters per endpoint are supported. Within the records visible to one
user, parameter names must be unique per endpoint. They must not
collide with OOTB parameters or standard filters. Option values must be unique
within a filter, must not contain commas, and must have a nonempty
SQL clause.

A filter that is not visible in the valid configuration snapshot is not
returned to the frontend.
A manually requested unknown or invisible filter parameter and an
invalid selection produce HTTP 400. Other unknown query parameters on
the extended read endpoints are also rejected: the handler cannot distinguish
a hidden filter from an arbitrary unknown parameter without
reading data beyond the user's permissions. Known OOTB parameters continue
to be processed by OOTB functionality. Multiple options are sent as one comma-separated
parameter value. Specifying the same parameter name multiple times in the URL
is not allowed. One invalid or invisible option invalidates the entire
selection; the plugin does not silently skip rejected options.

The static OpenAPI definition does not contain these user-dependent parameter
names. Available names and choices are listed in the user's datamodel.

## Building and deployment

Requirements: .NET 10 SDK and One Identity Manager 10. DLL references are
loaded from `E:\One Identity\OneIM10` by default.

```powershell
dotnet build .\OneIdentityCustomFiltering.sln -c Release
dotnet build .\OneIdentityCustomFiltering.sln -c Debug
```

To select a different installation:

```powershell
dotnet build .\OneIdentityCustomFiltering.sln -c Release '-p:OneIdentityInstallDir=D:\OneIdentity\10'
```

Output: `bin\Release\net10.0\CCC.CustomFiltering.CompositionApi.Server.Plugin.dll`,
or the corresponding Debug directory. Product DLLs are supplied by the API Server
and are not copied with the plugin.

Deploy the new DLL through the existing deployment process and restart the
relevant API Server once to load this code version. Subsequent
filter configuration changes do not require a restart. Prevent older providers
from remaining loaded alongside this version. There is no Administration Portal
configuration for this plugin.

The implementation is aligned with the One Identity 10 `DataModelRouteProvider`:
it extends the generated JSON response and preserves the standard metadata.
An incompatible datamodel response builder supplied by another plugin
causes an explicit error during route construction.

## Debugging and logging

NLog uses the dedicated logger **`Custom Filtering`**, with the
prefix `CustomFiltering:` in messages. The server determines the targets and
log levels. The plugin does not change the NLog configuration. An existing rule
for `name="*"` still includes this logger. A specific rule could be:

```xml
<logger name="Custom Filtering" minlevel="Info" writeTo="logFile" />
```

Use an existing target name and avoid duplicate output if an
overlapping general rule is also active.

| Level | Purpose |
| --- | --- |
| `Info` | Activating handlers, populating the session cache (including 0 records, 300 seconds), option counts, cancellation, and the final custom filter clause per filter group. |
| `Debug` | Cache hits/shared reads, expired entries, cache misses, extended endpoints, table read permission, records read, operator, and accepted custom parameters. |
| `Trace` | Clause construction, number of selected options, and operator. |
| `Warn` | Rejected unknown or unavailable parameter/option. |
| `Error` | Read, configuration, and clause errors, including the exception. |

The Info entry `CustomFiltering: Final custom filter clause`
shows the exact clause returned as a `WhereClause` for that filter group.
The entry includes the record, endpoint, URL parameter, selected options, and
the `AND` or `OR` operator. The clause has already been assembled, and `%UserID%` has been
replaced with the SQL-escaped user UID. Parentheses are also visible, allowing
the grouping to be checked. For this, `Info` messages from `Custom Filtering` must be written
to the desired log file; enabling `Debug` or `Trace` is not necessary.

One Identity combines these custom filter clauses with the other standard filters
and permission conditions in the full query. The entry therefore shows the final
custom filter clause per group. Complete JSON configurations and connection strings
are not logged. Include `${exception:format=tostring}` in the
NLog layout for error diagnostics.

Set a breakpoint in `CustomFilterEndpoint.AddToDataModelAsync()` and request
`/portal/itshop/requests/datamodel` after signing in. Use
`CustomFilterParameterValidator.ValidateAsync()` for parameter validation and
`CustomFilterEndpoint.GetClausesAsync()` for a request such as
`/portal/itshop/requests?custom_filter=myRequests`. The commented-out
`Debugger.Launch()` in `Build()` can be enabled, but no records
are read there.

## Tests and current validation

```powershell
dotnet run --project .\tests\CustomFiltering.Tests.csproj -c Release
dotnet run --project .\tests\CustomFiltering.Tests.csproj -c Release -- --database
```

The regression tests simulate two users with different visible
records and check their serialized datamodel responses, rejected
hidden filters, new parameter names/titles without reinitialization,
preservation of standard metadata, cancellation, NLog, and SQL escaping. One test
runs the actual OOTB datamodel route provider and checks the integration
of the response extension. Another test reproduces the error using the actual
OOTB parameter validation and then checks that visible custom parameters
pass while hidden parameters and invalid native values fail.
Multiple selection, switching between `OR` and `AND`, grouping of
SQL expressions, and invalid combinations are also tested.
The cache tests run the actual One Identity `CachedSelector` and `ResponseCache`.
They check cache hits for ordinary requests, bypassing the cache
for custom filters, preservation of standard datamodels, and concurrent
cache decisions. The session cache tests use a controllable clock to check exactly
five minutes of validity, empty results, no extension on
cache hits, separate sessions/login groups/projects/endpoints, concurrent
reads, cancellation, recovery from read errors, and NLog. The
repository tests check the endpoint condition and SQL escaping.
In the test, `Build()` must not request a service connection
or register a database callback.

The optional SQL check reads the current records from `localhost / OneIM10`
using Windows authentication. It tests the stored configuration; it does not
prove the effective permissions of an authenticated portal user.
If needed, use `OneIdentityInstallDir` and `CUSTOM_FILTER_TEST_CONNECTION`
as environment variables for the test tool. These are not plugin configuration.

Version 1.0.0 was built and tested locally with .NET 10 and product DLLs
10.0.470.1340. The regression tests check, among other things, query construction,
configuration reuse per session, and cache behavior. The optional
database check was not rerun for this change.
This repository does not deploy to IIS or modify database data or
permissions automatically. After deployment, check with two actual
portal users who have different record read permissions.

The six example options are available in `configuration/CustomFilterOptions.json`.
The `database` folder contains only the [manual setup guide](database/readme.md).
The plugin reads configuration records from the database, not from example files.
