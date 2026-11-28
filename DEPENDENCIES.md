# Product dependencies and repository contents

This repository contains a custom extension for the One Identity Manager 10 Portal API, its tests, documentation, and configuration examples.

One Identity product assemblies, product source code, and vendor templates are not distributed here. Building and running the extension requires your own appropriately licensed One Identity Manager installation. Set `OneIdentityInstallDir` to its installation directory as described in the README. The API Server supplies the product assemblies at runtime.

The extension's assembly metadata is defined in `Properties/PluginAssemblyInfo.cs`. A legacy vendor template named `Properties/AssemblyInfo.cs`, if present in an existing local workspace, is excluded from compilation and version control. Its original notices are retained in that local file.

Keep local database backups outside the source repository. Generated binaries, IDE state, logs, and credentials are excluded from version control. The compiled plugin DLL is distributed as a GitHub release asset; One Identity product assemblies are not included. The configuration JSON is an example, and `database/readme.md` explains how to create the required extension manually. No customer database export is required to build the project.

One Identity product names identify the integration target. This repository is an independent custom extension and is not an official One Identity product distribution.
