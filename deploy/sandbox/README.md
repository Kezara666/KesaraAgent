# Sandbox

Agent commands and scripts run on this computer in PowerShell, in the workspace folder. Docker is used for one thing
only: testing a tool that the Tool Forge generated, before it can be promoted. Generated tool code never runs on the
host.

Each test runs in a container with no network, a read-only filesystem, all capabilities dropped, and user 1000.

Configuration (`appsettings` or environment variables):

```
Agent__Sandbox__ToolTestImage=mcr.microsoft.com/dotnet/sdk:10.0-alpine
```

The default image is shown above. Only the configured image is allowed.
