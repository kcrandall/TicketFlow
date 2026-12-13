# TicketFlow.Access.AspNetCore

ASP.NET Core authentication for TicketFlow service accounts and applications behind a trusted identity proxy.

To support service accounts alongside an existing authentication scheme, register TicketFlow access control and its stores, then configure the hybrid scheme on the host.

```csharp
using TicketFlow.Access.AspNetCore;

services.AddTicketFlowHybridAuthentication(
    primaryScheme: "Cookies",
    configureApiKey: options => options.DefaultScope = ticketScope);
```

Use the name of a scheme already registered by your host and a server-defined `TicketScope` for the service account. By default, the hybrid scheme routes `X-Api-Key` and TicketFlow service-account bearer credentials to the API key handler. Other requests use the primary scheme.

For proxy-based authentication, use `AddTicketFlowExternalIdentityAuthentication` and configure the proxy to strip incoming identity headers before setting its own. Use `MapTicketFlowRoleCatalogEndpoint` with a scope resolver to expose the authenticated role catalog at `/.well-known/ticketflow-roles`.
