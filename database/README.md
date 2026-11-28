# Database setup and administration examples

The plugin expects `CCC_CustomFilters` to exist in the One Identity schema. Create and manage the custom table through your normal One Identity schema customization process, including the permissions needed by portal users.

| Column | Expected data |
| --- | --- |
| `UID_CCC_CustomFilters` | Unique record identifier. |
| `CCC_EndPoint` | Exact relative endpoint name, such as `itshop/requests`. |
| `CCC_UrlParameter` | Unique visible parameter name for that endpoint. |
| `CCC_Title` | Filter group title. |
| `CCC_Description` | Filter description. |
| `CCC_Options` | JSON operator and option definitions; see the [example](../configuration/CustomFilterOptions.json). |
| `XMarkedForDeletion` | Standard deletion marker; only zero or null is selected. |
| `XDateUpdated` | Standard update timestamp used by the administration scripts. |

The repository does not install the table or grant permissions automatically. Runtime reads use the authenticated portal user's One Identity session. The scripts below are separate administrative examples and are not called by the plugin.

## Change the operator without replacing options

In `Set-FilterOperator.sql`, set `@ExpectedDatabase`, `@Uid`, and `@Operator`. Run it against the intended database with `@Apply = 0` to inspect the proposed JSON. Set `@Apply = 1` only when ready to save. The script requires plugin version 4.1.0 or later.

## Preview replacement of the example options

`Replace-CustomFilterOptions.sql` targets an existing `itshop/requests` record using `custom_filter`. Set `@ExpectedDatabase` and `@Uid`; the default `@Apply = 0` leaves the record unchanged and returns proposed JSON, sample query results, and `ExpectedOriginalHash`.

To apply the reviewed replacement, set `@OriginalHash` to that returned hash and `@Apply = 1`. The hash check rejects a write if the existing options changed after inspection. The script uses the legacy array format, which means OR. Use `Set-FilterOperator.sql` afterwards if an explicit operator object is desired.

Neither script contains a customer record UID. Local backups belong in `database/backups/`, which is excluded from Git. Review the SQL rules against the target endpoint's query context before use.
