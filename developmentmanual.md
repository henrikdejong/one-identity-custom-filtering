# Custom Filtering — developer manual

This manual describes the source code of version **1.0.0** of `CCC.CustomFiltering.CompositionApi.Server.Plugin`, reviewed on November 28, 2026. It is intended for developers who need to understand, maintain, debug, or extend the plugin.

The plugin adds user-dependent filter groups to existing read endpoints of the One Identity Manager 10 Portal API. The configuration is stored in `CCC_CustomFilters` and is read exclusively through the request's authenticated One Identity session. The current solution combines `IDynamicFilter` with custom integration for dynamic parameter names, datamodel metadata, and caching.

Source references in this document are relative to the repository root. This document describes the code; it does not establish which DLL is currently loaded in IIS.

## Contents

- [1. The central questions](#1-the-central-questions)
- [2. Terminology and project structure](#2-terminology-and-project-structure)
- [3. Architecture and responsibilities](#3-architecture-and-responsibilities)
- [4. Startup and endpoint preparation](#4-startup-and-endpoint-preparation)
- [5. Where and how configuration is read](#5-where-and-how-configuration-is-read)
- [6. The complete datamodel flow](#6-the-complete-datamodel-flow)
- [7. The complete filter request flow](#7-the-complete-filter-request-flow)
- [8. SQL clauses and AND/OR](#8-sql-clauses-and-andor)
- [9. The three cache layers](#9-the-three-cache-layers)
- [10. All production classes and supporting types](#10-all-production-classes-and-supporting-types)
- [11. Database contract and configuration examples](#11-database-contract-and-configuration-examples)
- [12. Adding, changing, and removing filters live](#12-adding-changing-and-removing-filters-live)
- [13. Logging with NLog](#13-logging-with-nlog)
- [14. Debugging and troubleshooting](#14-debugging-and-troubleshooting)
- [15. Tests and verification](#15-tests-and-verification)
- [16. Building and deployment](#16-building-and-deployment)
- [17. Design choices, limitations, and upgrade considerations](#17-design-choices-limitations-and-upgrade-considerations)
- [18. Maintenance change map](#18-maintenance-change-map)

## 1. The central questions

| Question | Answer in the current implementation |
| --- | --- |
| Where does it start? | One Identity calls `CustomFilterProvider.Build(IApiBuilder)` when building the Portal API project. |
| Is configuration read there? | No. `Build()` only registers a general modifier. No authenticated user session is required there. |
| Where are endpoints extended? | `CustomFilterRegistry.Apply()` adds an `IClauseProvider`, parameter validator, and route provider. `CustomFilterRouteProvider.CreateRoutesAsync()` then adapts the concrete GET routes. |
| Where is configuration actually read? | In `CustomFilterRepository.LoadAsync(session, endpoint, ct)`, through `session.Source().GetCollectionAsync(...)`. The call reaches the repository only when the configuration cache needs to be populated. |
| Which session is used? | `request.Session`, passed through the request cache and session cache. The plugin does not open its own database connection. |
| Where is `/datamodel` extended? | The nested `UserDataModelResponseBuilder` first calls the original object factory and then `CustomFilterEndpoint.AddToDataModelAsync()`. |
| Where is a selection applied? | `CustomFilterEndpoint.GetClausesAsync()` selects the filter groups. `CustomDynamicFilter.GetClausesAsync()` builds a `WhereClause` for each group. One Identity includes it in the data query. |
| Do all endpoints receive filters? | All eligible, authenticated CRUD read endpoints receive the general integration. Only visible configuration records for the relevant endpoint produce filter groups. |
| Can new filters be added live? | Yes, for endpoints that already exist and have been prepared. After the five-minute cache expires, the configuration is read again on the next relevant request. |
| Is this exclusively standard `IDynamicFilter`? | No. Instances are used within requests; they are not registered in the shared `crud.Read.DynamicFilters` list. |

Recommended initial reading order: `CustomFilterProvider` → `CustomFilterRegistry` → `CustomFilterRouteProvider` → `CustomFilterEndpoint` → `CustomFilterRequestCache` → `CustomFilterSessionCache` → `CustomFilterRepository` → `CustomDynamicFilter`.

## 2. Terminology and project structure

A **filter group** is one visible record from `CCC_CustomFilters`, with one URL parameter and zero or more options. An **option** is one choice within the `CCC_Options` JSON, with a value, a label, and an SQL condition. Six options in one record therefore form one group with six choices.

An **endpoint** here is the relative API method name, for example `itshop/requests`. The client can call it as `/portal/itshop/requests`, optionally preceded by the API Server's base path. The database contains only `itshop/requests`. The corresponding **datamodel** is metadata at `/portal/itshop/requests/datamodel`: including columns, available filters, and view configuration. It is not a list of the filtered request records.

**OOTB** means One Identity's standard functionality. **Snapshot** means the collection of parsed configuration records reused for a session/endpoint.

```text
One Identity Custom Filtering/
  CCC.CustomFiltering.CompositionApi.Server.Plugin.csproj
  OneIdentityCustomFiltering.sln
  OneIdentity.References.props
  global.json
  README.md
  ONTWIKKELAARSHANDLEIDING.md
  Properties/PluginAssemblyInfo.cs
  src/                         production code, 14 C# files
  tests/                       console program with regression tests
  configuration/
    CustomFilterOptions.json   example configuration, not a runtime source
  database/
    Set-FilterOperator.sql
    Replace-CustomFilterOptions.sql
    backups/                   local backups; excluded from Git
  bin/ and obj/                build output
```

The assembly has the module designation `CCC` in `Properties/PluginAssemblyInfo.cs`. `CustomFilterProvider` implements `IApiProviderFor<PortalApiProject>` and `IApiProvider`, which associates the code with the Portal API project. The production code uses the namespace `CCC.CompositionApi.CustomFiltering`.

The JSON and SQL files are not automatically executed or read by the plugin. The empty directories `Custom Filtering` and `Resources`, if present, are not configuration sources either.

## 3. Architecture and responsibilities

The architecture separates building shared API routes from processing user-dependent data.

```mermaid
flowchart TD
    A[Build API project] --> B[CustomFilterProvider.Build]
    B --> C[CustomFilterRegistry.Apply]
    C --> D[General handlers on eligible read endpoints]
    D --> E[GET endpoint/datamodel]
    D --> F[GET endpoint with custom parameter]
    E --> G[CustomFilterEndpoint]
    F --> G
    G --> H[CustomFilterRequestCache]
    H --> I[CustomFilterSessionCache: five minutes]
    I -->|only when populating or refreshing| J[CustomFilterRepository]
    J --> K[request.Session: CCC_CustomFilters]
    G --> L[CustomDynamicFilter]
    L --> M[Options for datamodel]
    L --> N[WhereClause for data query]
```

One Identity remains responsible for authentication, providing the session, standard validation, the CRUD query, and normal access control. The plugin determines which additional filter groups the user can read, which selected options are valid, and which additional conditions are added to the query.

The global handlers do not contain a list of a user's filter records. User data resides in separate session snapshots and short-lived request objects. This prevents shared route configuration from being modified based on whichever user happened to execute the most recent request.

## 4. Startup and endpoint preparation

### 4.1 The starting point: `CustomFilterProvider.Build()`

Source: [CustomFilterProvider.cs](src/CustomFilterProvider.cs).

`Build()` creates one `CustomFilterRegistry` and uses `builder.Modify(...)` to register a modifier for methods with a CRUD model and for methods whose URL ends in `/datamodel`. Datamodel methods generated by One Identity also pass through this modifier.

No `IConfigService` is used here, no Administration Portal configuration is registered, and no table is read. The commented-out `Debugger.Launch()` is located here, but a breakpoint at that location shows only the construction phase.

### 4.2 The first extension: `CustomFilterRegistry.Apply()`

Source: [CustomFilterRegistry.cs](src/CustomFilterRegistry.cs).

The method skips disabled methods and methods with `AllowUnauthenticated`. For a CRUD model with a read operation, the following then happens:

1. Create or reuse a `CustomFilterEndpoint` for `method.Settings.Url`.
2. Add that handler to `crud.Read.ClauseProviders`. This connects it to the eventual data query.
3. Have `CustomFilterParameterValidator.Install()` decorate the standard parameter validator.
4. Add `CustomFilterRouteProvider(endpoint, false)` for the concrete read route.

For a generated `/datamodel` method, the registry looks up the previously registered parent endpoint handler. It adds `CustomFilterRouteProvider(parent, true)` only if that handler exists. An arbitrary URL ending in `/datamodel` therefore does not automatically receive custom filters.

Repeated application does not add the custom components again. The dictionary in the registry stores endpoint handlers, not database configuration.

### 4.3 The concrete routes: `CustomFilterRouteProvider.CreateRoutesAsync()`

Source: [CustomFilterRouteProvider.cs](src/CustomFilterRouteProvider.cs).

For the ordinary read method, the handler captures the existing route parameter names. The route provider then decorates only the GET verb of its own base route with `CustomFilterCacheVerb`.

For the datamodel, it also adds `CustomFilterDataModelValidator` and replaces the `JsonResponseBuilder` with `UserDataModelResponseBuilder`. This wrapper preserves the original formatter and content type matcher and extends the produced `DataModel` before JSON serialization.

The plugin does not create new CRUD endpoints or rewrite a raw HTTP response body. Custom parameter names are not added to the shared route parameter list. The custom validator accepts them later based on the configuration visible to the request.

### 4.4 What does the general integration mean?

An eligible endpoint without a configuration record also receives the handlers. This is intentional: all database reads must use an authenticated user, while API routes are built earlier. The plugin therefore cannot use the database during `Build()` to restrict registration to a list of endpoint names.

The general integration makes it possible to add a record for an existing endpoint later without rebuilding the route configuration. A visible filter group appears only when the user can read a matching record with options.

## 5. Where and how configuration is read

### 5.1 The call chain

```text
CustomFilterEndpoint.LoadVisibleAsync(request, ct)
  → CustomFilterRequestCache.LoadAsync(request, endpoint, loader, ct)
    → CustomFilterSessionCache.Shared.LoadAsync(request, endpoint, loader, ct)
      → loader(request.Session, ct)                 only if needed
        → CustomFilterRepository.LoadAsync(session, endpoint, ct)
          → session.Permissions().GetPermissionsAsync(...)
          → session.Source().GetCollectionAsync(...)
          → CustomFilterRepository.FromValues(...)
```

The default loader is set up in the constructor of `CustomFilterEndpoint`. It uses the CRUD model's method name to select the endpoint. This prevents a client from choosing a different configuration endpoint through an additional parameter.

### 5.2 The actual database read

Source: [CustomFilterRepository.cs](src/CustomFilterRepository.cs).

The repository first checks `permissions.CanSee` for `CCC_CustomFilters`. Without table read permission, it returns an empty list and does not fetch the configuration table as a collection. If the table is readable, it builds a One Identity `Query` with these logical conditions:

```sql
(XMarkedForDeletion = 0 OR XMarkedForDeletion IS NULL)
AND CCC_EndPoint = <the method name of this endpoint>
```

This illustrates the selection; it is not an SQL script executed verbatim. The endpoint value is incorporated through `session.SqlFormatter().Comparison(...)`, and the conditions are combined using `AndRelation(...)`.

The selected columns are `UID_CCC_CustomFilters`, `CCC_EndPoint`, `CCC_UrlParameter`, `CCC_Title`, `CCC_Description`, and `CCC_Options`. Records are ordered by UID and loaded with `EntityCollectionLoadType.BulkReadOnly` through the One Identity object layer. The supplied session's read permissions therefore remain applicable.

A further check on the normalized endpoint name follows before the JSON is parsed. The in-memory comparison is `StringComparison.Ordinal`. Therefore, use the exact spelling of the relative endpoint, without spaces, a prefix, or leading/trailing slashes. Trimming afterwards does not make an incorrectly stored endpoint discoverable by the earlier database condition.

There is also an overload without an endpoint argument. The normal endpoint flow uses the overload with an endpoint; the existence of the other overload does not mean that every request reads the entire table.

### 5.3 Parsing and validation are separate steps

`FromValues()` converts the database columns into `CustomFilter` and parses the JSON format and operator. `LoadVisibleAsync()` then checks, among other things, for conflicting parameter names. `CustomDynamicFilter.ValidateOptions()` checks the contents of the options.

This distinction matters for errors: a JSON parsing error occurs while populating the session cache and is not stored as a successful snapshot. A parsed record with, for example, a duplicate option value may already be in that snapshot; subsequent validation will then continue to fail until a refresh or a new session.

## 6. The complete datamodel flow

Example request: `GET /portal/itshop/requests/datamodel`.

```mermaid
sequenceDiagram
    participant C as Client
    participant O as One Identity
    participant V as CustomFilterDataModelValidator
    participant E as CustomFilterEndpoint
    participant K as Request and session cache
    participant R as Repository through request.Session
    participant W as UserDataModelResponseBuilder
    C->>O: GET endpoint/datamodel
    O->>V: ValidateAsync
    V->>E: GetVisibleParameterNamesAsync
    E->>K: LoadAsync
    opt Cache needs to be populated
        K->>R: Read visible records for endpoint
        R-->>K: Parsed filter records
    end
    K-->>E: Snapshot
    E-->>V: Names of groups with options
    V-->>O: If options are visible, mark cache bypass
    alt No visible options and an OOTB response cache hit
        O-->>C: Existing standard datamodel
    else Datamodel needs to be built
        O->>W: Create response object
        W->>O: Original ObjectFactory
        O-->>W: OOTB DataModel
        W->>E: AddToDataModelAsync
        E->>K: Reuse the same request snapshot
        E-->>W: DataModel with visible custom groups
        W-->>C: Serialized metadata
    end
```

The datamodel validator runs before a cached response is selected. It uses the same caches to read which groups have options. If options are visible, it marks the request to bypass the standard response cache. Without visible options, the normal cache remains available.

When the object factory is executed, One Identity first builds the standard datamodel. `AddToDataModelAsync()` then does the following:

1. Retrieve the same configuration snapshot for this request.
2. Also check for conflicts with filter groups already present in the original datamodel.
3. Use `ForThisRequest()` to create a `CustomDynamicFilter` for each visible record.
4. Retrieve the options through `GetOptionsAsync(request, ct)`.
5. Skip groups without options.
6. Add a `DataModelFilter` with `Name`, `Description`, `Delimiter`, and `Options`.

The mapping is:

| Datamodel field | Content |
| --- | --- |
| `Name` | `CCC_UrlParameter`. |
| `Description` | `CCC_Title` followed by ` (OR)` or ` (AND)`. This is the visible group name. |
| `Delimiter` | `,`, allowing the standard frontend to pass multiple selections. |
| `Options[].Value` | `ParameterValue` from the JSON. |
| `Options[].Display` | `DisplayName` from the JSON. |

`CCC_Description` is read and passed to the filter object, but in this datamodel extension, the visible `Description` field is populated with the title plus operator. The JSON does not contain SQL clauses or a user UID from the configuration.

When filters are added, a new `DataModel` is created. The original `Properties`, `GroupInfo`, `Configurations`, `DefaultConfigId`, `AllowExport`, and standard filters are carried over. The original object is not mutated. If nothing is added, the original object is returned. Custom groups are appended after the existing filters.

## 7. The complete filter request flow

Example request: `GET /portal/itshop/requests?custom_filter=myRequests,requestedByMe`.

### 7.1 Parameter validation first

Source: [CustomFilterParameterValidator.cs](src/CustomFilterParameterValidator.cs).

The wrapper always calls the original validator first. For GET on the relevant base route, it then compares the raw query parameter names with the statically known route parameters.

If there are no unknown names, it immediately returns the original result. No custom configuration is loaded in that case. Otherwise, it retrieves the names of visible groups with at least one option.

It replaces only the unknown parameter error, `ApiServer0030`, with a new assessment: visible custom names are allowed; genuinely unknown or invisible names remain errors. Other errors, such as an invalid native parameter value, are preserved. `ThrowExceptionOnUnknownUrlParameters` is not disabled.

As soon as a visible custom parameter is present, the response cache is bypassed for this request. This also happens for an empty value. Parameter validation takes place before One Identity selects a potentially cached response.

### 7.2 Then determine the selected filter groups

Through `crud.Read.ClauseProviders`, One Identity calls `CustomFilterEndpoint.GetClausesAsync()` when collecting the query conditions. This method distinguishes known OOTB parameters from additional parameters. Without additional parameters, it immediately returns an empty clause list.

For each additional parameter:

1. Find the record in the visible configuration snapshot for this endpoint.
2. Reject an unknown parameter or a parameter with multiple separate values, such as `?custom_filter=a&custom_filter=b`.
3. Skip an empty value; it produces no clause.
4. Create a `CustomDynamicFilter` for the record and call `GetClausesAsync(request, value, ct)`.
5. Collect the returned clauses for One Identity.

The validator accepts only groups with options. A group with an empty option list therefore does not appear in the datamodel and does not provide an allowed custom parameter in the normal GET flow either.

### 7.3 Validate options and restrict the query

`CustomDynamicFilter.GetClausesAsync()` splits the value on commas, looks up each selection in the visible options, and rejects the entire selection if one value is missing. Duplicate selections are removed. It then builds the SQL condition, logs it, and returns one `WhereClause` for the group.

```text
GET with custom parameter
  → OOTB authentication and request construction
  → CustomFilterParameterValidator.ValidateAsync
    → visible names from request/session cache
    → allow visible custom parameter and bypass response cache
  → OOTB collects query conditions
    → CustomFilterEndpoint.GetClausesAsync
      → ForThisRequest
        → CustomDynamicFilter.GetClausesAsync
          → option validation
          → BuildClause(request.Session, stored condition)
          → AND/OR combination
          → NLog
          → WhereClause
  → OOTB query with standard conditions and custom clauses
  → data response
```

A preceding `/datamodel` request is not required: a direct GET with a custom parameter can also populate the configuration cache. The datamodel helps the client discover the available choices; the server validates the selection independently.

## 8. SQL clauses and AND/OR

Source: [CustomDynamicFilter.cs](src/CustomDynamicFilter.cs).

### 8.1 Substituting the user identity

`BuildClause()` reads `session.User().Uid`. In this environment, this is the user identity substituted into conditions on fields such as `UID_PersonOrdered`. It is not an SQL login name or HTTP session ID.

The value is converted into an SQL literal using `session.SqlFormatter().FormatValue(uid, ValType.String)` and then replaces the exact `%UserID%` text in the stored condition. The formatter handles quoting and escaping. Therefore, write `UID_PersonOrdered = %UserID%`, without adding quotes around the placeholder yourself.

Without a user UID, the method returns `1=0`, even if the original condition contains no placeholder. No records are matched in that case.

The client sends only option identifiers; it does not send SQL. The stored `Clause` itself is an SQL fragment, however, and the plugin does not validate its contents as safe SQL. Administrative permissions for this configuration therefore matter. Existing authorization on the data query also remains active.

### 8.2 Combining options within a group

Suppose two selected options produce these conditions after substitution:

```sql
UID_PersonOrdered = N'example-user'
UID_PersonInserted = N'example-user'
```

With `Operator: "OR"`, the group returns:

```sql
((UID_PersonOrdered = N'example-user') OR (UID_PersonInserted = N'example-user'))
```

With `Operator: "AND"`:

```sql
((UID_PersonOrdered = N'example-user') AND (UID_PersonInserted = N'example-user'))
```

When multiple options are selected, each individual condition is enclosed in parentheses, as is the combination as a whole. This keeps existing `OR` expressions within an option correctly grouped. With one unique selection, only that condition is returned.

The operator from the database determines the combination; `Delimiter = ","` only determines how multiple selections are passed in the URL.

### 8.3 Combining groups

Different parameters produce separate `WhereClause` objects. One Identity combines these as restrictions with the other query conditions. Conceptually:

```text
standard conditions
AND authorization conditions
AND (selection A OR selection B)      ← group 1 with Operator OR
AND (selection C AND selection D)     ← group 2 with Operator AND
```

The plugin does not offer a database setting to combine different filter groups with each other using `OR`. The Info log shows the custom clause per group, not the complete SQL query assembled by One Identity.

## 9. The three cache layers

These layers serve different purposes. The five minutes apply to the configuration, not to the results of the filtered data query.

| Layer | Key/scope | What is stored? | Validity |
| --- | --- | --- | --- |
| Request cache | Actual `IRequest` object plus endpoint | One shared task/snapshot for the configuration in this request | As long as this request remains reachable |
| Session cache | Actual `ISession` object plus login group, API project, and endpoint | Parsed `CustomFilter` records, including empty results | Five minutes after a successful load |
| OOTB response cache | Determined by One Identity and the endpoint | The standard HTTP response | Existing product settings; selectively bypassed by the plugin |

### 9.1 Request cache: one consistent snapshot

`CustomFilterRequestCache` uses a `ConditionalWeakTable<IRequest, ...>` with a `Lazy<Task<IReadOnlyList<CustomFilter>>>` per endpoint. The validator, datamodel, and clause construction can all request configuration without multiple independent loads within the same request.

The first use selects the snapshot. Even if the five minutes elapse during the request, later steps continue to use that same snapshot. This prevents a parameter from first being allowed based on configuration A and then being executed based on configuration B.

The first loader for the same request/endpoint is used. The loader supplied by `ForThisRequest()` also refers to the data already selected. Errors in the selected request task remain errors for that request; a subsequent request can try again.

### 9.2 Session cache: five minutes, including empty results

`CustomFilterSessionCache.Shared` uses a weak reference to the actual `ISession` object. Within that session, the key is:

```text
SessionGroup.Id + MethodSet.AppId + Endpoint
```

Missing group or project information is represented by an empty string. The session object itself is always required. Caching is not based solely on the person UID: two logins by the same person with different session objects do not share a configuration entry.

Its properties are:

- **Fixed duration:** five minutes from the moment loading completes successfully. Cache hits do not extend the duration.
- **Zero records as well:** an empty list, including the result when table read permission is absent, is also retained for five minutes.
- **Refresh on demand:** there is no background task. The next relevant request detects the expired entry and reloads it.
- **Concurrency:** `ConcurrentDictionary` and `Lazy<Task<Snapshot>>` share an in-flight load for the same key.
- **Process-local:** each API worker has its own cache. There is no shared cache between servers or processes.
- **No errors as empty results:** an error or cancellation during loading does not produce a successful empty entry. Expired data is not returned as a fallback either.

`TimeProvider.GetTimestamp()` and `GetElapsedTime()` determine the age. This allows the tests to use their own clock without waiting five real minutes.

The cache uses weak session keys so that it does not itself keep a closed, otherwise unused session alive. Within a still-reachable session, expired endpoint entries are replaced only on the next use; there is no timer that immediately removes every entry from memory after five minutes.

### 9.3 Cancellation during shared loading

The first load uses the cancellation token of the request that starts it. Other requests wait using their own token:

- If only a waiting request is cancelled, the in-flight load remains available to the other requests.
- If the request that owns the shared load is cancelled, a still-active waiting request can remove that cancelled entry and load again using its own token.
- A request that has already been cancelled does not start a new load.

The cached list is exposed as a read-only array. This is not a deep copy of all objects. Therefore, treat `CustomFilter`, its options, and their collections as immutable data everywhere.

### 9.4 Response cache: preserving existing behavior

`CustomFilterCacheVerb` is a wrapper around the original `IRouteVerb`. The getter of `ResponseCacheKeyGenerator` returns `null` when a bypass flag has been set for this request. Otherwise, it returns the original generator. The other verb properties are passed through.

The flag is stored in `request.Context.Items`, using a private key from the endpoint handler. The getter reads it through the public `RequestScopeContext.Current`. No global cache flag is changed during the request.

| Request | Configuration needed? | OOTB response cache |
| --- | --- | --- |
| Ordinary GET with only known native parameters | No | Available unchanged |
| GET with a visible custom parameter | Yes, through request/session cache | Bypassed for this request |
| GET with an unknown or hidden parameter | Yes, to determine visible names | Request is rejected |
| `/datamodel` without visible groups with options | Yes, through request/session cache | Available unchanged |
| `/datamodel` with visible groups with options | Yes, through request/session cache | Bypassed; metadata is built |

The response cache remaining available does not mean that One Identity has enabled response caching for every endpoint. The plugin preserves the original settings.

An important detail: the datamodel validator checks configuration before a response cache hit. This allows a new filter to be discovered after an empty configuration entry expires, even if an ordinary datamodel response is still present in the OOTB cache.

### 9.5 Expected load

An ordinary GET without additional parameters does not add a read of `CCC_CustomFilters`. A `/datamodel` request does check the configuration cache. With a valid entry, these are memory operations; with a missing or expired entry, a permission check follows and, if read access is granted, one endpoint-specific collection query.

During normal successful use, that configuration is reloaded at most once every five minutes per session/group/project/endpoint. New sessions, errors, cancellations, restarts, and multiple API processes can cause additional loads. This is not a guarantee about the number of internal SQL statements executed by the One Identity object layer.

The cost of the eventual filter query also depends on the stored SQL conditions, tables, and indexes. This code description provides no millisecond guarantee or production benchmark.

## 10. All production classes and supporting types

### 10.1 `CustomFilterProvider`

File: [src/CustomFilterProvider.cs](src/CustomFilterProvider.cs).

- **Contract:** `IApiProviderFor<PortalApiProject>`, `IApiProvider`.
- **Responsibility:** entry point during API construction.
- **Main method:** `Build(IApiBuilder builder)` creates the registry and registers the modifier.
- **State:** only a static NLog logger; no user configuration.

### 10.2 `CustomFilterRegistry`

File: [src/CustomFilterRegistry.cs](src/CustomFilterRegistry.cs).

- **Responsibility:** connect eligible methods to the custom handlers; associate the parent CRUD method with the generated datamodel.
- **Main method:** `Apply(IMethod method)`.
- **State:** `_endpoints`, a dictionary from exact method name to `CustomFilterEndpoint`, populated during registration.
- **Boundaries:** skips `Disabled` and `AllowUnauthenticated`; does not read the database; does not populate `Read.DynamicFilters`.

### 10.3 `CustomFilterEndpoint`

File: [src/CustomFilterEndpoint.cs](src/CustomFilterEndpoint.cs).

- **Contract:** `IClauseProvider`.
- **Responsibility:** central coordination for one endpoint, both for metadata and for applying filters.
- **State:** CRUD model, configuration loader, route parameter names collected during registration, and a private request context key for cache bypass. No current user snapshot is stored in an instance field.

| Method/property | Role |
| --- | --- |
| `Endpoint` | Reads the relative method name from the CRUD model. |
| Constructor with CRUD model | Creates a loader that calls the repository for the specific endpoint. |
| Internal constructor with loader | Enables isolation and controlled data in tests. |
| `SetRouteParameters()` | Captures the known names from the constructed routes. |
| `NativeParameters()` | Combines route parameters, method parameters, and OOTB filter names into the set of native names. |
| `LoadVisibleAsync()` | Retrieves the snapshot; selects the endpoint; validates names, conflicts, and options. |
| `GetVisibleParameterNamesAsync()` | Returns only names of groups with options. |
| `BypassResponseCache()` | Sets the flag in this request's context. |
| `IsResponseCacheBypassed()` | Reads the flag from the current request context. |
| `AddToDataModelAsync()` | Adds visible groups to a new datamodel. |
| `GetClausesAsync()` | Processes additional query parameters and collects their `WhereClause` objects. |
| `ForThisRequest()` | Creates registration data and a `CustomDynamicFilter` for a record from the snapshot. |
| `Invalid()` | Creates a configuration error with the UID of the affected record. |

### 10.4 `CustomFilterRouteProvider` and `UserDataModelResponseBuilder`

File: [src/CustomFilterRouteProvider.cs](src/CustomFilterRouteProvider.cs).

`CustomFilterRouteProvider` implements `IRouteProvider`. `CreateRoutesAsync()` connects to the concrete GET verbs, captures existing parameter names, and installs the datamodel validator and response wrapper where needed. `_isDataModel` determines which variant is executed.

The private nested class `UserDataModelResponseBuilder` inherits from `JsonResponseBuilder`. Its object factory first awaits `original.ObjectFactory(request, ct)`, checks that the result is a `DataModel`, and then calls `endpoint.AddToDataModelAsync(...)`. The wrapper preserves the formatter and content type matcher.

A non-JSON datamodel builder causes an error during route construction. A builder that later returns something other than a `DataModel` causes an execution-time error. These are deliberate checkpoints for incompatible changes introduced by a product upgrade or another plugin.

### 10.5 `CustomFilterParameterValidator`

File: [src/CustomFilterParameterValidator.cs](src/CustomFilterParameterValidator.cs).

- **Contract:** `IRequestValidator`; name `CustomFiltering.ParameterValidator`.
- **`Install()`:** finds the OOTB validator with the full type name `QBM.CompositionApi.ApiManager.ParameterValidator` in the assembly containing `IRequestValidator` and replaces only that validator with a wrapper. Other validators and their order are preserved.
- **`ValidateAsync()`:** preserves the standard checks, allows visible additional names, and marks the response cache bypass.
- **State:** references to the original validator and endpoint handler.

Recognition by type name and assembly is an explicit upgrade-dependent integration point. The code does not use reflection to invoke private members for this. If the product changes the standard validator, check whether the wrapper is still actually installed.

### 10.6 `CustomFilterDataModelValidator`

File: [src/CustomFilterDataModelValidator.cs](src/CustomFilterDataModelValidator.cs).

This `IRequestValidator`, named `CustomFiltering.DataModelCache`, determines whether visible custom groups with options exist before the response cache decision. `ValidateAsync()` then sets the bypass flag. The method returns no validation errors of its own; errors while reading or validating the configuration are propagated.

### 10.7 `CustomFilterCacheVerb`

File: [src/CustomFilterCacheVerb.cs](src/CustomFilterCacheVerb.cs).

This `IRouteVerb` wrapper changes only the selection of `ResponseCacheKeyGenerator` based on the current request context. Properties such as compression, security identifiers, result types, response builder, and client properties remain delegated to the original. The cache generator's setter is also passed through; the request-dependent logic is in the getter.

### 10.8 `CustomFilterRequestCache`

File: [src/CustomFilterRequestCache.cs](src/CustomFilterRequestCache.cs).

A static helper with `LoadAsync()`. It associates one configuration task per endpoint with an `IRequest` through weak keys and lets the session cache perform the loading or reuse. This layer ensures consistency within the request; it does not determine the five-minute duration.

### 10.9 `CustomFilterSessionCache` and its nested types

File: [src/CustomFilterSessionCache.cs](src/CustomFilterSessionCache.cs).

`CustomFilterSessionCache` manages the process-local configuration cache through `LoadAsync()`. `Shared` is the production instance, `Lifetime` is five minutes, and the constructor receives a `TimeProvider` for controllable time behavior.

| Nested type | Contents and purpose |
| --- | --- |
| `CacheKey` | `readonly record struct` with group, project, and endpoint; used within one `ISession`. |
| `Snapshot` | Record with the read-only filter list and `LoadedAt`, the monotonic timestamp after successful loading. |
| `Entry` | Contains `Lazy<Task<Snapshot>> Pending` and `OwnerCancellation`, for shared loading and recognizing a cancelled owner. |

Removal uses a key/value pair so that a request does not accidentally remove an entry that another request has already replaced.

### 10.10 `CustomFilterRepository`

File: [src/CustomFilterRepository.cs](src/CustomFilterRepository.cs).

A static repository for the table name constant, permission checks, query construction, row retrieval, and conversion to models. `LoadAsync()` performs the object-layer read. `FromValues()` parses `CCC_Options`, determines the operator, and maps the other fields. The repository owns no connection or user identity; the caller supplies the session.

### 10.11 `CustomDynamicFilter`

File: [src/CustomDynamicFilter.cs](src/CustomDynamicFilter.cs).

This is the implementation of `IDynamicFilter`, created for the metadata of one filter group. The regular constructor uses the endpoint-specific repository; the internal constructor accepts a loader for an already loaded snapshot or for tests.

| Member | Role |
| --- | --- |
| `UrlParameterName` | Name from `CustomFilterRegistration`. |
| `Description` | Description from the registration. |
| `Title` | Title built through `MultiLanguageStringData.FromWebTranslations()` for the interface contract. The custom datamodel wrapper directly uses the title from the record plus the operator. |
| `Delimiter` | Always `,`. |
| `GetOptionsAsync()` | Finds the visible configuration and projects options into `DynamicFilterOption`. |
| `GetClausesAsync()` | Validates the selection, combines conditions, and returns one `WhereClause`. |
| `LoadConfigurationAsync()` | Reuses the request cache; looks up the endpoint and parameter; rejects multiple matching visible records. |
| `ValidateOptions()` | Checks the operator, nonempty values/clauses, unique option values, and the absence of commas in values. |
| `BuildClause()` | Replaces `%UserID%` with the SQL-escaped UID from the session. |

The class does not define additional authorization rules of its own for individual options. Available options are determined by the visible configuration record and the valid snapshot.

### 10.12 `CustomFilterRegistration`

File: [src/CustomFilterRegistration.cs](src/CustomFilterRegistration.cs).

A public sealed record with `MethodName`, `UrlParameter`, `Title`, `Description`, and init-only `RecordUid`. This is metadata for a `CustomDynamicFilter` within the current request flow. The name does not mean that the record is registered in the global API configuration at startup.

### 10.13 `CustomFilter` and `CustomFilterOperator`

File: [src/CustomFilter.cs](src/CustomFilter.cs).

`CustomFilter` is the parsed configuration model with `RecordUid`, `MethodName`, `UrlParameter`, `Description`, `Title`, `Operator`, and `Options`. The properties are init-only. The default operator is `CustomFilterOperator.Or`; `Options` is empty by default.

The enum `CustomFilterOperator` contains exactly `Or` and `And`. The parser translates the JSON strings into these values. It does not accept an arbitrary SQL operator.

### 10.14 `CustomFilterOption`

File: [src/CustomFilterOption.cs](src/CustomFilterOption.cs).

One option with init-only `ParameterValue`, `DisplayName`, and `Clause`. `ParameterValue` is the client value, `DisplayName` is the label, and `Clause` remains on the server. The class contains no execution logic of its own.

## 11. Database contract and configuration examples

### 11.1 Columns

The runtime database follows the user session. In this environment it is `OneIM10`; the production repository contains no hardcoded connection string or database name.

| Column | Model field | Meaning |
| --- | --- | --- |
| `UID_CCC_CustomFilters` | `RecordUid` | Identification for logging and troubleshooting. |
| `CCC_EndPoint` | `MethodName` | Exact relative method name, for example `itshop/requests`. |
| `CCC_UrlParameter` | `UrlParameter` | Custom query parameter for this group. |
| `CCC_Title` | `Title` | Title for the frontend; the operator is appended. |
| `CCC_Description` | `Description` | Internal filter description; not the visible title in this wrapper. |
| `CCC_Options` | `Operator` and `Options` | JSON with combination operator and choices. |
| `XMarkedForDeletion` | None | Query selection: only `0` or `NULL` is retrieved. |

Example record: endpoint `itshop/requests`, parameter `custom_filter`, title `My requests`, with this `CCC_Options`:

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

The two example columns must exist in the query context of the selected endpoint. The more extensive example file for `itshop/requests` uses subqueries on `PersonWantsOrg`.

An abbreviated datamodel result for this record is:

```json
{
  "Filters": [
    {
      "Name": "custom_filter",
      "Description": "My requests (OR)",
      "Delimiter": ",",
      "Options": [
        { "Value": "myRequests", "Display": "Requests for me" },
        { "Value": "requestedByMe", "Display": "Requested by me" }
      ]
    }
  ]
}
```

Other datamodel fields and standard filters have been omitted from this example. No SQL is sent.

### 11.2 Legacy JSON format

A standalone array of option objects remains supported. The parser uses `OR` for this format:

```json
[
  {
    "ParameterValue": "myRequests",
    "DisplayName": "Requests for me",
    "Clause": "UID_PersonOrdered = %UserID%"
  }
]
```

In the object format, `Operator` and `Options` are required. The operator value is trimmed and converted case-insensitively to `OR` or `AND`. The current parser does require exact JSON property names: use `Operator`, `Options`, `ParameterValue`, `DisplayName`, and `Clause` as shown in the examples.

An empty option list is allowed and hides the group. Invalid JSON, a different operator, `null` as the option array, or a `null` option do not constitute a valid empty configuration.

### 11.3 Uniqueness and comparison

| Item | Current rule |
| --- | --- |
| Endpoint comparison in the plugin | Exact, case-sensitive (`Ordinal`). SQL selection also follows the database collation. |
| Custom parameter names | Case-insensitive. Unique per endpoint across all records visible to the same user. |
| Collision with native parameters | Not allowed, even if only the casing differs. |
| Invalid characters in a parameter name | Empty/whitespace values and names containing whitespace, `&`, `=`, `?`, or `#` are rejected. This is the current check, not a general URL parser. |
| Option values | Case-sensitive, unique within the group, nonempty, and without commas. |
| Values in the request | Split on commas and not trimmed. `a, b` therefore contains the selection ` b`. |
| Repeated selection | `a,a` becomes one condition. |
| Empty element | `a,` or `a,,b` is invalid. |
| Repeated parameter name | `?custom_filter=a&custom_filter=b` is rejected. |
| Empty parameter value | For a visible group with options: no custom clause; parameter validation still applies. |

### 11.4 Visibility per user

Visibility is determined by One Identity permissions on the table and records, not by a custom `UserId` or role field in this plugin. A user receives the options from their visible records. The code does not interpret a separate access rule for each JSON option.

Different users can see different records with the same endpoint/parameter combination. This works as long as one user does not see more than one of those records simultaneously. Two visible records with the same parameter for the same endpoint are a configuration error.

Read permissions on the required columns must also be sufficient. Ordinary object-layer errors are propagated; only the explicitly established absence of table read permission is treated as empty configuration.

### 11.5 Included administration files

| File | Purpose and behavior |
| --- | --- |
| [CustomFilterOptions.json](configuration/CustomFilterOptions.json) | Example with six options: `myRequests`, `requestedByMe`, `myProducts`, `myTeamsProducts`, `myPendingRequests`, `myExpiringProducts`. Contains `Operator: "OR"`. Changing this file does not change runtime behavior. |
| [Set-FilterOperator.sql](database/Set-FilterOperator.sql) | Changes the operator and preserves the options. Requires an explicit `@ExpectedDatabase` and `@Uid` for your environment. Preview by default with `@Apply = 0`; `@Apply = 1` writes. Check the target UID. |
| [Replace-CustomFilterOptions.sql](database/Replace-CustomFilterOptions.sql) | Historical replacement script for six options in array format. Checks the database, target record, and original hash, and tests conditions using example identities. Defaults to preview (`@Apply = 0`); writing also requires the reviewed `@OriginalHash`. Not a generic migration script. |
| `database/backups/CCC_CustomFilters.before-options-replacement.json` | Example location for local backups, excluded from this repository and not a runtime source. |

None of these scripts are executed automatically by building, starting, or running ordinary regression tests.

## 12. Adding, changing, and removing filters live

For a new filter, the relevant API endpoint must already exist and be eligible for the general integration. The plugin does not create a new API route based on a record. For visibility in the standard frontend, the endpoint must also provide a datamodel.

The usual administration flow is:

1. Determine the exact relative endpoint name and an unused parameter name.
2. Create or update the active record in `CCC_CustomFilters`, with valid JSON and appropriate read permissions.
3. Let the configuration cache expire or sign in with a genuinely new user session.
4. Request the datamodel again or refresh the page.
5. Check the visible options, make a selection, and inspect the logged clause.

A change to the title, parameter name, options, or operator requires no code change, rebuild, or API restart. Adding a filter to another endpoint that is already prepared does not require these either. A new code version does require deployment and reloading the plugin.

Example timeline:

| Time | Event | Effect |
| --- | --- | --- |
| 10:00:00 | User A requests a datamodel; loading completes and returns no filters. | The empty snapshot is valid until 10:05:00. |
| 10:01:00 | An administrator adds a filter visible to A. | The existing snapshot does not change. |
| 10:02:00 | A refreshes the page using the same session. | Still no filter, because the empty snapshot remains valid. |
| 10:05:00 or later | A makes the next relevant request. | The plugin reads again and can display the new filter. |

There is no push to pages that are already open and no automatic administration endpoint to clear the cache. Each session and each API worker has its own timeline. Revoking record visibility, removing options, and changing `OR` to `AND` are likewise processed only after the snapshot is refreshed. In addition, One Identity itself may associate permission data with a session; signing in again may be necessary after permission changes.

If the frontend has retained an old selection while the new snapshot no longer contains that option, the selection is rejected. After refreshing the datamodel, the user can select again.

## 13. Logging with NLog

All custom loggers use exactly:

```csharp
LogManager.GetLogger("Custom Filtering")
```

The text messages begin with `CustomFiltering:`. The logger name contains a space; the text prefix does not. The API Server determines targets, levels, file names, and layouts. The plugin does not install its own NLog configuration.

A rule for an existing target could, for example, be:

```xml
<logger name="Custom Filtering" minlevel="Info" writeTo="logFile" />
```

`logFile` must exist in the server configuration. Coordinate this with any general rules such as `name="*"` to avoid duplicate output. Use `${logger}` in the layout to show the custom logger and `${exception:format=tostring}` for error details.

| Level | What does it include? |
| --- | --- |
| `Info` | Handler activation, successful cache population with record count and 300 seconds, number of loaded options, and the final custom clause. Several higher-level loading/clause routines also log cancellation here. |
| `Debug` | Endpoint registration, table read permission, collection query, cache misses, hits/shared loads, expired entries, visible groups, and allowed parameters. The session cache logs cancellation here. |
| `Trace` | Number of selected options and the operator during clause construction. |
| `Warn` | Rejected unknown/hidden parameters or unavailable options. |
| `Error` | Errors during loading, configuration validation, and clause construction, with the exception. |

### 13.1 Checking the final clause

Search for `Final custom filter clause`. The message contains the record UID, endpoint, parameter, `AND`/`OR`, selected values, and the combined condition. For example, using a fictitious UID:

```text
CustomFiltering: Final custom filter clause for record example-record,
endpoint itshop/requests, parameter custom_filter, operator OR,
selected options myRequests,requestedByMe:
((UID_PersonOrdered = N'example-user') OR (UID_PersonInserted = N'example-user'))
```

The layout and line breaks depend on the server; this example is wrapped for readability. The actual condition already contains the substituted identity. This is useful diagnostic information, but it also means the logs may contain a user UID and SQL structure.

### 13.2 A loading message is not always a database query

`CustomDynamicFilter.LoadConfigurationAsync()` may report that options were loaded when they came from the cache. The stopwatch in that method measures lookup and validation, not exclusively database I/O.

To identify an actual refresh, use the combination of `Session cache miss`, `Reading active records`, and `Cached ... filter records`. Without table read permission, the cache is populated with zero records, but no collection query is made. `Session cache hit or shared load` means an existing result or an already running load was used.

## 14. Debugging and troubleshooting

### 14.1 Breakpoints by question

| What do you want to check? | Breakpoint |
| --- | --- |
| Is the plugin loaded and the modifier registered? | `CustomFilterProvider.Build()` |
| Does a specific endpoint receive the handlers? | `CustomFilterRegistry.Apply()`; inspect `method.Settings.Url`. |
| Is the generated datamodel route decorated? | `CustomFilterRouteProvider.CreateRoutesAsync()` with `_isDataModel == true`. |
| Why is the response cache used or bypassed? | `CustomFilterDataModelValidator.ValidateAsync()` or `CustomFilterParameterValidator.ValidateAsync()`, then `CustomFilterCacheVerb.ResponseCacheKeyGenerator`. |
| Where does reading begin for a user request? | `CustomFilterEndpoint.LoadVisibleAsync()` |
| Why is no database query executed? | `CustomFilterSessionCache.LoadAsync()`; inspect the existing entry and its age. |
| Which query and session are used? | `CustomFilterRepository.LoadAsync()`; inspect `session`, `endpoint`, permissions, and `query`. |
| Is JSON converted correctly? | `CustomFilterRepository.FromValues()` |
| Where does the frontend group appear? | `CustomFilterEndpoint.AddToDataModelAsync()` |
| Which selection arrives? | `CustomFilterEndpoint.GetClausesAsync()` |
| How is AND/OR constructed? | `CustomDynamicFilter.GetClausesAsync()` |
| Which identity is substituted? | `CustomDynamicFilter.BuildClause()` |

`Debugger.Launch()` in `Build()` therefore does not show a database read: no such read occurs there. To retrieve configuration, an authenticated request must cause a cache miss.

### 14.2 Common symptoms

| Symptom | Check and explanation |
| --- | --- |
| `The request contains undefined parameters (custom_filter)` | Check the loaded DLL, installation of the wrapper, GET on the base read route, exact endpoint configuration, and visibility of a group with options. The error occurs in the validation phase, before custom clauses are executed. |
| No filter in `/datamodel` | Check whether the route is connected, table read permission exists, the user can see the record, the record is active, the endpoint matches exactly, and the option list is not empty. Also consider a cached empty list. |
| A new record is not yet visible | The existing session cache may remain valid for up to five minutes; request the datamodel again afterwards. |
| A dropdown instead of separate checkboxes | The frontend determines the presentation. `Delimiter = ","` enables multiple selections; it does not prescribe a specific visual component. |
| HTTP 400 after selection | Check hidden/removed options, casing in values, empty elements, spaces after commas, and repeated parameter names. |
| Error about conflicting parameters | The user sees duplicate names, or a name conflicts with a native parameter/filter. Check all records visible to that user. |
| Configuration error persists after a database correction | A semantically invalid but successfully parsed record may still be in the snapshot. Let the cache expire or use a new session. |
| No results despite a valid option | Inspect the final clause and the substituted UID. Check whether the condition fits the endpoint query. Multiple groups are combined with AND. Without a UID, `1=0` is used. |
| No custom log messages | Check NLog rules for `Custom Filtering`, the level, the target, and whether the expected DLL is loaded. |
| Error about a non-JSON datamodel | A product change or another plugin has changed the expected response builder. Check route construction and compatibility. |

Database read errors are not silently converted into empty configuration. The plugin logs and propagates them. The eventual HTTP representation of such configuration/infrastructure errors follows the API Server's exception handling. Explicitly invalid client selections and validation errors produce HTTP 400.

## 15. Tests and verification

### 15.1 Running the tests

The test project is a console program with its own assertions, not a conventional xUnit/NUnit test project. Run it with `dotnet run`; `dotnet test` alone is not the intended proof that the suite has been executed here.

```powershell
# Run from the cloned repository root.
dotnet run --project .\tests\CustomFiltering.Tests.csproj -c Release
```

Successful checks write `PASS ...`. `TestEntry.RunAsync()` returns exit code 0 on success and 1 on an exception. The default run uses test doubles and product DLLs, but does not read the live configuration database.

### 15.2 Test classes and helpers

| File/class | Checks or supports |
| --- | --- |
| `Program.cs` / `TestEntry` | Loads product assemblies and native dependencies; runs the suites; handles exit codes and the optional `--database` flag. |
| `FilterTests` | Idempotent registration, no global filter list, exclusion of anonymous APIs, column mapping, JSON formats, and option validation. Also contains `Check`, `ExpectInvalid`, and the model helper `Make`. |
| `RequestPipelineTests` | User isolation, preservation of standard metadata, dynamic names and groups, hidden filters, conflicts, and integration with the actual generated OOTB datamodel route. Contains a request helper. |
| `ParameterValidationTests` | Reproduces the original unknown-parameter error using the actual validator; checks visible names, hidden names, original errors, GET scope, and one shared configuration read. |
| `CacheTests` | Runs the actual OOTB `CachedSelector` and `ResponseCache` for ordinary requests, custom requests, and datamodels; checks preservation of standard caching and separate cache decisions. |
| `CacheTests.FixedKey` | Test implementation of `ICacheKeyGenerator` with a fixed key. |
| `SessionCacheTests` | Exactly five minutes, no extension on hits, empty entries, separation by session/group/project/endpoint, shared loads, cancellation, errors, and NLog. |
| `SessionCacheTests.ManualClock` | Controllable `TimeProvider`, allowing expiration times to be tested without real waiting. |
| `RepositoryTests` | Table read permissions, no unnecessary query, endpoint condition, SQL escaping, cancellation, and session cache reuse. |
| `RepositoryTests.Stub<T>` | General `DispatchProxy` helper for controlled implementations of product interfaces. |
| `DynamicFilterTests` | Options per user, AND/OR grouping, multiple selection, rejection of invalid values, UID escaping, no identity, cancellation, and final clause logging. Contains session/request helpers and `ExpectAsync<T>`. |
| `DatabaseTests` | Optional read check of actual stored records and their conversion into filter groups. |

The test files are in [tests](tests). Some integration tests use reflection to invoke internal One Identity test targets such as `CachedSelector`; this is test code. The production path does not replace private members through reflection.

### 15.3 Optional database check

```powershell
dotnet run --project .\tests\CustomFiltering.Tests.csproj -c Release -- --database
```

This test opens its own SQL connection for a read check, by default to `localhost`, database `OneIM10`, with Windows authentication. `CUSTOM_FILTER_TEST_CONNECTION` can override this for the test. This is not a production path of the plugin and does not prove which records an authenticated portal user may read through One Identity.

The test expects active records and checks their conversion into groups. It is not a general check for every possible database content; for example, intentionally empty groups do not fit the expectation that every record read produces a group. The administration scripts are not executed.

### 15.4 What still needs to be checked after deployment

Use two actual portal users with different record read permissions. Check the datamodel for both, and also try a manually entered parameter hidden from that user. Then test one and multiple options, the final clause, and the appearance of a change after cache expiration.

The existing regression tests check many edge cases, but do not replace checking the actual table permissions, endpoint query, server configuration, and frontend in the target environment. No new runtime functionality or new tests were added in writing this document.

## 16. Building and deployment

### 16.1 Project settings

| Setting | Value |
| --- | --- |
| Target framework | `net10.0` |
| Current project version | `1.0.0` |
| Assembly name | `CCC.CustomFiltering.CompositionApi.Server.Plugin` |
| Root namespace | `CCC.CompositionApi.CustomFiltering` |
| SDK selection | `global.json`: `10.0.100`, `rollForward: latestFeature`, no prereleases |
| Default product directory | `E:\One Identity\OneIM10` |
| References | `QBM.CompositionApi`, `QBM.CompositionApi.Server`, `QER.CompositionApi`, `QER.CompositionApi.Server.PlugIn`, `VI.Base`, `VI.DB`, `NLog`, `Microsoft.AspNetCore.SystemWebAdapters` |
| Framework reference | `Microsoft.AspNetCore.App` |

`OneIdentity.References.props` checks that the required DLLs exist. The product references have `Private=false`: the API Server supplies these assemblies. The production csproj excludes `tests/**/*.cs` and makes internal types accessible to `CustomFiltering.Tests` through `InternalsVisibleTo`.

### 16.2 Build commands

```powershell
# Run from the cloned repository root.
dotnet build .\OneIdentityCustomFiltering.sln -c Release
dotnet build .\OneIdentityCustomFiltering.sln -c Debug
```

A different product directory can be selected with:

```powershell
dotnet build .\OneIdentityCustomFiltering.sln -c Release '-p:OneIdentityInstallDir=D:\OneIdentity\10'
```

The test loader also uses the environment variable `OneIdentityInstallDir`. For a different installation, ensure that build references and the runtime test loader use the same product version:

```powershell
$env:OneIdentityInstallDir = 'D:\OneIdentity\10'
dotnet run --project .\tests\CustomFiltering.Tests.csproj -c Release
```

Release output: `bin/Release/net10.0/CCC.CustomFiltering.CompositionApi.Server.Plugin.dll`. The Debug variant is under `bin/Debug/net10.0`.

### 16.3 Deployment and version checks

Deploy the plugin DLL through the API Server's existing deployment process. Include the corresponding PDB for debugging purposes. Do not leave old provider assemblies with the same function active alongside the new version. Reload the code version by restarting the relevant API application according to the administration process.

Check the assembly and version actually loaded, the startup message, the connected endpoints, and behavior with authenticated users. Merely placing a new DLL on disk does not prove that the running process is already using it.

Changing code versions also clears the process-local caches through the restart. Ordinary configuration changes do not require a restart. The plugin does not request Administration Portal configuration or separate database credentials.

## 17. Design choices, limitations, and upgrade considerations

### 17.1 Why additional integration alongside `IDynamicFilter`?

The standard interface can determine options through `GetOptionsAsync(IRequest, ...)` and conditions through `GetClausesAsync(IRequest, ...)` using the current user session. With normal registration, however, the number of filter objects and their URL parameter names are already part of the shared API definition.

This plugin also obtains the number of groups, their names, titles, and endpoint assignments from user-dependent records. Therefore, no user records are added to `Read.DynamicFilters`. The registry connects one general `IClauseProvider`, the datamodel wrapper adds the visible groups, and the parameter wrapper allows the corresponding names.

A simpler standard registration is possible when fixed parameter names and predefined groups are acceptable. That is a different functional choice. The current implementation retains the dynamic design.

### 17.2 Difference from the original design

| Original design | Current design |
| --- | --- |
| Configuration object through `IConfigService`/Administration Portal. | `CCC_CustomFilters` through the authenticated user session. |
| Configuration applied through `Build()` and later through the configuration setter. | `Build()` installs only general handlers; configuration is obtained during requests. |
| `IPredefinedFilter` in `Read.OptionalClauseProviders`. | Request-scoped `IDynamicFilter` plus custom metadata, validation, and query integration. |
| Shared configuration of groups and options. | Configuration visible according to each user session's permissions. |
| No current session/endpoint cache or operator setting. | Five-minute cache, multiple selection, AND/OR per group, and custom logging. |

The original code also used the request session when substituting `%UserID%` for a selection. The change is therefore not that a user identity appears in the clause only now; the main changes are configuration reading and dynamic integration.

### 17.3 Existing boundaries

- The provider targets `PortalApiProject`; other API projects are not automatically extended.
- Support focuses on existing authenticated CRUD read routes and their generated datamodel. Write methods, arbitrary custom routes, and all possible secondary routes are not automatically covered by the same behavior.
- Adding a database record alone does not create a new route.
- The static OpenAPI definition does not contain the parameter names determined per user. Clients discover them through the user's datamodel.
- The five-minute cache also delays visibility changes, deletions, and operator changes. The plugin provides no immediate invalidation or change notification.
- The plugin has no administration interface, SQL editor, SQL parser, or database index migration.
- The actual UI presentation is determined by the frontend. The plugin supplies metadata, options, and a delimiter.
- An invalid visible record can cause the relevant datamodel or custom filter request for that endpoint to fail. The code does not silently skip configuration errors. Ordinary data requests without additional parameters do not load that configuration.

### 17.4 Product integration points to check during upgrades

The following One Identity 10 product types explain the integration and are relevant comparison points during an upgrade. Product source is not included in this repository; consult your licensed product materials for these types:

| Product source | Why is it relevant? |
| --- | --- |
| `IDynamicFilter.cs` and `IBaseFilter.cs` | Contracts for options, clauses, delimiter, name, and title. |
| `DataModelRouteProvider.cs` | Generation of the datamodel route, `JsonResponseBuilder`, and standard metadata. |
| `EntityCollectionRouteBuilder.cs` | Construction of static route parameters for standard filters. |
| `MethodRequestHandler.cs` | Authentication, validation before response cache selection, and use of `ResponseCacheKeyGenerator`. |
| `EntityCollectionRequest.cs` and `CrudExtensions.cs` | Collection and combination of filter/query clauses. |
| `CachedSelector.cs` | Behavior of the standard response cache that is bypassed for custom requests. |

Also check the name/assembly of `ParameterValidator`, error code `ApiServer0030`, the scope of `RequestScopeContext.Current`, the lifetime of the authenticated `ISession` object, and changes to the fields of `DataModel`. New datamodel fields are not automatically carried over by the custom object initializer.

The project documentation records previous local validation against product DLLs `10.0.470.1340`. Repeat the integration tests with the actual product version to be deployed; successful compilation alone does not prove that these integration points work.

## 18. Maintenance change map

| Desired change | Start here | Also check |
| --- | --- | --- |
| Different database field or additional configuration field | `CustomFilterRepository.FromValues()` and `CustomFilter` | Selection list, parser tests, example JSON, and this manual. |
| Different endpoint selection | `CustomFilterRepository.LoadAsync()` and `CustomFilterRegistry.Apply()` | Exact URL comparisons, cache key, anonymous/secondary routes, and integration tests. |
| Different visible title or frontend metadata | `CustomFilterEndpoint.AddToDataModelAsync()` | Preservation of standard metadata and tests of serialized datamodels. |
| Different combination of options | `CustomDynamicFilter.GetClausesAsync()` | Parentheses, duplicate/invalid selections, final log entry, operator parser, and tests. |
| Additional placeholder | `CustomDynamicFilter.BuildClause()` | Source of the value, SQL formatter, empty identity, and escaping tests. |
| Different cache duration | `CustomFilterSessionCache.Lifetime` | Timing tests, permission/change latency, logging, and documentation. |
| Immediate cache invalidation | Design around both session and request caches | Multiple API processes, in-flight requests, and consistency of the selected snapshot. This does not currently exist. |
| Support for fixed standard registration | Provider/registry and `Read.DynamicFilters` | This changes support for dynamic names/groups; treat it as an architectural change. |
| Logging changes | The logger in the relevant class | Exact logger name `Custom Filtering`, exception details, and NLog tests. |

Preserve the following properties when making changes: database reads use the authenticated session; shared routes contain no user snapshot; parameter validation and execution share one snapshot; hidden/invalid selections are rejected; standard metadata remains intact; ordinary requests retain their original cache behavior.

For a functional change, update the relevant tests, [README.md](README.md), and this manual together. This keeps the administrative understanding and the actual code flow aligned.
