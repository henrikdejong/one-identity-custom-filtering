# Custom Filtering for One Identity Manager

**Relevant views for every user. Configurable as your business changes.**

Employees, managers, and service teams often use the same portal to answer different questions. Which requests are for me? What did I request for someone else? Which products assigned to my team are still active? What is due to expire soon?

Custom Filtering brings these business questions into the One Identity Manager portal as clear, reusable filter choices. Users select a meaningful view of the information they are already allowed to access, while your organization controls which filters are available to whom.

The result is a portal experience built around everyday tasks, with filter definitions that can evolve through central configuration.

## Make everyday work easier to navigate

Large request and assignment lists can require users to repeat the same search steps each time they visit the portal. Custom Filtering packages useful conditions into named choices that users can recognize and reuse.

Examples include:

| Business question | Example filter | Practical value |
| --- | --- | --- |
| Which requests concern me? | Requests for me | Focus on requests where the current user is the recipient. |
| What have I requested for others? | Requested by me | Find requests submitted by the current user, including requests made on behalf of others. |
| Which products does my team currently have? | My direct team's active products | Give managers a focused view of active products assigned to their direct reports. |
| What still needs to complete? | My pending requests | Find pending requests involving the current user. |
| What is approaching its end date? | My products expiring within 30 days | Help users identify upcoming expirations and plan their next steps. |

These examples illustrate how filters can express your organization's terminology and business rules. The available views depend on the configured rules, the data exposed by the relevant portal endpoint, and the user's permissions.

## Different users, relevant choices

A filter that is useful to a manager may not be relevant to an employee. Custom Filtering allows different users to see different filter groups within the same supported portal area.

Filter configuration is read through the signed-in user's One Identity session. Existing One Identity permissions determine which configuration records that user can read. This lets your organization make a filter available to one audience while keeping it unavailable to another.

The same principle applies when a filter is used: the server checks that the requested filter and its selected options are available to that user. Existing access controls on the underlying results remain in effect. Selecting a filter narrows the permitted results; it does not grant additional access.

## Combine choices with a clear meaning

Users can select multiple options within a filter group. Your organization determines how those selections work together:

- **OR — match any selected option.** For example, show requests that are either for me or were submitted by me.
- **AND — match every selected option.** For example, combine compatible conditions to focus on a more specific subset of records.

The group title shows whether it uses AND or OR, helping users understand what their selection means. Separate filter groups further narrow the results together.

## Adapt filters through central configuration

Filter definitions are stored centrally in the One Identity database. Your implementation team configures where a filter applies, its title, its selectable options, and the rules behind those options.

Once the extension is installed and the relevant endpoints are supported, adding or changing filter definitions does not require a plugin code change, rebuild, or API restart. The same mechanism supports additional groups and revised business rules as needs change.

Configuration is cached per user session and endpoint for five minutes, including cases where no filters are available. This reduces repeated configuration reads. Changes become available on the next relevant request after that cache expires; refreshing the portal view then displays the updated choices.

## How it works

1. **Your team defines the views.** Configure useful filter groups against existing supported portal endpoints and set the appropriate visibility permissions.
2. **A user opens a supported list.** The extension retrieves the filter configuration visible to that user and supplies the available choices to the portal.
3. **The user selects one or more options.** The server validates the selection and applies the configured conditions to the data query.
4. **The portal shows the matching results.** Existing filters and access controls continue to apply. Operational logging records the applied custom condition to support troubleshooting.

The extension works with the One Identity Manager 10 Portal API and its standard filter presentation. It adds filtering to eligible existing read endpoints; the frontend determines how those choices are displayed.

## Value for users and application owners

- **Less repetitive searching:** turn recurring business questions into reusable filter choices.
- **A more relevant experience:** offer different filter groups to different audiences through existing permissions.
- **Consistent business definitions:** maintain the conditions behind a named filter in one central place.
- **Easier ongoing changes:** adjust configured filters without rebuilding or restarting the plugin.
- **Visibility for support teams:** inspect the conditions actually applied when investigating unexpected results.

## Start with the questions your users ask most

Choose one frequently used portal list and identify the views that would make it more useful. Agree on the business rules, decide which audiences should see each filter, and validate the experience with representative users.

From there, extend the configuration to other supported endpoints and use cases. Custom Filtering gives your organization a practical way to make the One Identity portal more relevant to the people who use it every day.
