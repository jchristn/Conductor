# Conductor REST API

This document describes the public HTTP APIs exposed by Conductor, including authentication, tenant scoping, core resources, operational endpoints, and proxied Virtual Model Runner APIs.

Primary audience: developers, automation engineers, and sysadmins integrating directly with Conductor.

## API version and base URL

The management API is versioned under `/v1.0`.

Examples in this document assume:

```text
http://127.0.0.1:9000
```

So a full resource URL looks like:

```text
http://127.0.0.1:9000/v1.0/virtualmodelrunners
```

Examples use `127.0.0.1` rather than `localhost`, because some clients (notably on Windows) try IPv6 `::1` first for `localhost` and stall before falling back to IPv4. With the default `Webserver.Hostname` of `localhost`, the server listens on `127.0.0.1`.

Examples that send `YOUR_TOKEN` work with the "API Key" the server prints on first run. That token belongs to a global-admin user in the first-run tenant `default`. The examples name that tenant explicitly, although a global admin's writes default to its own tenant (see [Tenant scoping rules](#tenant-scoping-rules)).

## Content type and enum format

- Request and response bodies use JSON unless noted otherwise.
- Enum values are serialized as strings such as `OpenAI`, `LeastRecentlyUsed`, or `FailClosed`.
- Successful deletes return HTTP `204 No Content`.
- Successful creates generally return HTTP `201 Created`.
- An enum value that is not valid returns `400` with a message that lists the valid values, for example `The value of 'ApiType' is not valid. Valid values: Ollama, OpenAI, Gemini, vLLM, Anthropic, TypeSafe, Ollaya, OllamaCloud, OpenAICompatible.`
- Responses do not echo request headers. Earlier versions returned `Host`, `Accept`, `Accept-Language`, and `Accept-Charset` as response headers; v1.1.0 removes them.
- Responses omit properties whose value is `null`. A field that this document shows as `null`, or describes as null when unset, is absent from the response JSON rather than present with a `null` value. Clients should treat a missing property as `null`. Request bodies may send `null` or leave the property out.

## Authentication

Conductor supports four practical authentication styles.

### 1. Bearer token authentication

Use a credential bearer token in the `Authorization` header:

```http
Authorization: Bearer cred_xxx_or_token_value
```

This is the standard authentication mode for tenant users and API clients.

### 2. Header-based user authentication

You can also authenticate a tenant user directly with headers:

```http
x-tenant-id: default
x-email: admin@conductor
x-password: password
```

This is less common than bearer tokens, but it is supported by the server.

### 3. Administrator header authentication

System administrator routes accept:

```http
x-admin-email: admin@example.com
x-admin-password: secret
```

### 4. Administrator API keys

If admin API keys are configured in server settings, they can be sent as either:

```http
x-admin-apikey: your-admin-api-key
```

or:

```http
Authorization: Bearer your-admin-api-key
```

### Gemini-compatible `?key=` behavior

For bearer-token-authenticated proxied Gemini requests, Conductor also checks `?key=` if no bearer token is present. This is intended to support Gemini-style clients.

### `x-api-key` on Anthropic virtual model runners

On proxied requests to a VMR whose `ApiType` is `Anthropic`, Conductor also accepts a normal Conductor credential (bearer token) in the `x-api-key` header, because that is where Anthropic clients such as Claude Code and the Anthropic SDKs send their key. The `Authorization` header is checked first, then `x-api-key`, then `?key=`. The value is looked up exactly like a bearer token, so it must be a Conductor credential, not an Anthropic key.

- Other VMR types never accept `x-api-key` as a credential. A request to an OpenAI VMR with only `x-api-key` gets the generic `401`.
- Inbound `authorization`, `x-api-key`, and `anthropic-api-key` headers are never forwarded upstream for any API family. Conductor authenticates to the upstream with the endpoint's own key.
- The administrator header is `x-admin-apikey`, so this does not collide with administrator authentication.
- When authentication fails on an Anthropic VMR, the `401` uses the Anthropic error shape with `authentication_error` (see [Anthropic](#anthropic)).

## Authorization levels

Conductor's route permissions are split across four levels:

| Level | Meaning |
| --- | --- |
| `Public` | No authentication required. |
| `Authenticated` | Any authenticated tenant user, global admin user, or system administrator. |
| `TenantAdmin` | A user with `IsTenantAdmin=true`, any global admin user, or any system administrator. |
| `GlobalAdmin` | A user with `IsAdmin=true` or any system administrator. |
| `AdminOnly` | Only system administrator authentication or admin API keys. |

Important distinction:

- A global admin user is a normal tenant user credential whose user record has `IsAdmin=true`.
- A system administrator is an `Administrator` account authenticated with admin headers or an admin API key.

## Tenant scoping rules

Most resources are tenant-scoped:

- users
- credentials
- model runner endpoints
- model definitions
- model configurations
- load-balancing policies
- virtual model runners
- request history

Rules:

- Normal tenant users, including tenant admins, are always scoped to their own tenant. A `TenantId` in their request body or a `?tenantId=` query is ignored.
- Global admin users and system administrators can work across tenants. They name the tenant with `TenantId` in the request body on create, validate, and update routes, and with `?tenantId=<tenant-id>` on read, delete, list, health, and action routes (such as `drain`, `load-model`, and `apikey`).
- When a global admin user leaves the tenant out of a write (create, update, delete, validate, `drain`, `resume`, `quarantine`, endpoint and VMR `load-model`, `keep-warm/run`, `runtime-stats/reset`, `runtime-backoff/clear`, and Ollama model `pull` and `delete`), the request acts on the user's own tenant. The first-run "API Key" is a global-admin credential in tenant `default`, so its writes default to `default`.
- A system administrator (admin API key or admin headers) has no tenant. A write without a tenant returns `400` with `TenantId is required: system administrator credentials have no tenant, so supply TenantId in the request body (create and update) or the tenantId query parameter (delete and other routes).`
- Reads are unchanged: a global admin or system administrator that leaves the tenant out of a read or list gets every tenant's resources.
- Analytics saved reports are the exception: a report created without a tenant is a global report. Request history deletes also follow the read rule, so a cross-tenant caller that leaves the tenant out can delete entries in any tenant.
- Proxied requests follow a stricter rule: a credential can call only VMRs in its own tenant, even when it belongs to a global admin. See [Proxied Virtual Model Runner APIs](#proxied-virtual-model-runner-apis).
- The tenant created on first run is `default`. The examples in this document use it.

Example:

```text
GET /v1.0/modelrunnerendpoints/mre_123?tenantId=default
```

## Common list query parameters

Many list endpoints accept these query parameters:

| Query parameter | Type | Notes |
| --- | --- | --- |
| `maxResults` | integer | Maximum items to return. Server clamps to `1..1000`. Default is `100`. |
| `continuationToken` | string | Opaque pagination token from a previous response. |
| `nameFilter` | string | Partial name filter. Only available on routes whose controller supports it. |
| `activeFilter` | boolean | Filter active vs inactive resources. |

Typical list response shape:

```json
{
  "Data": [],
  "TotalCount": 0,
  "HasMore": false
}
```

`ContinuationToken` is present only when there is another page (`HasMore` is `true`).

## Common error behavior

Typical response codes:

| Status | Meaning |
| --- | --- |
| `200` | Success |
| `201` | Resource created |
| `204` | Delete succeeded, no body |
| `400` | Validation failure or malformed request |
| `401` | Authentication or authorization failure |
| `403` | Authenticated caller is forbidden, including model access denials on proxied requests |
| `404` | Resource not found |
| `409` | Conflict, such as deleting an attached model access policy without `forceDetach=true` |
| `500` | Unexpected server failure |
| `502` | Proxied request failed to reach the upstream endpoint (connection refused, reset, DNS failure) |
| `504` | Proxied request: the upstream endpoint did not return response headers within the effective `TimeoutMs`. The body's `Code` is `UpstreamTimeout` and the `X-Conductor-Error-Code` response header is set. See [Request timeouts](#request-timeouts-time-to-first-byte). |

The dashboard client expects error payloads to include `Message` or `message`, but exact error bodies may vary by route.

Proxied requests add two rules:

- A path outside the VMR type's namespace returns `404` without being forwarded. See [Request classification by VMR type](#request-classification-by-vmr-type).
- Errors that Conductor itself generates carry Conductor's reason code in the `X-Conductor-Error-Code` response header on every API family. On an `Anthropic` VMR they also use the Anthropic error shape. See [Proxy error codes](#proxy-error-codes) and [Anthropic](#anthropic).

Route-level authorization failures, such as a standard user calling a `TenantAdmin` route, return `401`, the same as a missing credential.

## Core resource shapes

These are the primary JSON resources used across the API. The shapes list every field, including fields that can be `null`. Responses leave out `null` fields (see [Content type and enum format](#content-type-and-enum-format)), so a field shown as `null` here is absent from a response until it has a value.

### Tenant

```jsonc
{
  "Id": "default",                // server-generated unless explicitly provided
  "Name": "Default Tenant",       // required
  "Active": true,
  "Labels": ["production"],
  "Tags": { "region": "us-west" },
  "Metadata": { "owner": "ops" },
  "CreatedUtc": "2026-05-18T12:00:00Z",
  "LastUpdateUtc": "2026-05-18T12:00:00Z"
}
```

### User

```jsonc
{
  "Id": "usr_xxx",
  "TenantId": "default",
  "FirstName": "Admin",           // required
  "LastName": "User",             // required
  "Email": "admin@conductor",     // required
  "Password": "password",         // write-only and never returned; required on create (an omitted or empty value returns 400); omit it on update to keep the stored one
  "Active": true,
  "IsAdmin": true,
  "IsTenantAdmin": true,
  "Labels": [],
  "Tags": {},
  "Metadata": null,
  "CreatedUtc": "2026-05-18T12:00:00Z",
  "LastUpdateUtc": "2026-05-18T12:00:00Z"
}
```

### Credential

```jsonc
{
  "Id": "cred_xxx",
  "TenantId": "default",
  "UserId": "usr_xxx",
  "Name": "Primary API Key",
  "BearerToken": "token-value",   // generated if omitted on create
  "Active": true,
  "Labels": [],
  "Tags": {},
  "Metadata": null,
  "CreatedUtc": "2026-05-18T12:00:00Z",
  "LastUpdateUtc": "2026-05-18T12:00:00Z"
}
```

### Model Runner Endpoint

```jsonc
{
  "Id": "mre_xxx",
  "TenantId": "default",
  "Name": "GPU Host A",                 // required
  "Hostname": "gpu-a.local",            // required
  "Port": 11434,
  "ApiKey": "****cdef",                 // masked in every response; omitted when unset. See ApiKey handling
  "ApiType": "Ollama",                  // Ollama, OpenAI, Gemini, vLLM, Anthropic, TypeSafe, Ollaya, OllamaCloud, OpenAICompatible
  "UseSsl": false,
  "AnthropicVersion": null,             // Anthropic only; yyyy-MM-dd; null uses Settings.Anthropic.DefaultVersion; omitted from responses when null
  "TimeoutMs": 300000,                  // time to first byte; see Request timeouts. Default 300000, minimum 1000
  "Active": true,
  "HealthCheckEnabled": true,           // false sends no probes and treats the endpoint as healthy; TypeSafe defaults to false
  "HealthCheckUrl": "/",
  "HealthCheckMethod": "GET",           // GET, HEAD, POST
  "HealthCheckRequestBody": null,       // sent as application/json when HealthCheckMethod is POST; required for POST; omitted from responses when null
  "HealthCheckIntervalMs": 5000,
  "HealthCheckTimeoutMs": 5000,
  "HealthCheckExpectedStatusCode": 200,
  "UnhealthyThreshold": 2,
  "HealthyThreshold": 2,
  "HealthCheckUseAuth": false,
  "MaxParallelRequests": 4,
  "Weight": 1,
  "ServiceState": "Normal",             // Normal, Draining, Quarantined
  "RigMonitor": {
    "Enabled": true,
    "HostnameOverride": null,
    "Port": 9990,
    "UseSsl": false,
    "TimeoutMs": 5000,
    "CollectDuringHealthCheck": true,
    "RequireReadyz": true,
    "HealthAffectedByRigMonitor": false,
    "MaxTelemetryAgeMs": 30000,
    "CapabilitiesRefreshIntervalMs": 60000,
    "TelemetryProfile": "Full",         // Basic, GpuPlacement, OllamaPlacement, Full, Custom
    "TelemetrySelectors": []
  },
  "Labels": [],
  "Tags": {},
  "Metadata": null,
  "CreatedUtc": "2026-05-18T12:00:00Z",
  "LastUpdateUtc": "2026-05-18T12:00:00Z"
}
```

`ApiType` values:

| Value | Wire API | Upstream auth | Client-facing (usable as a VMR type) |
| --- | --- | --- | --- |
| `Ollama` | Ollama `/api/*` | `Authorization: Bearer` when a key is set | yes |
| `OpenAI` | OpenAI `/v1/*` | `Authorization: Bearer` | yes |
| `Gemini` | Gemini `/v1beta/*` | `x-goog-api-key` | yes |
| `vLLM` | OpenAI `/v1/*` | `Authorization: Bearer` when a key is set | yes |
| `Anthropic` | Anthropic `/v1/*` | `x-api-key` and `anthropic-version` | yes |
| `TypeSafe` | TypeSafe System One `/v1/*` | `Authorization: Bearer` (key required) | yes |
| `Ollaya` | TypeSafe System One `/v1/*` | `Authorization: Bearer` when a key is set | no |
| `OllamaCloud` | Ollama `/api/*` | `Authorization: Bearer` (key required) | no |
| `OpenAICompatible` | OpenAI `/v1/*` | `Authorization: Bearer` when a key is set | no |

Type defaults: on create, the server fills fields that the request omits from the selected type. Nothing is inferred from the hostname. Fields the request sets are kept.

| Type | Hostname, port, SSL | Health check | `HealthCheckUseAuth` | `HealthCheckEnabled` | `HealthCheckIntervalMs` |
| --- | --- | --- | --- | --- | --- |
| `Anthropic` | `api.anthropic.com`, 443, `true` | `GET /v1/models?limit=1` | `true` | `true` | 60000 |
| `TypeSafe` | `api.typesafe.ai`, 443, `true` | `POST /v1/systemone` with the probe body below | `true` | `false` | 60000 |
| `Ollaya` | `127.0.0.1`, port as supplied (required, `PortRequired`), `false` | `GET /v1/models` | `false` | `true` | 5000 |
| `OllamaCloud` | `ollama.com`, 443, `true` | `GET /api/tags` | `true` | `true` | 60000 |
| `OpenAICompatible` | `127.0.0.1`, port as supplied (required, `PortRequired`), `false` | `GET /v1/models` | `false` | `true` | 5000 |

`Ollama`, `OpenAI`, `Gemini`, and `vLLM` keep the field defaults shown in the shape above. The TypeSafe health probe body asks one question, matching PolyPrompt's `TypeSafeClient` connectivity check:

```json
{"model":"jev-latest","state":"ping","questions":{"reachable":{"type":"noul","instructions":"Is this a test message?"}}}
```

#### ApiKey handling

- Read, list, create, and update responses mask `ApiKey` as `****` followed by the last four characters (for example `****cdef`). A key of four characters or fewer is shown as `****`. When no key is set, `ApiKey` is omitted from the response.
- On create and update, an omitted or `null` `ApiKey` keeps the stored key, and so does the masked value that a read returned. An empty string (`""`) clears the key. Any other value replaces it. Before v1.1.0, omitting `ApiKey` on update cleared the key.
- `GET /v1.0/modelrunnerendpoints/{id}/apikey` returns the full value and writes an audit log line. See [Reveal an endpoint API key](#reveal-an-endpoint-api-key).
- Backup export and restore keep the real, unmasked keys, so backup files are sensitive.
- The MCP server masks keys in its outputs the same way.

### Endpoint Group

```jsonc
{
  "Id": "egp_xxx",
  "TenantId": "default",
  "Name": "Primary GPU Pool",            // required
  "Description": "Preferred low-latency endpoints",
  "Priority": 0,
  "Active": true,
  "TrafficWeight": 100,
  "EndpointIds": ["mre_a", "mre_b"],     // required; endpoints must be in the same tenant
  "Labels": [],
  "Tags": {},
  "Metadata": null,
  "CreatedUtc": "2026-06-26T12:00:00Z",
  "LastUpdateUtc": "2026-06-26T12:00:00Z"
}
```

### Model Definition

```jsonc
{
  "Id": "md_xxx",
  "TenantId": "default",
  "Name": "llama3.2:latest",      // required
  "SourceUrl": null,
  "Family": "llama",
  "ParameterSize": "8B",
  "QuantizationLevel": "Q4_K_M",
  "ContextWindowSize": 8192,
  "SupportsEmbeddings": false,
  "SupportsCompletions": true,
  "SupportsDecisions": false,     // answers TypeSafe System One decision requests; default false
  "Active": true,
  "Labels": [],
  "Tags": {},
  "Metadata": null,
  "CreatedUtc": "2026-05-18T12:00:00Z",
  "LastUpdateUtc": "2026-05-18T12:00:00Z"
}
```

### Model Configuration

```jsonc
{
  "Id": "mc_xxx",
  "TenantId": "default",
  "Name": "Low Temperature",      // required
  "ContextWindowSize": 8192,
  "Temperature": 0.3,
  "TopP": 0.95,
  "TopK": 40,
  "RepeatPenalty": 1.1,
  "MaxTokens": 1024,
  "Model": null,                  // null means applies to any model
  "PinnedEmbeddingsProperties": {},
  "PinnedCompletionsProperties": {
    "temperature": 0.3
  },
  "Active": true,
  "Labels": [],
  "Tags": {},
  "Metadata": null,
  "CreatedUtc": "2026-05-18T12:00:00Z",
  "LastUpdateUtc": "2026-05-18T12:00:00Z"
}
```

### Load Balancing Policy

See [LOAD_BALANCING_POLICIES.md](LOAD_BALANCING_POLICIES.md) for the full schema, supported metrics, and authoring guidance.

Minimal example:

```jsonc
{
  "Id": "lbp_xxx",
  "TenantId": "default",
  "Name": "Least In-Flight",
  "Description": "Prefer the least busy endpoint.",
  "MaxTelemetryAgeMs": 30000,
  "Filters": [],
  "Ranking": [
    {
      "Metric": "health.inFlightRequests",
      "Direction": "Ascending",
      "Weight": 1.0
    }
  ],
  "FallbackMode": "UseLegacyLoadBalancingMode",
  "TieBreaker": "RoundRobin",
  "Active": true,
  "Labels": [],
  "Tags": {},
  "Metadata": null,
  "CreatedUtc": "2026-05-18T12:00:00Z",
  "LastUpdateUtc": "2026-05-18T12:00:00Z"
}
```

### Model Access Policy

Model access policies are tenant-scoped ACL resources attached to VMRs through `VirtualModelRunner.ModelAccessPolicyId`.

```jsonc
{
  "Id": "map_xxx",
  "TenantId": "default",
  "Name": "Production model access",
  "Description": "Default deny with explicit model grants.",
  "DefaultDecision": "Deny",
  "Active": true,
  "Rules": [
    {
      "Id": "mar_xxx",
      "TenantId": "default",
      "PolicyId": "map_xxx",
      "Name": "Finance credential can use chat model",
      "Priority": 100,
      "Effect": "Allow",
      "SubjectType": "CredentialLabel",
      "SubjectSelector": { "label": "finance" },
      "ResourceType": "ModelLabel",
      "ResourceSelector": { "label": "chat" },
      "VirtualModelRunnerId": null,
      "Actions": ["Completions", "ListModels"],
      "Active": true
    }
  ],
  "Labels": [],
  "Tags": {},
  "Metadata": null,
  "CreatedUtc": "2026-06-13T12:00:00Z",
  "LastUpdateUtc": "2026-06-13T12:00:00Z"
}
```

Supported enum values:

- `DefaultDecision`: `Permit`, `Deny`
- `Effect`: `Allow`, `Deny`
- `SubjectType`: `Credential`, `CredentialLabel`, `User`, `UserLabel`, `Tenant`, `Any`
- `ResourceType`: `ModelDefinition`, `ModelName`, `ModelLabel`, `VirtualModelRunner`, `Any`
- `Actions`: `Completions`, `Embeddings`, `ListModels`, `ShowModel`, `LoadModel`, `UnloadModel`, `ModelManagement`, `Decisions`

Proxied request types map to actions as follows. `Decisions` is separate: a rule that allows `Completions` does not allow decision requests.

| Action | Request types |
| --- | --- |
| `Completions` | OpenAI chat and completions, Gemini generate and stream, Ollama generate and chat, `AnthropicMessages`, `AnthropicCountTokens` |
| `Embeddings` | OpenAI, Gemini, and Ollama embeddings |
| `ListModels` | OpenAI, Gemini, Ollama tags and running models, `AnthropicListModels`, `TypeSafeListModels` |
| `ShowModel` | `OllamaShowModelInfo`, `AnthropicGetModel` |
| `Decisions` | `TypeSafeDecide` |
| `LoadModel`, `UnloadModel` | model load routes, Ollama pull and delete |

Selector objects support simple keys such as `label`, `labels`, `value`, `equals`, `prefix`, and `contains`.

### Virtual Model Runner

```jsonc
{
  "Id": "vmr_xxx",
  "TenantId": "default",
  "Name": "gpu-chat",                     // required
  "Hostname": null,
  "BasePath": "/v1.0/api/gpu-chat/",      // required; exactly one segment after /v1.0/api/
  "ApiType": "OpenAI",                    // client-facing only: Ollama, OpenAI, Gemini, vLLM, Anthropic, TypeSafe
  "LoadBalancingMode": "RoundRobin",      // RoundRobin, Random, FirstAvailable, LeastRecentlyUsed, Adaptive
  "LoadBalancingPolicyId": "lbp_xxx",
  "ModelAccessPolicyId": "map_xxx",
  "ModelRunnerEndpointIds": ["mre_a", "mre_b"],
  "AdaptiveLoadBalancing": {
    "SampleCount": 2,
    "ColdStartScore": 60,
    "EwmaAlpha": 0.2,
    "BackoffBaseMs": 30000,
    "BackoffMaxMs": 300000,
    "FailureThreshold": 3,
    "ExcludeBackoffEndpoints": true,
    "BackoffBreaksSessionAffinity": true,
    "GradualRecovery": true,              // after backoff expires, limit traffic until the endpoint succeeds again
    "RecoveryMaxInFlight": 1,             // concurrent trial requests to a recovering endpoint; 1 to 1000
    "Weights": {
      "Success": 35,
      "Latency": 25,
      "TimeToFirstToken": 15,
      "Pending": 15,
      "EndpointWeight": 10
    }
  },
  "EndpointGroupIds": ["egp_primary"],
  "EndpointGroups": [],                  // legacy inline groups; prefer EndpointGroupIds
  "ModelConfigurationIds": ["mc_default"],
  "ModelConfigurationMappings": {
    "llama3.2:latest": "mc_default"
  },
  "ModelDefinitionIds": ["md_llama"],
  "TimeoutMs": 300000,                    // time to first byte; see Request timeouts. Default 300000, minimum 1000
  "Retry": {                              // same-request retry on another endpoint; see Retries
    "Enabled": true,
    "MaxAttempts": 2,                     // total attempts including the first; 1 to 10
    "RetryOnConnectionFailure": true,
    "RetryOnTimeout": false,              // a timeout is often a cold model load
    "RetryOnStatusCodes": [429, 500, 502, 503, 504]  // 400 to 599
  },
  "AllowEmbeddings": true,
  "AllowCompletions": true,
  "AllowModelManagement": false,
  "AllowDecisions": true,                 // decision requests; must be true on a TypeSafe VMR
  "StrictMode": false,
  "SessionAffinityMode": "None",          // None, SourceIP, ApiKey, Header
  "SessionAffinityHeader": null,
  "SessionTimeoutMs": 600000,
  "SessionMaxEntries": 10000,
  "RequestHistoryEnabled": true,
  "KeepWarm": {                           // see Keep warm; disabled by default
    "Enabled": false,
    "Models": [],                         // empty = every active attached model definition
    "IntervalMs": 300000,                 // 30000 to 86400000
    "KeepAlive": "30m",                   // Ollama keep_alive; keep it longer than IntervalMs
    "TimeoutMs": 300000                   // per warm-up load; 1000 to 1800000
  },
  "Active": true,
  "Labels": [],
  "Tags": {},
  "Metadata": null,
  "CreatedUtc": "2026-05-18T12:00:00Z",
  "LastUpdateUtc": "2026-05-18T12:00:00Z"
}
```

A VMR's `ApiType` is the API its clients call, and it decides which endpoint types it may use:

| VMR `ApiType` | Accepted endpoint `ApiType` |
| --- | --- |
| `Ollama` | `Ollama`, `OllamaCloud` |
| `OpenAI` | `OpenAI`, `OpenAICompatible`, `vLLM` |
| `vLLM` | `vLLM` |
| `Gemini` | `Gemini` |
| `Anthropic` | `Anthropic` |
| `TypeSafe` | `TypeSafe`, `Ollaya` |

`Ollaya`, `OllamaCloud`, and `OpenAICompatible` are endpoint-only types and are rejected as a VMR type (`VmrApiTypeNotClientFacing`). An attached endpoint outside the table is rejected with `EndpointApiTypeMismatch`. Both rules apply through REST, MCP, and backup restore.

### Administrator response

```jsonc
{
  "Id": "adm_xxx",
  "Email": "admin@example.com",
  "FirstName": "System",
  "LastName": "Administrator",
  "Active": true,
  "CreatedUtc": "2026-05-18T12:00:00Z",
  "LastUpdateUtc": "2026-05-18T12:00:00Z"
}
```

Create/update administrator request bodies use:

```jsonc
{
  "Email": "admin@example.com",
  "Password": "secret",
  "FirstName": "System",
  "LastName": "Administrator",
  "Active": true
}
```

## Endpoint reference

### Health

| Method | Path | Auth | Notes |
| --- | --- | --- | --- |
| `GET` | `/` | Public | Root health check, returns `200 OK`. |
| `HEAD` | `/` | Public | Root health check without a body. |
| `GET` | `/health` | Public | Returns a small JSON health payload. |

Example `/health` response:

```json
{
  "status": "healthy"
}
```

### Authentication

| Method | Path | Auth | Notes |
| --- | --- | --- | --- |
| `POST` | `/v1.0/auth/login/credential` | Public | Exchange `TenantId`, `Email`, and `Password` for a bearer token. |
| `POST` | `/v1.0/auth/login/apikey` | Public | Validate a credential API key or configured admin API key. |
| `POST` | `/v1.0/auth/login/admin` | Public | Authenticate an `Administrator` by email/password. |

Credential login request:

```json
{
  "TenantId": "default",
  "Email": "admin@conductor",
  "Password": "password"
}
```

Credential login response:

```json
{
  "Success": true,
  "BearerToken": "token-value",
  "Tenant": {
    "Id": "default",
    "Name": "Default Tenant"
  },
  "User": {
    "Id": "usr_xxx",
    "Email": "admin@conductor",
    "FirstName": "Admin",
    "LastName": "User",
    "IsAdmin": true,
    "IsTenantAdmin": true
  }
}
```

Admin login response:

```json
{
  "Success": true,
  "Administrator": {
    "Id": "adm_xxx",
    "Email": "admin@example.com",
    "FirstName": "System",
    "LastName": "Administrator"
  }
}
```

Admin API key login response:

```json
{
  "Success": true,
  "IsAdmin": true,
  "ApiKey": "your-admin-api-key"
}
```

### Administrators

Auth level: `AdminOnly`

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/administrators` | List administrators. Query: `maxResults`, `continuationToken`, `activeFilter`. |
| `POST` | `/v1.0/administrators` | Create administrator. `Email` and `Password` are required; a body without either returns `400`. |
| `GET` | `/v1.0/administrators/{id}` | Read administrator. |
| `PUT` | `/v1.0/administrators/{id}` | Update administrator. |
| `DELETE` | `/v1.0/administrators/{id}` | Delete administrator. Cannot delete the currently authenticated administrator account. |

### Tenants

Every tenant route requires authentication. Before v1.1.0, all of them except purge accepted requests without credentials.

- `GET /v1.0/tenants`: `Authenticated`. System administrators and global admin users see every tenant. Other users see only their own tenant, and the paging and filter parameters do not apply to them.
- `GET /v1.0/tenants/{id}`: `GlobalAdmin`.
- `POST /v1.0/tenants`, `PUT /v1.0/tenants/{id}`, `DELETE /v1.0/tenants/{id}`, and `POST /v1.0/tenants/{id}/purge`: `AdminOnly` (a system administrator, through the admin API key or the admin headers).

A request without a credential, or with a credential below the route's level, gets `401`.

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/tenants` | List tenants. Query: `maxResults`, `continuationToken`, `nameFilter`, `activeFilter`. |
| `POST` | `/v1.0/tenants` | Create tenant. |
| `GET` | `/v1.0/tenants/{id}` | Read tenant. |
| `PUT` | `/v1.0/tenants/{id}` | Update tenant. |
| `DELETE` | `/v1.0/tenants/{id}` | Delete tenant and all subordinate tenant data (including QoS profiles and traffic classes). Request history is deleted first: entries, analytics events, and detail files for every VMR in the tenant. Returns `204`. |
| `POST` | `/v1.0/tenants/{id}/purge` | Purge (nuke) a tenant and all of its data; returns an itemized `TenantPurgeReport`. **System-admin only** (other callers get `401`). The body must echo the id as `{"ConfirmTenantId":"<id>"}` (mismatch → `400`); the reserved `default` tenant cannot be purged. |

### Users

Auth level: `TenantAdmin`

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/users` | List users. Query: `maxResults`, `continuationToken`, `nameFilter`, `activeFilter`, optional `tenantId` for cross-tenant callers. |
| `POST` | `/v1.0/users` | Create user. Cross-tenant callers supply `TenantId` in the body. `Password` is required: a body without a non-empty `Password` returns `400` (`Password is required when creating a user: ...`). The response does not contain `Password`. |
| `GET` | `/v1.0/users/{id}` | Read user. Optional `tenantId` query for cross-tenant callers. The response does not contain `Password`. |
| `PUT` | `/v1.0/users/{id}` | Update user. Cross-tenant callers supply `TenantId` in the body. An omitted `Password` keeps the stored one. The response does not contain `Password`. |
| `DELETE` | `/v1.0/users/{id}` | Delete user. Optional `tenantId` query for cross-tenant callers. Also deletes associated credentials. |

### Credentials

Auth level: `TenantAdmin`

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/credentials` | List credentials. Query: `maxResults`, `continuationToken`, `activeFilter`, optional `tenantId`. |
| `POST` | `/v1.0/credentials` | Create credential. Cross-tenant callers supply `TenantId` in the body. `UserId` names the owner; without it the credential belongs to the caller. `BearerToken` is generated if omitted. See [Credential owner](#credential-owner). |
| `GET` | `/v1.0/credentials/{id}` | Read credential. Optional `tenantId` query. |
| `PUT` | `/v1.0/credentials/{id}` | Update credential. Optional new `BearerToken` must be unique. |
| `DELETE` | `/v1.0/credentials/{id}` | Delete credential. Optional `tenantId` query. |

User responses (create, read, list, update) never contain `Password`. Passwords are still stored as sent, so protect the database and its backups.

#### Credential owner

On `POST /v1.0/credentials`, the owner is resolved like this:

- `UserId` set: the credential belongs to that user, who must exist in the target tenant. Otherwise the request returns `400` with `UserId '<id>' was not found in tenant '<tenant>'. A credential must belong to a user in the tenant it is created in.`
- `UserId` omitted: the credential belongs to the authenticated user.
- A system administrator has no user, so it must supply `UserId`. Without it the request returns `400` with `UserId is required: system administrator credentials have no user, so supply the UserId of a user in tenant '<tenant>'.`
- Only tenant admins, global admins, and system administrators can create credentials, so only they can name another user. Before v1.1.0 the body's `UserId` was replaced with the caller's, so a global admin creating a key for a standard user got a global admin key.

### Model Runner Endpoints

Auth level: `Authenticated`

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/modelrunnerendpoints` | List endpoints. Query: `maxResults`, `continuationToken`, `nameFilter`, `activeFilter`, optional `tenantId`. |
| `POST` | `/v1.0/modelrunnerendpoints` | Create endpoint. Cross-tenant callers supply `TenantId` in the body. |
| `POST` | `/v1.0/modelrunnerendpoints/validate` | Validate an endpoint draft without saving it. Optional query: `tenantId`, `existingId`. A new draft (no `existingId`, or one that does not exist) gets the type defaults first, as on create. |
| `GET` | `/v1.0/modelrunnerendpoints/{id}` | Read endpoint. Optional `tenantId` query. `ApiKey` is masked. |
| `GET` | `/v1.0/modelrunnerendpoints/{id}/apikey` | Tenant-admin route to reveal the full upstream API key. Optional `tenantId` query. Audited. See [Reveal an endpoint API key](#reveal-an-endpoint-api-key). |
| `PUT` | `/v1.0/modelrunnerendpoints/{id}` | Update endpoint. Cross-tenant callers supply `TenantId` in the body. An omitted, `null`, or masked `ApiKey` keeps the stored key; `""` clears it. For `Ollaya` and `OpenAICompatible`, an omitted `Port` keeps the stored port. A new `ApiType` that an attached VMR does not accept is rejected with `400` `EndpointApiTypeMismatch`. |
| `DELETE` | `/v1.0/modelrunnerendpoints/{id}` | Delete endpoint. Optional `tenantId` query. Also removes the endpoint from referenced VMRs and endpoint groups. |
| `POST` | `/v1.0/modelrunnerendpoints/{id}/drain` | Move the endpoint to `Draining` service state. Optional `tenantId` query. |
| `POST` | `/v1.0/modelrunnerendpoints/{id}/resume` | Move the endpoint back to `Normal` service state. Optional `tenantId` query. |
| `POST` | `/v1.0/modelrunnerendpoints/{id}/quarantine` | Move the endpoint to `Quarantined` service state. Optional `tenantId` query. |
| `POST` | `/v1.0/modelrunnerendpoints/{id}/load-model` | Tenant-admin route to load or verify a model on one concrete endpoint. Optional `tenantId` query. |
| `GET` | `/v1.0/modelrunnerendpoints/{id}/ollama/models` | Tenant-admin route to list local models on an Ollama endpoint. Optional `tenantId` query. |
| `POST` | `/v1.0/modelrunnerendpoints/{id}/ollama/models/pull` | Tenant-admin route to pull a model onto an Ollama endpoint. Optional `tenantId` query. |
| `POST` | `/v1.0/modelrunnerendpoints/{id}/ollama/models/delete` | Tenant-admin route to delete a local model from an Ollama endpoint. Optional `tenantId` query. |
| `GET` | `/v1.0/modelrunnerendpoints/health` | List cached health state for all endpoints in scope. Optional `tenantId` query. |
| `GET` | `/v1.0/modelrunnerendpoints/{id}/health` | Get cached health state for one endpoint. Optional `tenantId` query. |
| `GET` | `/v1.0/modelrunnerendpoints/{id}/rigmonitor` | Get cached RigMonitor status for one endpoint. Optional `tenantId` query. |

Endpoint health response fields include:

- `EndpointId`
- `EndpointName`
- `IsHealthy`
- `LastCheckUtc`
- `LastHealthyUtc`
- `LastUnhealthyUtc`
- `FirstCheckUtc`
- `TotalUptimeMs`
- `TotalDowntimeMs`
- `UptimePercentage`
- `ConsecutiveSuccesses`
- `ConsecutiveFailures`
- `InFlightRequests`
- `MaxParallelRequests`
- `Weight`
- `ServiceState`
- `LastError`
- `LastStateChangeUtc`
- `History`
- `RigMonitor`

Health checks are coalesced by effective request. When multiple active model runner endpoints use the same health-check method, base URL, health-check path, and auth context, Conductor sends one upstream health-check HTTP request and applies the result to each endpoint's own expected status code, thresholds, service state, and history.

RigMonitor status response fields include:

- `Enabled`
- `BaseUrl`
- `Ready`
- `ReadyStatus`
- `ReadyMessage`
- `LastReadyzUtc`
- `LastCapabilitiesUtc`
- `LastTelemetryUtc`
- `LastError`
- `Capabilities`
- `Telemetry`

`Capabilities` is a cached summary of platform support. `Telemetry` contains nested `System`, `Cpu`, `Memory`, `Network`, `Disk`, `Gpu`, and `Ollama` sections. RigMonitor applies only to `Ollama` endpoints; enabling it on an `OllamaCloud` endpoint fails validation with `OllamaCloudRigMonitorUnsupported`.

Endpoints with `HealthCheckEnabled=false` are not probed. Their health state reports `IsHealthy=true` with no `LastError`, and they stay eligible for routing.

Other endpoints start unhealthy. Conductor probes an endpoint immediately when it is created, when the server starts, and when its probe target (health check URL, method, auth, or body) changes. The first successful probe of an endpoint that has not been healthy since the server started marks it healthy; after that, probes run every `HealthCheckIntervalMs` and `HealthyThreshold` and `UnhealthyThreshold` apply. A new `Anthropic` endpoint, with its 60,000 ms interval, can therefore take traffic as soon as its first probe succeeds instead of after two intervals.

#### Create an endpoint

```bash
curl -X POST http://127.0.0.1:9000/v1.0/modelrunnerendpoints \
  -H "Authorization: Bearer YOUR_TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"TenantId":"default","Name":"Anthropic","ApiType":"Anthropic","ApiKey":"sk-ant-api03-...wxyz"}'
```

`TenantId` names the tenant. A global-admin credential, such as the first-run token, can leave it out to create the endpoint in its own tenant. A non-admin credential always creates in its own tenant. A system administrator must supply it.

Returns `201 Created` with the stored endpoint. Type defaults fill the omitted host, port, SSL, and health check fields, and `ApiKey` comes back masked. `AnthropicVersion` was not set, so it is absent from the response (null fields are omitted) and requests use `Anthropic.DefaultVersion`:

```jsonc
{
  "Id": "mre_xxx",
  "TenantId": "default",
  "Name": "Anthropic",
  "ApiType": "Anthropic",
  "Hostname": "api.anthropic.com",
  "Port": 443,
  "UseSsl": true,
  "ApiKey": "****wxyz",
  "HealthCheckEnabled": true,
  "HealthCheckMethod": "GET",
  "HealthCheckUrl": "/v1/models?limit=1",
  "HealthCheckUseAuth": true,
  "HealthCheckIntervalMs": 60000
  // other fields omitted
}
```

Create and update run the same validation as `POST /v1.0/modelrunnerendpoints/validate`, and `validate` applies the type defaults to a new draft the same way create does. When an error-severity rule fails, for example `AnthropicApiKeyMissing` for an `Anthropic` endpoint without a key, or `PortRequired` for an `Ollaya` or `OpenAICompatible` endpoint without a `Port`, they return `400` with the validation messages. Use the `validate` route to see the codes.

An update that changes `ApiType` to a type that an attached VMR does not accept fails with `400`, code `EndpointApiTypeMismatch` on field `ApiType`, and a message that names each affected VMR, for example `Endpoint 'Anthropic' cannot change its API type from Anthropic to OpenAI because it is attached to virtual model runner(s) 'claude' (Anthropic) that do not accept OpenAI endpoints. Detach it from those runners first, or keep API type Anthropic.` The stored endpoint is not changed.

#### Reveal an endpoint API key

`GET /v1.0/modelrunnerendpoints/{id}/apikey`

Auth level: `TenantAdmin`: a tenant admin, a global admin user, or a system administrator. Standard users cannot reveal keys, even though they can read and update endpoints. The route is tenant scoped: tenant admins can reveal keys only for endpoints in their own tenant, and cross-tenant callers pass `?tenantId=<tenant-id>`.

| Status | Meaning |
| --- | --- |
| `200` | The endpoint exists. The body holds the full key. |
| `401` | No valid credential, or the caller is a standard user. |
| `404` | No endpoint with that ID in the caller's tenant. |

```bash
curl "http://127.0.0.1:9000/v1.0/modelrunnerendpoints/mre_123/apikey?tenantId=default" \
  -H "Authorization: Bearer YOUR_TOKEN"
```

```json
{ "ApiKey": "sk-ant-api03-...wxyz" }
```

When the endpoint has no key, the response is `{}` (null values are not serialized). Every call writes an `Info` audit log line with the tenant, endpoint, requester (user and credential, or administrator), and whether a key was present. The key itself is never logged. The dashboard's reveal control and the endpoint Duplicate action use this route, as do the SDK methods `RevealModelRunnerEndpointApiKeyAsync` (C#), `revealModelRunnerEndpointApiKey` (JavaScript), and `reveal_model_runner_endpoint_api_key` (Python).

### Endpoint Groups

Auth level: `Authenticated`

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/endpointgroups` | List endpoint groups. Query: `maxResults`, `continuationToken`, `nameFilter`, `activeFilter`, optional `tenantId`. |
| `POST` | `/v1.0/endpointgroups` | Create endpoint group. Cross-tenant callers supply `TenantId` in the body. |
| `POST` | `/v1.0/endpointgroups/validate` | Validate an endpoint group draft without saving it. Optional query: `tenantId`, `existingId`. |
| `GET` | `/v1.0/endpointgroups/{id}` | Read endpoint group. Optional `tenantId` query. |
| `PUT` | `/v1.0/endpointgroups/{id}` | Update endpoint group. Cross-tenant callers supply `TenantId` in the body. |
| `DELETE` | `/v1.0/endpointgroups/{id}` | Delete endpoint group. Optional `tenantId` query. Also detaches the group from VMRs. |

Endpoint groups are tenant-wide reusable objects. A VMR references them through `EndpointGroupIds`; during save, the server expands the referenced group endpoint IDs into the VMR endpoint inventory so the route remains directly inspectable.

#### Ollama Endpoint Model Management

Auth level: `TenantAdmin`

These routes are available only when the target model runner endpoint has `ApiType=Ollama`. `OllamaCloud` endpoints are rejected with `400` (`Ollama model management (list, pull, delete) is not supported for OllamaCloud endpoints.`), and other types with `400` as well. They call the configured endpoint directly and return upstream status details without creating request-history entries.

| Method | Path | Upstream Ollama API | Notes |
| --- | --- | --- | --- |
| `GET` | `/v1.0/modelrunnerendpoints/{id}/ollama/models` | `GET /api/tags` | Lists local models available on the endpoint. |
| `POST` | `/v1.0/modelrunnerendpoints/{id}/ollama/models/pull` | `POST /api/pull` | Pulls a model with `stream=false`; large downloads should use a larger `TimeoutMs`. |
| `POST` | `/v1.0/modelrunnerendpoints/{id}/ollama/models/delete` | `DELETE /api/delete` | Deletes a local model. Conductor uses a POST control-plane wrapper so the model name can be sent as JSON reliably. |

Pull request:

```json
{
  "Model": "gemma3:4b",
  "Insecure": false,
  "TimeoutMs": 1800000
}
```

Delete request:

```json
{
  "Model": "gemma3:4b",
  "TimeoutMs": 300000
}
```

The dashboard exposes these routes from the `Manage Models` action on Ollama-type model runner endpoints.

### Model Definitions

Auth level: `Authenticated`

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/modeldefinitions` | List definitions. Query: `maxResults`, `continuationToken`, `nameFilter`, `activeFilter`, optional `tenantId`. |
| `POST` | `/v1.0/modeldefinitions` | Create definition. Cross-tenant callers supply `TenantId` in the body. |
| `POST` | `/v1.0/modeldefinitions/validate` | Validate a model-definition draft without saving it. Optional query: `tenantId`, `existingId`. |
| `GET` | `/v1.0/modeldefinitions/{id}` | Read definition. Optional `tenantId` query. |
| `PUT` | `/v1.0/modeldefinitions/{id}` | Update definition. Cross-tenant callers supply `TenantId` in the body. |
| `DELETE` | `/v1.0/modeldefinitions/{id}` | Delete definition. Optional `tenantId` query. Also removes it from referenced VMRs. |

### Model Configurations

Auth level: `Authenticated`

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/modelconfigurations` | List configurations. Query: `maxResults`, `continuationToken`, `nameFilter`, `activeFilter`, optional `tenantId`. |
| `POST` | `/v1.0/modelconfigurations` | Create configuration. Cross-tenant callers supply `TenantId` in the body. |
| `POST` | `/v1.0/modelconfigurations/validate` | Validate a model-configuration draft without saving it. Optional query: `tenantId`, `existingId`. |
| `GET` | `/v1.0/modelconfigurations/{id}` | Read configuration. Optional `tenantId` query. |
| `PUT` | `/v1.0/modelconfigurations/{id}` | Update configuration. Cross-tenant callers supply `TenantId` in the body. |
| `DELETE` | `/v1.0/modelconfigurations/{id}` | Delete configuration. Optional `tenantId` query. Also removes it from referenced VMRs. |

### Load Balancing Policies

Auth level: `Authenticated`

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/loadbalancingpolicies` | List policies. Query: `maxResults`, `continuationToken`, `nameFilter`, `activeFilter`, optional `tenantId`. |
| `POST` | `/v1.0/loadbalancingpolicies` | Create policy. Cross-tenant callers supply `TenantId` in the body. |
| `POST` | `/v1.0/loadbalancingpolicies/validate` | Validate a load-balancing policy draft without saving it. Optional query: `tenantId`, `existingId`. |
| `GET` | `/v1.0/loadbalancingpolicies/{id}` | Read policy. Optional `tenantId` query. |
| `PUT` | `/v1.0/loadbalancingpolicies/{id}` | Update policy. Cross-tenant callers supply `TenantId` in the body. |
| `DELETE` | `/v1.0/loadbalancingpolicies/{id}` | Delete policy. Optional `tenantId` query. Also detaches it from any VMRs that reference it. |
| `GET` | `/v1.0/loadbalancingpolicies/metrics` | Return the live supported metric catalog used by the policy evaluator. |

The `metrics` response shape is:

```json
{
  "Metrics": [
    {
      "Id": "rig.cpu.utilizationPercent",
      "Name": "CPU Utilization",
      "Description": "Current host CPU utilization percentage.",
      "Source": "rigmonitor",
      "ValueType": "Number",
      "SupportsFiltering": true,
      "SupportsRanking": true,
      "RecommendedDirection": "asc",
      "SupportedOperators": [
        "Equal",
        "NotEqual",
        "LessThan",
        "LessThanOrEqual",
        "GreaterThan",
        "GreaterThanOrEqual"
      ]
    }
  ]
}
```

### QoS Profiles

Auth level: `Authenticated`

A QoS profile classifies and queues traffic for a virtual model runner. It is an aggregate: the body
carries scalar fields (`DefaultClass`, `IngressMode`, `IngressDefaultNode`, `TailNode`, `MaxTotalDepth`,
`MaxQueueWaitMs`, `RejectionStatusCode`, `IncludeRetryAfter`, `RetryAfterSeconds`, `Active`) plus the
child collections `Rules`, `Nodes` (each with `Classes`), `Links`, and `IngressRoutes`. The seeded
`Default (FIFO)` profile (`IsDefault: true`) cannot be deleted.

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/qosprofiles` | List profiles. Query: `maxResults`, `continuationToken`, `nameFilter`, `activeFilter`, optional `tenantId`. |
| `POST` | `/v1.0/qosprofiles` | Create profile. Cross-tenant callers supply `TenantId` in the body. |
| `POST` | `/v1.0/qosprofiles/validate` | Compile-validate a profile draft without saving; returns a `ResourceValidationResult`. |
| `GET` | `/v1.0/qosprofiles/classifier-catalog` | Return the available classifier sources, operators, disciplines, and the tenant's traffic classes. |
| `GET` | `/v1.0/qosprofiles/{id}` | Read a fully-assembled profile. Optional `tenantId` query. |
| `PUT` | `/v1.0/qosprofiles/{id}` | Update profile (replaces child rows). |
| `DELETE` | `/v1.0/qosprofiles/{id}` | Delete profile. The default profile returns `400`; referencing VMRs are reassigned to the tenant default. |

### QoS Traffic Classes

Auth level: `Authenticated`

The tenant class catalog. Fields: `Name` (unique per tenant), `Description`, `Tier`
(`Realtime`/`Interactive`/`AgentInteractive`/`BatchTimebound`/`BatchBackground`/`Default`), `IsSystem`.

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/qostrafficclasses` | List classes. Query: `maxResults`, `continuationToken`, `nameFilter`, optional `tenantId`. |
| `POST` | `/v1.0/qostrafficclasses` | Create a traffic class. |
| `GET` | `/v1.0/qostrafficclasses/{id}` | Read a traffic class. |
| `PUT` | `/v1.0/qostrafficclasses/{id}` | Update a traffic class. |
| `DELETE` | `/v1.0/qostrafficclasses/{id}` | Delete a traffic class. |

### QoS Runtime

Auth level: `Authenticated`

Live, read-only QoS state for each virtual model runner: whether its admission scheduler is running,
how much of its capacity is in use, how many requests are waiting, per-class admission statistics,
and the concurrency of its endpoints. Statistics are held in memory and reset when the server
restarts; history keeps one-minute buckets for the last 24 hours.

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/qosruntime` | List a `QosRuntimeSnapshot` for every VMR in scope. Optional `tenantId` query for global administrators. |
| `GET` | `/v1.0/qosruntime/{vmrId}` | Read one VMR's `QosRuntimeSnapshot`. `404` when the VMR is not in scope. |
| `GET` | `/v1.0/qosruntime/{vmrId}/history` | Time-bucketed admission history. Query: `startUtc` (default one hour before `endUtc`), `endUtc` (default now), `interval` (`minute` default, `5minute`, `15minute`, `hour`). Windows longer than 24 hours return `400`. |

`QosRuntimeSnapshot` fields:

| Field | Meaning |
| --- | --- |
| `SchedulerState` | `Running`; `Recovering` (the scheduler faulted and is restarting with backoff); `PassThrough` (no active profile, or the profile failed to compile, so requests are admitted without queueing); `Idle` (no request since server start). |
| `SchedulerFaultCount`, `LastSchedulerError`, `LastSchedulerErrorUtc` | Scheduler faults recovered from since server start, and the most recent one. |
| `Capacity`, `InUse` | Admission capacity (the sum of the endpoints' `MaxParallelRequests`; `0` = unbounded) and permits held by admitted requests. |
| `Waiting` | Requests currently queued. |
| `MaxQueueWaitMs` | The profile's queue wait deadline. |
| `Classes` | Per traffic class: `Waiting`, `Admitted`, `Rejected` (queue full), `TimedOut`, `Aborted` (client disconnected while queued), `EndpointSlotTimeouts`, `AverageWaitMs`, `P95WaitMs` (over the last 512 admissions), `MaxWaitMs`, `LastAdmittedUtc`, `LastRejectedUtc`. |
| `Endpoints` | Per endpoint: `InFlight` (across every VMR that uses it), `MaxParallelRequests`, `IsHealthy`, `Active`. |

`QosRuntimeHistory` returns `Buckets`, one per class per interval that had activity, each with
`TimestampUtc`, `ClassName`, `Admitted`, `Rejected`, `TimedOut`, `Aborted`, `EndpointSlotTimeouts`,
`AverageWaitMs`, `MaxWaitMs`, and `PeakWaiting`.

### Model Access Policies

Auth level: `TenantAdmin`

For a user-facing authoring guide with rollout advice and real-world policy examples, see [ACCESS_POLICIES.md](./ACCESS_POLICIES.md).

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/modelaccesspolicies` | List policies. Query: `maxResults`, `continuationToken`, `nameFilter`, `activeFilter`, optional `tenantId`. |
| `POST` | `/v1.0/modelaccesspolicies` | Create a policy with optional nested rules. Cross-tenant callers supply `TenantId` in the body. |
| `POST` | `/v1.0/modelaccesspolicies/validate` | Validate a policy draft and nested rules without saving it. |
| `GET` | `/v1.0/modelaccesspolicies/{id}` | Read a policy and its rules. Optional `tenantId` query. |
| `PUT` | `/v1.0/modelaccesspolicies/{id}` | Update a policy and replace its nested rules. Cross-tenant callers supply `TenantId` in the body. |
| `DELETE` | `/v1.0/modelaccesspolicies/{id}` | Delete a policy. Optional `tenantId` query. Returns `409 Conflict` if attached to any VMR unless `forceDetach=true` is supplied. |
| `POST` | `/v1.0/modelaccesspolicies/{id}/evaluate` | Evaluate a supplied `ModelAccessEvaluationContext` against a policy. Optional `tenantId` query. |
| `GET` | `/v1.0/modelaccesspolicies/effective` | Evaluate effective access using query parameters. Query: `tenantId`, `credentialId`, `userId`, `vmrId`, `modelDefinitionId`, `modelName`, `action`. |

Create and update validate references to credentials, users, model definitions, and VMRs in the same tenant. Evaluation returns a `ModelAccessEvaluationResult` with `Allowed`, `Decision`, `Mode`, `DefaultSource`, matched policy/rule metadata, `ReasonCode`, `ReasonText`, and `WouldDeny`.

Example evaluation request:

```json
{
  "TenantId": "default",
  "CredentialId": "cred_xxx",
  "UserId": "usr_xxx",
  "VirtualModelRunnerId": "vmr_xxx",
  "ModelAccessPolicyId": "map_xxx",
  "RequestedModel": "gpt-4o-mini",
  "EffectiveModel": "gpt-4o-mini",
  "Action": "Completions",
  "RequestType": "OpenAIChatCompletions",
  "ApiType": "OpenAI"
}
```

Example evaluation response:

```json
{
  "Allowed": true,
  "Decision": "Permit",
  "Mode": "Enforce",
  "PolicyId": "map_xxx",
  "PolicyName": "Production model access",
  "RuleId": "mar_xxx",
  "RuleName": "Finance credential can use chat model",
  "ReasonCode": "MatchedAllowRule",
  "ReasonText": "Matched model access rule 'Finance credential can use chat model'.",
  "WouldDeny": false
}
```

Proxy enforcement occurs after request/model resolution and before endpoint inventory, session affinity, load balancing, and provider calls. Authentication failures return `401`; authenticated model access denials return `403`. In monitor mode, denied decisions are recorded as `WouldDeny=true` while the request continues.

List-models responses are governed by server setting `ModelAccessControl.ListModelsBehavior`: `Filter` removes denied upstream models, `Synthesize` returns a provider-shaped list from allowed active VMR model definitions, and `RawPassThrough` leaves upstream responses unchanged.

Anthropic and TypeSafe lists keep their provider shapes under `Filter` and `Synthesize`:

- `AnthropicListModels`: `{"data":[{"type":"model","id":"claude-opus-5-5","display_name":"claude-opus-5-5","created_at":"2026-11-21T00:00:00Z"}],"has_more":false,"first_id":"claude-opus-5-5","last_id":"claude-opus-5-5"}`. `Filter` keeps the upstream entries that are allowed and recomputes `first_id` and `last_id`; `Synthesize` builds entries from model definition names and creation times.
- `TypeSafeListModels`: `{"object":"list","data":[{"id":"jev-latest","object":"model","owned_by":"conductor"}]}`. `Synthesize` sets `owned_by` to `conductor`.

If the upstream body cannot be parsed, Conductor returns an empty list in the provider's shape and logs a warning.

Label subject/resource rules can match a literal label by `SubjectId` or `ResourceId`, or by selectors such as `{ "label": "finance" }` and `{ "labels": "finance,production" }`. `ModelName` rules can match exact names with `ResourceId`, or text selectors such as `{ "equals": "gpt-4o-mini" }`, `{ "prefix": "gpt-4" }`, and `{ "contains": "70b" }`.

Example policy patterns:

Default deny with a credential allow-list:

```jsonc
{
  "TenantId": "default",
  "Name": "Credential allow-list",
  "DefaultDecision": "Deny",
  "Rules": [
    {
      "Name": "Primary credential can use chat model",
      "Priority": 100,
      "Effect": "Allow",
      "SubjectType": "Credential",
      "SubjectId": "cred_xxx",
      "ResourceType": "ModelDefinition",
      "ResourceId": "md_chat",
      "Actions": ["Completions", "ListModels"],
      "Active": true
    }
  ],
  "Active": true
}
```

Label-based access:

```jsonc
{
  "Name": "Finance label access",
  "DefaultDecision": "Deny",
  "Rules": [
    {
      "Name": "Finance subjects can use finance models",
      "Priority": 100,
      "Effect": "Allow",
      "SubjectType": "CredentialLabel",
      "SubjectSelector": { "label": "finance" },
      "ResourceType": "ModelLabel",
      "ResourceSelector": { "label": "finance" },
      "Actions": ["Completions", "Embeddings", "ListModels"],
      "Active": true
    }
  ]
}
```

Embeddings-only access:

```jsonc
{
  "Name": "Embeddings only",
  "DefaultDecision": "Deny",
  "Rules": [
    {
      "Name": "Allow embeddings model",
      "Priority": 100,
      "Effect": "Allow",
      "SubjectType": "Any",
      "ResourceType": "ModelName",
      "ResourceId": "text-embedding-004",
      "Actions": ["Embeddings", "ListModels"],
      "Active": true
    }
  ]
}
```

List-model filtering uses the same `ListModels` action. Include `ListModels` in allow rules for models that should be visible when `ModelAccessControl.ListModelsBehavior` is `Filter` or `Synthesize`.

For monitor-mode rollout, configure `ModelAccessControl.Enabled=true` and `ModelAccessControl.Mode=Monitor`, attach the policy to selected VMRs, and inspect request history for `ModelAccessWouldDeny=true` before switching to `Enforce`.

### VMR Reservations

Auth level: `TenantAdmin` for create, update, deactivate, and validate. Auth level: `Authenticated` for read, list, and effective-access evaluation.

VMR reservations are tenant-scoped time windows that block VMR admission for every identity except explicitly listed users and credentials. Outside an active reservation or admission drain window, VMR access is unchanged and continues through normal tenant, VMR, request-type, ACL, model access, routing, and endpoint checks.

For an operator and implementation guide, see [MANAGING_RESERVATIONS.md](./MANAGING_RESERVATIONS.md).

The dashboard exposes these routes through the **Reservations** workspace. The table supports refresh, filtering, row-click editing, row-level JSON inspection, create/edit/deactivate workflows, validation, and effective-access evaluation for a candidate user or credential.

Tenant-scoped authenticated callers are resolved to their tenant automatically. System-admin or cross-tenant callers should include `tenantId` in query strings or request bodies when operating on a specific tenant; omitting `tenantId` on list-style routes returns cross-tenant results only for callers authorized to see them.

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/vmrreservations` | List reservations. Query: `tenantId`, `vmrId`, `state`, `subjectType`, `subjectId`, `startsBeforeUtc`, `endsAfterUtc`, `nameFilter`, `activeFilter`, `maxResults`, `continuationToken`. Tenant callers may omit `tenantId`; system admins may omit `tenantId` to list all tenants. |
| `POST` | `/v1.0/vmrreservations` | Create a reservation with nested `Subjects`. Cross-tenant callers supply `TenantId` in the body. |
| `POST` | `/v1.0/vmrreservations/validate` | Validate a reservation draft and participant list without saving it. |
| `GET` | `/v1.0/vmrreservations/{id}` | Read a reservation and its participants. Tenant callers may omit `tenantId`; system admins should pass `tenantId`. |
| `PUT` | `/v1.0/vmrreservations/{id}` | Update a reservation and replace its participant list. |
| `DELETE` | `/v1.0/vmrreservations/{id}` | Soft deactivate a reservation. Tenant callers may omit `tenantId`; system admins should pass `tenantId`. |
| `GET` | `/v1.0/virtualmodelrunners/{id}/reservations` | List reservations scoped to one VMR. Tenant callers may omit `tenantId`; system admins may omit `tenantId` to search all tenants by globally unique VMR id. |
| `GET` | `/v1.0/virtualmodelrunners/{id}/reservation-effective` | Evaluate whether a user or credential would pass the reservation gate. Query: `tenantId`, `userId`, `credentialId`, `atUtc`. System admins should pass `tenantId`; tenant callers may omit it. |

Reservation request shape:

```json
{
  "TenantId": "ten_xxx",
  "VirtualModelRunnerId": "vmr_xxx",
  "Name": "Customer demo window",
  "Description": "Reserved capacity for evaluation team",
  "StartUtc": "2026-06-16T17:00:00Z",
  "EndUtc": "2026-06-16T19:00:00Z",
  "AdmissionDrainLeadMs": 300000,
  "Active": true,
  "Subjects": [
    { "SubjectType": "User", "SubjectId": "usr_xxx" },
    { "SubjectType": "Credential", "SubjectId": "cred_xxx" }
  ]
}
```

During an active reservation, a credential subject admits only that credential. A user subject admits that user and credentials owned by that user when the credential owner can be resolved. Reservation allow decisions do not bypass model access policies or ACLs.

Nonparticipant requests are denied before endpoint inventory, session affinity, load balancing, and upstream provider calls. Denials return:

- `401 ReservationAuthenticationRequired` when a reserved VMR receives an unauthenticated request.
- `403 ReservationDenied` when a nonparticipant calls during the active window.
- `403 ReservationDrainDenied` when a nonparticipant calls during the configured admission drain window.
- `503 ReservationConflict` if multiple active reservations somehow overlap at runtime.

The server writes reservation-denial log messages with tenant, VMR, reservation id, request user, request credential, UTC window, and reason code. Request history and request analytics also persist nullable reservation dimensions: `ReservationGuid`, `ReservationName`, `ReservationDecision`, `ReservationReasonCode`, `ReservationWindowStartUtc`, and `ReservationWindowEndUtc`. Search, summary, and analytics overview routes accept `reservationGuid`, `reservationDecision`, and `reservationReasonCode` filters for reservation-denial investigations.

### Virtual Model Runners

Auth level: `Authenticated`

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/virtualmodelrunners` | List VMRs. Query: `maxResults`, `continuationToken`, `nameFilter`, `activeFilter`, optional `tenantId`. |
| `POST` | `/v1.0/virtualmodelrunners` | Create VMR. Cross-tenant callers supply `TenantId` in the body. `BasePath` must be `/v1.0/api/{name}/`. |
| `POST` | `/v1.0/virtualmodelrunners/validate` | Validate a VMR draft without saving it. Optional query: `tenantId`, `existingId`. |
| `GET` | `/v1.0/virtualmodelrunners/{id}` | Read VMR. Optional `tenantId` query. |
| `PUT` | `/v1.0/virtualmodelrunners/{id}` | Update VMR. Cross-tenant callers supply `TenantId` in the body. `BasePath` must stay `/v1.0/api/{name}/`. |
| `DELETE` | `/v1.0/virtualmodelrunners/{id}` | Delete VMR. Optional `tenantId` query. Deletes the VMR's request history first (entries, analytics events, and detail files), then the VMR, and returns `204`. Before v1.1.0 this failed with `500` once the VMR had request history. |
| `GET` | `/v1.0/virtualmodelrunners/{id}/health` | Get aggregated health for the VMR and its endpoints. Optional `tenantId` query. |
| `GET` | `/v1.0/virtualmodelrunners/{id}/effective` | Return the resolved read-only effective configuration for the VMR. Optional `tenantId` query. |
| `GET` | `/v1.0/virtualmodelrunners/{id}/runtime-stats` | Return in-memory endpoint runtime stats for the VMR. Optional `tenantId` query. |
| `POST` | `/v1.0/virtualmodelrunners/{id}/runtime-stats/reset` | Reset in-memory runtime stats for the VMR or one endpoint. Optional `tenantId` query. Body may include `EndpointId`. |
| `POST` | `/v1.0/virtualmodelrunners/{id}/runtime-backoff/clear` | Clear transient runtime backoff for the VMR or one endpoint. Optional `tenantId` query. Body may include `EndpointId`. |
| `POST` | `/v1.0/virtualmodelrunners/{id}/explain-routing` | Simulate routing for a representative request. Optional `tenantId` query. |
| `POST` | `/v1.0/virtualmodelrunners/{id}/load-model` | Tenant-admin route to resolve VMR targets, then load or verify a model. Optional `tenantId` query. |
| `GET` | `/v1.0/virtualmodelrunners/{id}/keep-warm` | Return keep-warm schedule and last-pass results (`KeepWarmStatus`). Optional `tenantId` query. |
| `POST` | `/v1.0/virtualmodelrunners/{id}/keep-warm/run` | Tenant-admin route to run a keep-warm pass now, regardless of schedule or `Enabled`. Waits for the pass, which can take as long as a cold load. Optional `tenantId` query. |

VMR health response fields include:

- `VirtualModelRunnerId`
- `VirtualModelRunnerName`
- `CheckedUtc`
- `OverallHealthy`
- `HealthyEndpointCount`
- `DrainingEndpointCount`
- `QuarantinedEndpointCount`
- `TotalEndpointCount`
- `ActiveSessionCount`
- `Endpoints`

Validation routes return a `ResourceValidationResult` with `Errors` and `Warnings`. The VMR `effective` response resolves the endpoint inventory, request permissions, the VMR's time-to-first-byte limit (`RequestTimeoutMs`) and, for each endpoint, the limit actually applied (`Endpoints[].RequestTimeout`, with `TimeoutMs`, `Source` of `VirtualModelRunner`, `ModelRunnerEndpoint` or `Both`, and a readable `Description` such as `"60,000 ms (virtual model runner; endpoint Dell GB10 allows 300,000 ms)"`), session-affinity settings, attached policy metadata, model definitions, model configurations, adaptive settings, endpoint groups, and `ModelConfigurationMappings` that the proxy path will use. Runtime stats responses return `EndpointRuntimeStatsCollection` with per-endpoint pending count, completed count, success/error EWMA, latency EWMA, TTFT EWMA, last status/error, consecutive failures, transient backoff state, and recency timestamps. The VMR `explain-routing` response returns a `RoutingDecision` containing a timeline, selected endpoint, selection strategy, endpoint group, adaptive score evidence, session-affinity outcome, policy metadata, mutation summary, and per-candidate evidence.

#### Validation codes for provider types

The `validate` routes return a `ResourceValidationResult`:

```json
{
  "ResourceType": "VirtualModelRunner",
  "IsValid": false,
  "Errors": [
    {
      "Code": "VmrApiTypeNotClientFacing",
      "Field": "ApiType",
      "Message": "API type 'OpenAICompatible' is an endpoint-only type and cannot be used for a virtual model runner. Use one of: Ollama, OpenAI, Gemini, vLLM, Anthropic, TypeSafe."
    }
  ],
  "Warnings": []
}
```

These codes cover endpoint types and decision models. Errors block create, update, and restore; warnings do not.

| Code | Severity | Resource | Condition |
| --- | --- | --- | --- |
| `VmrApiTypeNotClientFacing` | error | VMR | The VMR `ApiType` is `Ollaya`, `OllamaCloud`, or `OpenAICompatible`. Only this error is reported; attached endpoints are not also reported as `EndpointApiTypeMismatch`. |
| `EndpointApiTypeMismatch` | error | VMR | An attached endpoint's type is not accepted by the VMR type (see the compatibility table). The message reads, for example, `Endpoint 'Anthropic' has API type Anthropic, but virtual model runners of type OpenAI accept only endpoints of type OpenAI, OpenAICompatible, vLLM.` |
| `EndpointApiTypeMismatch` | error | Endpoint | An endpoint update changes `ApiType` to a type that an attached VMR does not accept. Reported on field `ApiType`, naming the VMRs. |
| `EndpointMissing` | error | VMR | A `ModelRunnerEndpointIds` entry is empty or not found in the tenant. |
| `ModelDefinitionMissing` | error | VMR | A `ModelDefinitionIds` entry is empty or not found in the tenant. |
| `ModelConfigurationMissing` | error | VMR | A `ModelConfigurationIds` entry is empty or not found in the tenant. |
| `DecisionsDisabledOnDecisionRoute` | error | VMR | A `TypeSafe` VMR has `AllowDecisions=false`. |
| `TypeSafeConfigurationIgnored` | warning | VMR | Model configurations are attached to a `TypeSafe` VMR; they are never applied to decision requests. |
| `DecisionModelNotEnabled` | warning | VMR | A `TypeSafe` VMR has a model definition without `SupportsDecisions`; in strict mode its decision requests get `404`. |
| `AnthropicConfigurationMismatch` | warning | VMR | A configuration on an `Anthropic` VMR sets `RepeatPenalty` or `ContextWindowSize`, which are never sent to Anthropic. |
| `ModelConfigurationSamplingIgnored` | warning | VMR | A configuration on an `Anthropic` VMR sets `Temperature`, `TopP`, or `TopK` while an attached endpoint's effective `anthropic-version` is `Anthropic.SamplingParametersRemovedFromVersion` (`2026-10-21`) or later. |
| `AnthropicApiKeyMissing` | error | Endpoint | An `Anthropic` endpoint has no `ApiKey`. |
| `TypeSafeApiKeyMissing` | error | Endpoint | A `TypeSafe` endpoint has no `ApiKey`. |
| `OllamaCloudApiKeyMissing` | error | Endpoint | An `OllamaCloud` endpoint has no `ApiKey`. |
| `AnthropicVersionInvalid` | error | Endpoint | `AnthropicVersion` is set but is not in `yyyy-MM-dd` format. |
| `AnthropicHealthCheckUnauthenticated` | warning | Endpoint | An `Anthropic` endpoint has health checks enabled with `HealthCheckUseAuth=false`; Anthropic rejects unauthenticated requests, so the endpoint would be reported unhealthy. |
| `HealthCheckBodyRequired` | error | Endpoint | `HealthCheckMethod` is `POST` with no `HealthCheckRequestBody`. |
| `HealthCheckAuthRequiresApiKey` | error | Endpoint | `HealthCheckUseAuth` is `true` but the endpoint has no `ApiKey`. Not reported for `Anthropic`, `TypeSafe`, or `OllamaCloud`, which report their own `...ApiKeyMissing` error instead. |
| `PortRequired` | error | Endpoint | A new `Ollaya` or `OpenAICompatible` endpoint has no `Port`. These types have no default port. Updates that omit `Port` keep the stored port. |
| `OllamaCloudRigMonitorUnsupported` | error | Endpoint | An `OllamaCloud` endpoint has RigMonitor enabled. |

On a `TypeSafe` VMR, the existing rule that at least one of `AllowCompletions`, `AllowEmbeddings`, or `AllowModelManagement` must be on does not apply, because the VMR serves decisions.

### Model loading

Auth level: `TenantAdmin`

Model loading is a management-plane operation. It can consume GPU memory on local runners and can trigger billable upstream calls when an operator explicitly selects a hosted-provider generation or embedding probe.

Model loading calls are not proxied VMR inference requests and are not written to request history. Use the typed response, server logs, and `conductor_model_load_*` Prometheus metrics for audit and troubleshooting.

Routes:

| Method | Path | Notes |
| --- | --- | --- |
| `POST` | `/v1.0/modelrunnerendpoints/{id}/load-model` | Load or verify a model on one concrete endpoint. Direct endpoint loading is allowed even when the endpoint is inactive, so operators can warm before resuming traffic. |
| `POST` | `/v1.0/virtualmodelrunners/{id}/load-model` | Resolve the VMR model and endpoint target set, then load or verify the model. Inactive endpoints are skipped unless `IncludeInactive=true`. |

Request body:

```json
{
  "Model": "gemma3:4b",
  "ModelDefinitionId": null,
  "ProbeKind": "Auto",
  "TargetMode": "SelectedEndpoint",
  "EndpointIds": [],
  "InputText": "conductor warmup",
  "KeepAlive": "30m",
  "TimeoutMs": 300000,
  "MaxRetries": 0,
  "VerifyLoaded": true,
  "IncludeInactive": false,
  "DryRun": false
}
```

Fields:

| Field | Notes |
| --- | --- |
| `Model` | Required for direct endpoint loading. For VMR loading it may be omitted only when exactly one active attached `ModelDefinition` exists. |
| `ModelDefinitionId` | Optional VMR selector. If supplied, `Model` must be empty or match the definition name. |
| `ProbeKind` | `Auto`, `MetadataOnly`, `ChatCompletion`, `Completion`, `Embeddings`, `NativeGenerate`, or `Decision`. `Decision` applies only to `TypeSafe` and `Ollaya` endpoints. |
| `TargetMode` | VMR only: `SelectedEndpoint`, `AllEligibleEndpoints`, `AllConfiguredEndpoints`, or `SpecificEndpointIds`. |
| `EndpointIds` | Required only when `TargetMode=SpecificEndpointIds`; IDs must already be attached to the VMR. |
| `InputText` | Tiny non-sensitive probe text. It may be sent to hosted providers for explicit generation or embedding probes. |
| `KeepAlive` | Ollama retention hint. Other providers report it in `IgnoredFields`. |
| `TimeoutMs` | Per-attempt upstream timeout covering the whole load call, clamped by the server from 1,000 to 1,800,000 ms. Default 300,000. Long values are honored in full (before v0.6.1 every load was cut off at 100 seconds). A cold load also has to fit within the runner's own load timeout, such as Ollama's `OLLAMA_LOAD_TIMEOUT`. |
| `MaxRetries` | Per-endpoint retry count, clamped from 0 to 3. |
| `VerifyLoaded` | Runs provider-specific verification after a probe, such as Ollama `/api/ps` or metadata list checks. Ignored for `TypeSafe`, which has no metadata API. |
| `IncludeInactive` | VMR target selection includes inactive configured endpoints when true. |
| `DryRun` | Returns the planned mechanism and target endpoints without sending upstream traffic. |

Response body:

```json
{
  "Success": true,
  "TenantId": "default",
  "TargetType": "ModelRunnerEndpoint",
  "TargetId": "mre_123",
  "Model": "gemma3:4b",
  "ProbeKind": "Auto",
  "OutcomeCode": "Loaded",
  "Message": "Model load probe completed on 1 of 1 endpoint(s).",
  "DurationMs": 4211,
  "EndpointResults": [
    {
      "EndpointId": "mre_123",
      "EndpointName": "gpu-host-01",
      "ApiType": "Ollama",
      "BaseUrl": "http://gpu-host-01:11434",
      "Success": true,
      "OutcomeCode": "Loaded",
      "ProviderStatusCode": 200,
      "Mechanism": "OllamaGenerate",
      "RequestPath": "/api/generate",
      "DurationMs": 4211,
      "VerifiedLoaded": true,
      "IgnoredFields": []
    }
  ]
}
```

Stable outcome codes include `Loaded`, `AlreadyAvailable`, `Verified`, `VerifiedRemote`, `DryRun`, `Skipped`, `Failed`, `TimedOut`, `UnauthorizedUpstream`, `ModelRequired`, `ModelNotAttached`, `NoEligibleEndpoints`, `UnsupportedApiType`, and `RunnerLoadTimeout`.

`TimedOut` means Conductor's `TimeoutMs` expired. `RunnerLoadTimeout` means the model runner itself gave up loading the model, for example Ollama's `timed out waiting for llama-server to start` after `OLLAMA_LOAD_TIMEOUT` (default 5 minutes). Raise the runner's load timeout or use a smaller model; raising Conductor's `TimeoutMs` alone does not help.

To keep a large model warm continuously, enable [Keep warm](#keep-warm) on the VMR. For a one-off warm-up, call `load-model` with a long `KeepAlive` (for example `"KeepAlive": "24h"`) and a `TimeoutMs` that covers the cold load.

Provider behavior:

| Provider | `Auto` behavior | Other probe kinds | Result semantics |
| --- | --- | --- | --- |
| Ollama | `POST /api/generate` with minimal output and optional `keep_alive`; embeddings use `/api/embed`. | All except `Decision`. | `Loaded` or `AlreadyAvailable` when `/api/ps` confirms residency. Missing models fail; Conductor does not pull models. |
| OllamaCloud | Same native generation probe as Ollama. Billable. | All except `Decision`. `KeepAlive` is reported in `IgnoredFields`. | `VerifiedRemote`; no `/api/ps` residency check. |
| vLLM | `GET /v1/models` metadata verification unless an explicit probe is requested. | `ChatCompletion`, `Completion`, `Embeddings`, `MetadataOnly`. | `Verified` when the model is served. Explicit probes can warm tokenization or graph paths, but do not load arbitrary new weights. |
| OpenAI | `GET /v1/models` metadata verification unless an explicit probe is requested. | `ChatCompletion`, `Completion`, `Embeddings`, `MetadataOnly`. Generation and embedding probes may be billable. | `VerifiedRemote`; hosted OpenAI has no host-local load primitive. |
| OpenAICompatible | `GET /v1/models` metadata verification unless an explicit probe is requested. | `ChatCompletion`, `Completion`, `Embeddings`, `MetadataOnly`. Not flagged as billable. | `Verified`. |
| Gemini | `GET /v1beta/models` metadata verification unless an explicit probe is requested. | Generation and embedding probes may be billable. | `VerifiedRemote`; hosted Gemini has no host-local load primitive. |
| Anthropic | `GET /v1/models/{id}` (also used for `MetadataOnly`). | `ChatCompletion` sends `POST /v1/messages` with `max_tokens: 1`, which is billable. Other kinds report `UnsupportedApiType`. | `VerifiedRemote`. |
| TypeSafe | One-question `Decision` probe: `POST /v1/systemone` with the model and a `ping` state. Billable. | `Decision`. `MetadataOnly` and the other kinds report `UnsupportedApiType`, because hosted TypeSafe has no model metadata API. | `VerifiedRemote`. |
| Ollaya | `GET /v1/models` (also used for `MetadataOnly`). | `Decision` sends the one-question probe. Other kinds report `UnsupportedApiType`. | `Verified`. |

When no model is given for the decision probe, `TypeSafe.DefaultModel` (`jev-latest`) is used. Example of a verified Anthropic endpoint:

```json
{
  "EndpointId": "mre_anthropic",
  "ApiType": "Anthropic",
  "Success": true,
  "OutcomeCode": "VerifiedRemote",
  "ProviderStatusCode": 200,
  "Mechanism": "AnthropicGetModel",
  "RequestPath": "/v1/models/claude-opus-5-5",
  "VerifiedLoaded": false,
  "IgnoredFields": []
}
```

### Keep warm

A VMR with `KeepWarm.Enabled` keeps its models loaded on its eligible Ollama endpoints so clients do not wait
for a cold load:

- Every `KeepWarm.IntervalMs`, Conductor checks each model on each eligible endpoint (active, healthy, `Normal`
  service state) with Ollama `/api/ps`. A resident model is reported as `AlreadyAvailable` and nothing is loaded.
- A model that is not resident is loaded with `/api/generate`, `keep_alive` set to `KeepWarm.KeepAlive`, and
  `KeepWarm.TimeoutMs` as the load timeout.
- **A warm-up load takes one of the endpoint's `MaxParallelRequests` slots** for its duration, so client requests
  queue behind it exactly as they would behind another request. If no slot is free, the endpoint is reported as
  `Skipped` and retried at the next interval.
- Passes run one at a time across the server, so warm-up loads never stack up on one GPU.
- `KeepWarm.Models` lists model names; when empty, every active model definition attached to the VMR is used.
- Non-Ollama endpoints are skipped. The reservation gate does not apply, since keep-warm serves no client.
- Validation warns when keep-warm has no models, when no Ollama endpoint is attached, and when `KeepAlive` is not
  longer than `IntervalMs` (the runner could unload the model between checks).
- Each warm-up load must fit within the runner's own load timeout (Ollama `OLLAMA_LOAD_TIMEOUT`, default 5
  minutes). A runner-side timeout is reported as `RunnerLoadTimeout`.

`GET /v1.0/virtualmodelrunners/{id}/keep-warm` returns:

```json
{
  "VirtualModelRunnerId": "vmr_123",
  "VirtualModelRunnerName": "gpu-chat",
  "Enabled": true,
  "Running": false,
  "IntervalMs": 300000,
  "Models": ["qwen3.5:122b"],
  "LastRunStartedUtc": "2026-10-22T17:06:44Z",
  "LastRunCompletedUtc": "2026-10-22T17:06:48Z",
  "NextRunUtc": "2026-10-22T17:11:48Z",
  "LastRunSucceeded": true,
  "LastResults": [ /* one ModelLoadResponse per model, with per-endpoint OutcomeCode */ ]
}
```

`LastError` is present only when something failed. `LastRunSucceeded` is false only when an attempted endpoint failed. `Skipped` endpoints are listed in
`LastResults` but are not failures. Status is held in memory and resets when the server restarts; the first pass
after startup runs within one tick (15 seconds).

### Backup and restore

Auth level: `GlobalAdmin`

Both global admin users and system administrators can use these routes.

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/backup` | Export all configuration data into a `BackupPackage`. |
| `POST` | `/v1.0/backup/validate` | Validate a backup package without applying it. Request body is a `BackupPackage`. Uses the same shared validators as create, update, and restore flows. |
| `POST` | `/v1.0/backup/restore` | Restore from a package. Request body is a `RestoreRequest`. |

Backup package shape:

```jsonc
{
  "SchemaVersion": "1.4",
  "CreatedUtc": "2026-05-18T12:00:00Z",
  "SourceInstance": "host-name",
  "CreatedBy": "admin@example.com",
  "Tenants": [],
  "Users": [],
  "Credentials": [],
  "ModelDefinitions": [],
  "ModelConfigurations": [],
  "ModelRunnerEndpoints": [],
  "EndpointGroups": [],
  "VirtualModelRunners": [],
  "VirtualModelRunnerReservations": [],
  "LoadBalancingPolicies": [],
  "ModelAccessPolicies": [],
  "ModelAccessRules": [],
  "Administrators": []
}
```

Backups contain the real, unmasked endpoint `ApiKey` values, so treat backup files as sensitive. Restore runs the same validation as create and update, including the VMR type rules (`VmrApiTypeNotClientFacing`, `EndpointApiTypeMismatch`).

Backups include endpoint groups, VMR reservations, and nested reservation subjects. Validation checks endpoint group endpoint membership plus reservation tenant, VMR, user, credential, subject, and overlap rules before restore; restore uses the same `Skip`, `Overwrite`, or `Fail` conflict mode as the other configuration entities.

Restore request shape:

```jsonc
{
  "Package": {},
  "Options": {
    "ConflictResolution": "Skip",      // Skip, Overwrite, Fail
    "RestoreAdministrators": false,
    "RestoreCredentials": true,
    "TenantFilter": []
  }
}
```

Validation response shape:

```jsonc
{
  "IsValid": true,
  "Errors": [],
  "Conflicts": [],
  "Summary": {
    "TenantCount": 0,
    "UserCount": 0,
    "CredentialCount": 0,
    "ModelDefinitionCount": 0,
    "ModelConfigurationCount": 0,
    "ModelRunnerEndpointCount": 0,
    "EndpointGroupCount": 0,
    "VirtualModelRunnerCount": 0,
    "VirtualModelRunnerReservationCount": 0,
    "AdministratorCount": 0,
    "LoadBalancingPolicyCount": 0,
    "ModelAccessPolicyCount": 0,
    "ModelAccessRuleCount": 0
  }
}
```

Restore response shape:

```jsonc
{
  "Success": true,
  "Summary": {
    "Tenants": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "Users": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "Credentials": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "ModelDefinitions": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "ModelConfigurations": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "ModelRunnerEndpoints": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "EndpointGroups": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "VirtualModelRunners": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "VirtualModelRunnerReservations": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "Administrators": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "LoadBalancingPolicies": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "ModelAccessPolicies": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 },
    "ModelAccessRules": { "Created": 0, "Updated": 0, "Skipped": 0, "Failed": 0 }
  },
  "Warnings": []
}
```

### Request history

Auth level: `Authenticated`

Request history routes are registered only when request history is enabled in server settings. When it is disabled, `/v1.0/requesthistory/summary`, `/v1.0/requesthistory/analytics/overview`, and `/v1.0/analytics/*` aggregate routes remain available and return empty payloads.

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/requesthistory/analytics/overview` | Chart-ready aggregate analytics. Query: `tenantId`, `range`, `startUtc`, `endUtc`, `bucketSeconds`, `limit`, `vmrGuid`, `endpointGuid`, `providerName`, `modelName`, `modelAccessPolicyGuid`, `modelAccessRuleGuid`, `modelAccessDecision`, `modelAccessWouldDeny`, `reservationGuid`, `reservationDecision`, `reservationReasonCode`, `stageKind`, `statusClass`. |
| `GET` | `/v1.0/requesthistory/summary` | Aggregated time buckets. Query: `tenantId`, `vmrGuid`, `endpointGuid`, `requestorUserGuid`, `credentialGuid`, `loadBalancingPolicyGuid`, `modelAccessPolicyGuid`, `modelAccessRuleGuid`, `modelAccessDecision`, `modelAccessWouldDeny`, `modelName`, `mutationSummary`, `denialReasonCode`, `reservationGuid`, `reservationDecision`, `reservationReasonCode`, `sessionAffinityOutcome`, `statusClass`, `sourceIp`, `httpStatus`, `startUtc`, `endUtc`, `interval`. |
| `GET` | `/v1.0/requesthistory` | Search entries. Query: `tenantId`, `vmrGuid`, `endpointGuid`, `requestorUserGuid`, `credentialGuid`, `loadBalancingPolicyGuid`, `modelAccessPolicyGuid`, `modelAccessRuleGuid`, `modelAccessDecision`, `modelAccessWouldDeny`, `modelName`, `mutationSummary`, `denialReasonCode`, `reservationGuid`, `reservationDecision`, `reservationReasonCode`, `sessionAffinityOutcome`, `statusClass`, `sourceIp`, `httpStatus`, `createdAfterUtc`, `createdBeforeUtc`, `page`, `pageSize`. |
| `GET` | `/v1.0/requesthistory/{id}` | Read entry metadata. Query: optional `tenantId` for cross-tenant callers. |
| `GET` | `/v1.0/requesthistory/{id}/detail` | Read full request/response detail. Query: optional `tenantId`. |
| `GET` | `/v1.0/requesthistory/{id}/analytics` | Read normalized analytics events for one request history entry. Query: optional `tenantId`. |
| `DELETE` | `/v1.0/requesthistory/{id}` | Delete one entry. Query: optional `tenantId`. |
| `POST` | `/v1.0/requesthistory/delete` | Delete selected entries by ID. Body: `{ "Ids": ["req_..."] }`. Query: optional `tenantId`. |
| `DELETE` | `/v1.0/requesthistory/bulk` | Bulk delete by filter. Query: `tenantId`, `vmrGuid`, `endpointGuid`, `requestorUserGuid`, `credentialGuid`, `loadBalancingPolicyGuid`, `modelName`, `mutationSummary`, `denialReasonCode`, `reservationGuid`, `reservationDecision`, `reservationReasonCode`, `sessionAffinityOutcome`, `statusClass`, `sourceIp`, `httpStatus`, `createdAfterUtc`, `createdBeforeUtc`. |

Summary interval values:

- `minute`
- `15minute`
- `hour`
- `6hour`
- `day`

Search response shape:

```jsonc
{
  "Data": [],
  "Page": 1,
  "PageSize": 10,
  "TotalCount": 0,
  "TotalPages": 0
}
```

Selected delete response shape:

```jsonc
{
  "DeletedCount": 2
}
```

Summary response shape:

```jsonc
{
  "Data": [
    {
      "TimestampUtc": "2026-05-18T12:00:00Z",
      "SuccessCount": 120,
      "FailureCount": 3,
      "TotalCount": 123
    }
  ],
  "StartUtc": "2026-05-18T11:00:00Z",
  "EndUtc": "2026-05-18T12:00:00Z",
  "Interval": "hour",
  "TotalSuccess": 120,
  "TotalFailure": 3,
  "StatusClassCounts": {
    "2xx": 120,
    "5xx": 3
  },
  "DenialReasonCounts": {
    "AllEndpointsAtCapacity": 2,
    "PolicyRejected": 1
  },
  "SessionAffinityOutcomeCounts": {
    "Hit": 40,
    "Miss": 83
  },
  "TotalRequests": 123
}
```

Analytics overview response shape:

```jsonc
{
  "StartUtc": "2026-06-05T00:00:00Z",
  "EndUtc": "2026-06-06T00:00:00Z",
  "BucketSeconds": 900,
  "TotalRequests": 123,
  "SuccessCount": 120,
  "FailureCount": 3,
  "AnalyticsCapturedCount": 118,
  "AnalyticsCoveragePercent": 95.93,
  "ReservationDeniedCount": 2,
  "ReservationDenialCounts": {
    "vmrr_xxx": 2
  },
  "AverageDurationMs": 842.4,
  "P50DurationMs": 600,
  "P95DurationMs": 1900,
  "P99DurationMs": 3200,
  "TotalTokens": 456789,
  "AverageTokensPerSecond": 42.5,
  "TimeSeries": [],
  "StageBreakdown": [],
  "EndpointSummaries": [],
  "SlowestRequests": []
}
```

Analytics stage events use stable `StageKind` values such as `routing`, `capacity_wait`, `upstream_headers`, `first_token_wait`, `generation`, `completion`, `provider_load`, `provider_prompt_eval`, and `provider_generation`. Provider-native timings are best-effort and missing values are returned as `null`, not zero.

Request history entry fields include:

- `Id`
- `TenantGuid`
- `VirtualModelRunnerGuid`
- `VirtualModelRunnerName`
- `RequestorUserGuid`
- `RequestorUserEmail`
- `CredentialGuid`
- `CredentialName`
- `LoadBalancingPolicyGuid`
- `LoadBalancingPolicyName`
- `ModelAccessPolicyGuid`
- `ModelAccessPolicyName`
- `ModelAccessRuleGuid`
- `ModelAccessRuleName`
- `ModelAccessDecision`
- `ModelAccessWouldDeny`
- `ModelEndpointGuid`
- `ModelEndpointName`
- `ModelEndpointUrl`
- `ModelDefinitionGuid`
- `ModelDefinitionName`
- `ModelConfigurationGuid`
- `RequestedModel`
- `EffectiveModel`
- `RequestType`
- `RoutingOutcomeCode`
- `DenialReasonCode`
- `DenialReason`
- `ReservationGuid`
- `ReservationName`
- `ReservationDecision`
- `ReservationReasonCode`
- `ReservationWindowStartUtc`
- `ReservationWindowEndUtc`
- `SessionAffinityOutcome`
- `MutationSummary`
- `ExplanationSummary`
- `RequestBodyRetained`
- `RequestBodyRedacted`
- `RequestHeadersRedacted`
- `ResponseBodyRetained`
- `ResponseBodyRedacted`
- `ResponseHeadersRedacted`
- `RequestorSourceIp`
- `HttpMethod`
- `HttpUrl`
- `RequestBodyLength`
- `ResponseBodyLength`
- `HttpStatus`
- `FirstTokenTimeMs`
- `ResponseTimeMs`
- `TraceId`
- `ProviderRequestId`
- `ProviderName`
- `PromptTokens`
- `CompletionTokens`
- `TotalTokens`
- `CacheCreationInputTokens` (Anthropic `cache_creation_input_tokens`; `null` when not reported)
- `CacheReadInputTokens` (Anthropic `cache_read_input_tokens`; `null` when not reported)
- `DecisionQuestionCount` (questions in a TypeSafe decision request; `null` for other request types)
- `TokensPerSecondOverall`
- `TokensPerSecondGeneration`
- `AnalyticsCaptured`
- `AnalyticsVersion`
- `DominantStageKind`
- `DominantStageDurationMs`
- `AnalyticsFailureCode`
- `ObjectKey`
- `RequestTransferType`
- `ResponseTransferType`
- `CreatedUtc`
- `CompletedUtc`

Detail responses extend the entry with:

- `RequestHeaders`
- `RequestBody`
- `RequestBodyTruncated`
- `ResponseHeaders`
- `ResponseBody`
- `ResponseBodyTruncated`
- `RoutingDecision`

Usage is parsed by the routed endpoint's configured `ApiType`. For `Anthropic`, `PromptTokens` is `usage.input_tokens`, `CompletionTokens` is `usage.output_tokens`, and `TotalTokens` is their sum; the cache counts are stored separately and are not added to the total. Streaming responses take input tokens from `message_start` and output tokens from the last `message_delta`. `ProviderRequestId` comes from the `request-id` response header, then from the message `id`. For `TypeSafe` and `Ollaya`, tokens come from the decision response's `usage` block.

If request or response bodies have aged past `BodyRetentionDays`, detail records remain readable but the body content is scrubbed while the searchable routing and latency metadata stays available until `MetadataRetentionDays` expires.

### Analytics workspace

Auth level: `TenantAdmin` or `SystemAdmin`

The Analytics workspace API is the dashboard-oriented reporting surface for TTFT, token usage, estimate-only cost, user/model/endpoint breakdowns, and failed-request-type counts. It is separate from `/v1.0/requesthistory/analytics/*`, which exposes trace-linked per-request timing stages. See [ADR 0002](./docs/adr/0002-analytics-workspace.md) for the accepted first-release design.

System administrators can query globally or pass `tenantId` to restrict results to one tenant. Tenant administrators and other tenant-scoped callers are forced into their authenticated tenant scope even if they pass a different `tenantId`. First-release analytics data is bounded to the last 30 days.

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/analytics/catalog` | Supported metrics, dimensions, named ranges, granularities, retention, and unavailable future export formats. |
| `POST` | `/v1.0/analytics/query` | General analytics query. Body: `AnalyticsQueryRequest`. |
| `POST` | `/v1.0/analytics/buckets` | Aggregate-only time-bucket query computed in the database (single `GROUP BY` per request). Body: `AnalyticsQueryRequest`. See below. |
| `GET` | `/v1.0/analytics/reports` | List saved reports. Query: `tenantId`, `maxResults`, `continuationToken`, `nameFilter`, `ownerUserId`. |
| `POST` | `/v1.0/analytics/reports` | Create saved report. Body: `AnalyticsSavedReport`. |
| `GET` | `/v1.0/analytics/reports/{id}` | Read saved report. Query: optional `tenantId` for system administrators. |
| `PUT` | `/v1.0/analytics/reports/{id}` | Update saved report. Body: `AnalyticsSavedReport`. |
| `DELETE` | `/v1.0/analytics/reports/{id}` | Delete saved report. Query: optional `tenantId` for system administrators. |
| `GET` | `/v1.0/analytics/summary` | Convenience summary query. |
| `GET` | `/v1.0/analytics/timeseries` | Convenience time-series query. |
| `GET` | `/v1.0/analytics/ttft` | TTFT-focused query; defaults to grouping by user. |
| `GET` | `/v1.0/analytics/tokens` | Token-usage query; defaults to grouping by effective model. |
| `GET` | `/v1.0/analytics/costs` | Estimate-only cost query; defaults to grouping by user. |
| `GET` | `/v1.0/analytics/users` | User-oriented usage query. |
| `GET` | `/v1.0/analytics/access` | Access/reliability query for success, failure, denied, and rate-limited counts. |

`POST /v1.0/analytics/buckets` takes the same body, tenant scoping and filters as `POST /v1.0/analytics/query`, and returns the same `AnalyticsQueryResult` shape. The difference is that the database computes `TimeSeries` and the summary totals (`TotalRequests`, the successful, failed, denied, reservation-denied and rate-limited counts, `AverageTimeToFirstTokenMs`, prompt/completion/total token sums, `UnknownTokenUsageCount` and `EstimatedCost`) with one `GROUP BY` time-bucket query. No raw rows are loaded. `Limit` is ignored, so busy ranges are never truncated. `TimeSeries` contains every bucket from the start (floored to `BucketSeconds`) to the end, including empty buckets. Percentile fields (`P50`/`P95`/`P99TimeToFirstTokenMs`) are `null`, and `Groups` and `ReservationDenialCounts` are empty. A request that names a percentile metric (`latency.ttft.p50`/`p90`/`p95`/`p99`) or a `GroupBy` dimension returns `400`. Use `/v1.0/analytics/query` for those. The dashboard Heatmap tab uses this route.

The raw `/v1.0/analytics/query` path reads at most `Limit` of the newest matching rows (default 10000, maximum 50000) in a single query, with no `COUNT(*)` and no `OFFSET` paging.

Analytics routes resolve to `RequestTypeEnum.ReadAnalytics`. System administrators can query global scope and may filter to a tenant with `tenantId`. Tenant administrators and tenant users granted `analytics.read` are forced into their authenticated tenant scope. Grant first-release dedicated Analytics access by adding the `analytics.read` user label, or by setting a user tag such as `analytics.read=true` or `permissions=analytics.read`.

GET query parameters:

| Parameter | Type | Notes |
| --- | --- | --- |
| `tenantId` | string | Optional tenant filter for system administrators only. |
| `range` | string | `lastHour`, `lastDay`, `lastWeek`, `lastMonth`, or `custom`. Default `lastDay`. |
| `startUtc` | string | Custom start timestamp, UTC ISO 8601. Used with `endUtc`; clamped to the 30-day retained window. |
| `endUtc` | string | Custom end timestamp, UTC ISO 8601. |
| `bucketSeconds` | integer | Bucket size. Common values: `60`, `900`, `3600`, `21600`, `86400`. |
| `timezone` | string | Display timezone hint. Aggregation remains UTC in the first release. |
| `limit` | integer | Maximum raw request-history rows to scan. Server caps the value. |
| `tokenUnitCost` | decimal | Optional per-token unit cost used for estimate-only cost. GET parsing ignores invalid or negative values; POST query validation rejects negative values. |
| `costCurrency` | string | Optional display label such as `USD`, `EUR`, or `estimate`. |
| `groupBy` | string | One dimension: `TenantId`, `RequestedModel`, `EffectiveModel`, `ModelDefinitionId`, `ModelRunnerEndpointId`, `VirtualModelRunnerId`, `RequestorUserId`, `CredentialId`, `ProviderName`, `ReservationGuid`, `ReservationName`, `ReservationDecision`, or `ReservationReasonCode`. |
| `vmrGuid` | string | Filter by Virtual Model Runner ID. CSV values are accepted. |
| `endpointGuid` | string | Filter by model runner endpoint ID. CSV values are accepted. |
| `modelName` | string | Filter by requested, effective, or model-definition name. CSV values are accepted. |
| `requestorUserGuid` / `userId` | string | Filter by user ID. CSV values are accepted. |
| `credentialGuid` / `credentialId` | string | Filter by credential ID. CSV values are accepted. |
| `providerName` | string | Filter by provider family/name. CSV values are accepted. |
| `reservationGuid` / `reservationId` | string | Filter by VMR reservation ID. CSV values are accepted. |
| `reservationDecision` | string | Filter by reservation gate decision, such as `Allowed`, `Denied`, `NoReservation`, or `Conflict`. CSV values are accepted. |
| `reservationReasonCode` | string | Filter by reservation reason, such as `ReservationDenied`, `ReservationDrainDenied`, `ReservationAuthenticationRequired`, or `ReservationConflict`. CSV values are accepted. |
| `statusClass` | string | Filter by HTTP status class such as `2xx`, `4xx`, or `5xx`. CSV values are accepted. |
| `stageKind` | string | Filter by normalized dominant stage kind where request analytics capture is available, such as `routing`, `first_token_wait`, `generation`, `completion`, or `denial`. |
| `modelAccessWouldDeny` | boolean | Filter model-access monitor-mode would-deny rows. |
| `successfulCompletionsOnly` | boolean | Usage-style metrics use successful completions by default. |

`AnalyticsQueryRequest` shape:

```jsonc
{
  "TenantId": "tenant_123",
  "Range": "lastDay",
  "StartUtc": null,
  "EndUtc": null,
  "BucketSeconds": 3600,
  "Timezone": "UTC",
  "TokenUnitCost": 0.00001,
  "CostCurrency": "USD",
  "Metrics": [
    "latency.ttft.avg",
    "tokens.total",
    "cost.estimated"
  ],
  "GroupBy": [
    "RequestorUserId"
  ],
  "Filters": {
    "VirtualModelRunnerIds": [
      "vmr_123"
    ],
    "ModelRunnerEndpointIds": [],
    "ModelNames": [],
    "RequestorUserIds": [],
    "CredentialIds": [],
    "ProviderNames": [],
    "ReservationIds": [],
    "ReservationDecisions": [],
    "ReservationReasonCodes": [],
    "StatusClasses": [],
    "StageKinds": [],
    "ModelAccessWouldDeny": null,
    "SuccessfulCompletionsOnly": true
  },
  "Limit": 10000,
  "ContinuationToken": null
}
```

`AnalyticsQueryResult` shape:

```jsonc
{
  "TenantId": "tenant_123",
  "IsGlobalScope": false,
  "StartUtc": "2026-06-13T00:00:00Z",
  "EndUtc": "2026-06-14T00:00:00Z",
  "BucketSeconds": 3600,
  "RetentionDays": 30,
  "TotalRequests": 120,
  "SuccessfulCompletionCount": 118,
  "FailedRequestCount": 2,
  "DeniedRequestCount": 1,
  "ReservationDeniedCount": 1,
  "ReservationDenialCounts": {
    "vmrr_123": 1
  },
  "RateLimitedRequestCount": 1,
  "AverageTimeToFirstTokenMs": 214.5,
  "P50TimeToFirstTokenMs": 180,
  "P95TimeToFirstTokenMs": 490,
  "P99TimeToFirstTokenMs": 850,
  "PromptTokens": 240000,
  "CompletionTokens": 62000,
  "TotalTokens": 302000,
  // CachedTokens and MultimodalTokens appear only when the provider reported them
  "UnknownTokenUsageCount": 3,
  "TokenUnitCost": 0.00001,
  "CostCurrency": "USD",
  "EstimatedCost": 3.02,
  "TimeSeries": [
    {
      "TimestampUtc": "2026-06-13T12:00:00Z",
      "RequestCount": 20,
      "SuccessfulCompletionCount": 19,
      "FailedRequestCount": 1,
      "DeniedRequestCount": 0,
      "RateLimitedRequestCount": 1,
      "AverageTimeToFirstTokenMs": 230.0,
      "PromptTokens": 42000,
      "CompletionTokens": 12000,
      "TotalTokens": 54000,
      "UnknownTokenUsageCount": 0,
      "EstimatedCost": 0.54
    }
  ],
  "Groups": [
    {
      "Dimension": "RequestorUserId",
      "Value": "usr_123",
      "Label": "operator@example.com",
      "RequestCount": 20,
      "SuccessfulCompletionCount": 19,
      "FailedRequestCount": 1,
      "DeniedRequestCount": 0,
      "RateLimitedRequestCount": 1,
      "AverageTimeToFirstTokenMs": 230.0,
      "P95TimeToFirstTokenMs": 490,
      "TotalTokens": 54000,
      "UnknownTokenUsageCount": 0,
      "TimeToFirstTokenCoveragePercent": 100.0,
      "EstimatedCost": 0.54,
      "LastSeenUtc": "2026-06-13T12:57:00Z"
    }
  ]
}
```

Cost is estimate-only: Conductor multiplies successful reported token usage by the caller-supplied `tokenUnitCost`. It does not model provider price books, cached-token discounts, multimodal pricing, account credits, taxes, currency conversion, or provider invoice rounding. Missing provider usage is reported through `UnknownTokenUsageCount`, not treated as zero. Cached and multimodal token fields are nullable until provider parsers persist those categories. Grouped summaries include failure, denial, rate-limit, unknown-token, TTFT coverage, and last-seen fields so dashboards can answer user and credential breakdown questions without separate request-history reads.

`AnalyticsSavedReport` shape:

```jsonc
{
  "Id": "asr_123",
  "TenantId": "tenant_123",
  "OwnerUserId": "usr_123",
  "Name": "Daily user cost",
  "Description": "Estimate user token cost over the last day.",
  "Scope": "Tenant",
  "Query": {
    "Range": "lastDay",
    "BucketSeconds": 3600,
    "TokenUnitCost": 0.00001,
    "CostCurrency": "USD",
    "GroupBy": [
      "RequestorUserId"
    ],
    "Filters": {
      "RequestorUserIds": [
        "usr_123"
      ],
      "SuccessfulCompletionsOnly": true
    },
    "Limit": 10000
  },
  "DisplayState": {
    "workspace": "Analytics",
    "chart": "VolumeAndTtft"
  },
  "Labels": [
    "analytics"
  ],
  "Tags": {
    "range": "lastDay"
  },
  "CreatedUtc": "2026-06-14T10:00:00Z",
  "LastUpdateUtc": "2026-06-14T10:00:00Z"
}
```

Saved reports can be global (`TenantId` null, system-admin scope) or tenant-scoped. Tenant administrators cannot create or load reports outside their authenticated tenant. Saved reports store query and display-state definitions only; they do not schedule execution or snapshot historical results.

Export endpoints are not included in the first route slice. The catalog returns export formats as unavailable until those APIs are implemented.

### Observability

Auth level: `Authenticated`

| Method | Path | Notes |
| --- | --- | --- |
| `GET` | `/v1.0/observability/metrics` | Prometheus text exposition for low-cardinality operational metrics. |
| `GET` | `/v1.0/observability/metrics/summary` | JSON snapshot of counters and latency summaries grouped overall and by VMR. |

The export includes counters and histograms such as `conductor_requests_total`, `conductor_denials_total`, `conductor_policy_fallbacks_total`, `conductor_session_affinity_total`, `conductor_saturation_denials_total`, `conductor_telemetry_freshness_failures_total`, `conductor_route_decision_duration_ms`, `conductor_total_duration_ms`, and `conductor_first_token_time_ms`.

## Proxied Virtual Model Runner APIs

These are not fixed management routes. They are mounted dynamically under each VMR's `BasePath`.

If a VMR has:

```text
/v1.0/api/my-vmr/
```

then the proxy surface begins there.

Proxied requests need a Conductor credential (see [Authentication](#authentication)), except the health probe on the base URL. On `Anthropic` VMRs the credential may also be sent in `x-api-key`.

A credential can call only VMRs in its own tenant. A credential from another tenant gets `403` with `X-Conductor-Error-Code: CredentialTenantMismatch` (`permission_error` on `Anthropic` VMRs), whether or not model access control is enabled. The rule includes global admin users, who need a credential in the VMR's tenant. System administrator API keys have no tenant and are not checked. Before v1.1.0 the tenant check ran only when model access control was enabled.

Conductor's upstream HTTP clients never store or send cookies, so a `Set-Cookie` from an upstream is not replayed on later requests. `cookie` and `set-cookie` are always redacted in request history.

### Request classification by VMR type

Every request is classified by the VMR's configured `ApiType`. Conductor never infers the API from the path, hostname, or response. Each type has one path namespace, relative to the VMR base path:

| VMR type | Namespace | Classified routes (request type) | Inside the namespace, not classified | Outside the namespace |
| --- | --- | --- | --- | --- |
| `Ollama` | `/api/` | `/api/generate`, `/api/chat`, `/api/tags`, `/api/embed`, `/api/embeddings`, `/api/pull`, `/api/delete`, `/api/ps`, `/api/show` | forwarded as `Unknown` | `404` |
| `OpenAI`, `vLLM` | `/v1/` | `/v1/chat/completions`, `/v1/completions`, `/v1/models`, `/v1/embeddings` | forwarded as `Unknown` | `404` |
| `Gemini` | `/v1beta/` | `/v1beta/models`, `/v1beta/models/{model}:generateContent`, `:streamGenerateContent`, `:embedContent` | forwarded as `Unknown` | `404` |
| `Anthropic` | `/v1/` | `POST /v1/messages` (`AnthropicMessages`), `POST /v1/messages/count_tokens` (`AnthropicCountTokens`), `GET /v1/models` (`AnthropicListModels`), `GET /v1/models/{id}` (`AnthropicGetModel`) | `/v1/messages/batches*` and `/v1/files*` return `404` `not_found_error`; other paths are forwarded as `Unknown` | `404` |
| `TypeSafe` | `/v1/` | `POST /v1/systemone` (`TypeSafeDecide`), `GET /v1/models` (`TypeSafeListModels`) | forwarded as `Unknown` | `404` |

A request outside the namespace is answered with `404` and is never forwarded. The message names the namespace:

```json
{
  "Error": "The path '/v1/chat/completions' is outside the '/api/' namespace of this Ollama virtual model runner.",
  "StatusCode": 404,
  "Code": "NotFound",
  "Timestamp": "2026-11-21T12:00:00Z"
}
```

The response carries `X-Conductor-Error-Code: OutsideApiNamespace`, and the unsupported Batches and Files routes on `Anthropic` VMRs carry `X-Conductor-Error-Code: UnsupportedRoute`. On an `Anthropic` VMR both use the Anthropic error shape.

A path that contains a `.` or `..` segment, a backslash, or a percent-encoded `.`, `/`, or `\` (`%2e`, `%2f`, `%5c`, including double-encoded forms such as `%252e`) returns `404` with `X-Conductor-Error-Code: UnsafePath` and the message `The path contains dot segments or encoded path separators, which Conductor does not forward.` The check runs before classification, so a path such as `/v1/x/../files` can no longer reach a route that the namespace or the Batches and Files rule blocks.

Before v1.1.0, some paths outside a VMR's namespace were forwarded. For example, an OpenAI client pointed at an Ollama VMR's `/v1/chat/completions` reached Ollama's own OpenAI-compatible API. That request now gets `404`; use an `OpenAI` VMR with an `OpenAICompatible` endpoint that points at the Ollama host instead.

`GET` and `HEAD` on the VMR base URL remain the health probe (see [Health probe on the VMR base URL](#health-probe-on-the-vmr-base-url)).

### Proxy error codes

Errors that Conductor itself generates on a proxied request carry a reason code in the `X-Conductor-Error-Code` response header on every API family. The body's `Code` can be a generic value such as `NotFound`, so read the header to tell one condition from another. The same code is recorded in request history as `DenialReasonCode` where a routing decision denied the request. Codes added or changed in v1.1.0:

| Code | Status | Condition |
| --- | --- | --- |
| `CredentialTenantMismatch` | `403` | The credential belongs to a different tenant than the VMR. |
| `UnsafePath` | `404` | The path has dot segments, a backslash, or encoded separators. |
| `OutsideApiNamespace` | `404` | The path is outside the VMR type's namespace. |
| `UnsupportedRoute` | `404` | Message Batches or Files on an `Anthropic` VMR. |
| `RequestBodyInvalid` | `400` | The body of a completion, embedding, or model management request is not a valid JSON object. `invalid_request_error` on `Anthropic` VMRs. Previously reported as `502`. |
| `StrictModeModelRequired` | `400` | Strict mode is on and the request names no model. Previously `401`. |
| `StrictModeModelRejected` | `404` | Strict mode is on and the requested model is not attached. Previously `401`. |
| `ModelNotAttached` | `404` | More than one model definition is attached and the requested model is not one of them. Previously `401`. |
| `StrictModeNoModels` | `404` | Strict mode is on and the VMR has no active model definitions. Previously `401`. |
| `ModelDoesNotSupportDecisions` | `404` | Strict mode, decision request for a model definition without `SupportsDecisions`. |
| `ModelSupportsOnlyDecisions` | `404` | Strict mode, completion or embedding request for a decision-only model definition. |
| `DecisionsNotAllowed` | `403` | Decision request on a VMR with `AllowDecisions=false`. |
| `DecisionRequestInvalid` | `400` | Invalid decision request body on a `TypeSafe` VMR. |
| `ModelListingUnsupported` | `404` | `GET /v1/models` on a `TypeSafe` VMR whose only endpoints are hosted `TypeSafe`. |
| `UpstreamTimeout` | `504` | The upstream did not return headers within the effective `TimeoutMs`. |

### Supported API families

#### OpenAI

Available when the VMR `ApiType` is `OpenAI`. Accepts `OpenAI`, `OpenAICompatible`, and `vLLM` endpoints.

Typical proxied routes:

- `POST /v1.0/api/{vmr}/v1/chat/completions`
- `POST /v1.0/api/{vmr}/v1/completions`
- `GET /v1.0/api/{vmr}/v1/models`
- `POST /v1.0/api/{vmr}/v1/embeddings`

#### vLLM

Available when the VMR `ApiType` is `vLLM`. Accepts `vLLM` endpoints.

Conductor uses the OpenAI-compatible surface:

- `POST /v1.0/api/{vmr}/v1/chat/completions`
- `POST /v1.0/api/{vmr}/v1/completions`
- `GET /v1.0/api/{vmr}/v1/models`
- `POST /v1.0/api/{vmr}/v1/embeddings`

#### Gemini

Available when the VMR `ApiType` is `Gemini`. Accepts `Gemini` endpoints.

Typical proxied routes:

- `POST /v1.0/api/{vmr}/v1beta/models/{model}:generateContent`
- `POST /v1.0/api/{vmr}/v1beta/models/{model}:streamGenerateContent`
- `POST /v1.0/api/{vmr}/v1beta/models/{model}:embedContent`
- `GET /v1.0/api/{vmr}/v1beta/models`

#### Ollama

Available when the VMR `ApiType` is `Ollama`. Accepts `Ollama` and `OllamaCloud` endpoints. `OllamaCloud` endpoints receive the endpoint key as `Authorization: Bearer`.

Typical proxied routes:

- `POST /v1.0/api/{vmr}/api/generate`
- `POST /v1.0/api/{vmr}/api/chat`
- `GET /v1.0/api/{vmr}/api/tags`
- `POST /v1.0/api/{vmr}/api/embed`
- `POST /v1.0/api/{vmr}/api/embeddings`
- `POST /v1.0/api/{vmr}/api/pull`
- `DELETE /v1.0/api/{vmr}/api/delete`
- `GET /v1.0/api/{vmr}/api/ps`
- `POST /v1.0/api/{vmr}/api/show`

#### Anthropic

Available when the VMR `ApiType` is `Anthropic`. Accepts `Anthropic` endpoints.

Routes:

- `POST /v1.0/api/{vmr}/v1/messages` (`AnthropicMessages`, model access action `Completions`). `"stream": true` responses are passed through as server-sent events.
- `POST /v1.0/api/{vmr}/v1/messages/count_tokens` (`AnthropicCountTokens`, action `Completions`).
- `GET /v1.0/api/{vmr}/v1/models` (`AnthropicListModels`, action `ListModels`).
- `GET /v1.0/api/{vmr}/v1/models/{id}` (`AnthropicGetModel`, action `ShowModel`).
- Other `/v1/` paths are forwarded unclassified.
- `/v1/messages/batches*` and `/v1/files*` return `404` with `not_found_error` and the message `Message Batches and Files are not supported through Conductor.` They are stateful APIs and are out of scope.

Inbound authentication: a Conductor credential in `Authorization: Bearer` or `x-api-key` (see [`x-api-key` on Anthropic virtual model runners](#x-api-key-on-anthropic-virtual-model-runners)). Claude Code and the Anthropic SDKs work with `ANTHROPIC_BASE_URL` set to the VMR base URL, for example `http://127.0.0.1:9000/v1.0/api/claude`, and `ANTHROPIC_AUTH_TOKEN` or `ANTHROPIC_API_KEY` set to a Conductor credential.

Request headers sent upstream:

- `x-api-key`: the endpoint's `ApiKey`.
- `anthropic-version`: the client's header if it sent one, then the endpoint's `AnthropicVersion`, then `Anthropic.DefaultVersion` (`2023-06-01`).
- Client headers listed in `Anthropic.ForwardedRequestHeaders` (default `anthropic-version`, `anthropic-beta`) are copied. Credential headers (`authorization`, `x-api-key`, `anthropic-api-key`, `x-goog-api-key`) are never copied, even if listed.
- `Authorization` is never sent to Anthropic.

Response headers copied to the client: names in `Anthropic.ForwardedResponseHeaders` (default `request-id`, `retry-after`, `x-should-retry`) and names that start with a prefix in `Anthropic.ForwardedResponseHeaderPrefixes` (default `anthropic-ratelimit-`).

Errors: upstream errors pass through unchanged. Errors that Conductor itself generates use the Anthropic shape, with Conductor's reason code in the `X-Conductor-Error-Code` header:

```json
{"type":"error","error":{"type":"not_found_error","message":"Message Batches and Files are not supported through Conductor."}}
```

| Condition | HTTP status | `error.type` |
| --- | --- | --- |
| Authentication failure (missing or invalid credential) | `401` | `authentication_error` |
| Access denied (for example a model access policy denial, or a credential from another tenant with `CredentialTenantMismatch`) | `403` | `permission_error` |
| Not found, unsupported route, outside the namespace, strict-mode model mismatch | `404` | `not_found_error` |
| QoS rejection or endpoint at capacity | `429` | `rate_limit_error` |
| No healthy endpoint (`NoHealthyEndpointsAvailable`, all endpoints quarantined, draining, or in backoff), or any `503` | `502` or `503` | `overloaded_error` |
| Other upstream failure or Conductor timeout (`502`, `504`, other `5xx`) | `5xx` | `api_error` |
| Malformed JSON body (`RequestBodyInvalid`), strict mode without a model (`StrictModeModelRequired`), and other `4xx` | `400` or other `4xx` | `invalid_request_error` |

Model configurations: `MaxTokens` maps to `max_tokens`. `Temperature`, `TopP`, and `TopK` are injected only when the effective `anthropic-version` is earlier than `Anthropic.SamplingParametersRemovedFromVersion` (default `2026-10-21`). `RepeatPenalty` and `ContextWindowSize` are never injected.

Usage capture: non-streaming responses record `usage.input_tokens`, `usage.output_tokens`, `usage.cache_creation_input_tokens`, and `usage.cache_read_input_tokens`. Streaming responses take input and cache tokens from `message_start.message.usage` and output tokens from the last `message_delta.usage.output_tokens`. `TotalTokens` is input plus output. The provider request id comes from the `request-id` header, then from the message `id`.

Example:

```bash
curl -X POST http://127.0.0.1:9000/v1.0/api/claude/v1/messages \
  -H "Content-Type: application/json" \
  -H "x-api-key: YOUR_CONDUCTOR_TOKEN" \
  -H "anthropic-version: 2023-06-01" \
  -d '{
    "model":"claude-opus-5-5",
    "max_tokens":256,
    "messages":[{"role":"user","content":"Hello"}]
  }'
```

#### TypeSafe

Available when the VMR `ApiType` is `TypeSafe`. Accepts `TypeSafe` (hosted Jev models) and `Ollaya` (local runtime) endpoints. Both speak the TypeSafe System One API and receive the endpoint key as `Authorization: Bearer`.

Routes:

- `POST /v1.0/api/{vmr}/v1/systemone` (`TypeSafeDecide`, model access action `Decisions`).
- `GET /v1.0/api/{vmr}/v1/models` (`TypeSafeListModels`, action `ListModels`). Hosted TypeSafe does not serve this route, so Conductor routes it only to the VMR's `Ollaya` endpoints. When the VMR has only hosted `TypeSafe` endpoints, it returns `404` with code `ModelListingUnsupported` and a message suggesting an `Ollaya` endpoint. Before this change the answer alternated between `404` and `200` under round robin.
- Other `/v1/` paths are forwarded unclassified.

Wire format. A request names a model, a `state` (the input the questions are about), and a `questions` object keyed by question id. Each question has a `type`: `noul` (binary; optional `criteria` with `true` and `false` descriptions), `choice` (`criteria` maps each option to a description or `null`), or `score` (`criteria` is an ordered list of levels).

```json
{
  "model": "jev-latest",
  "state": "My invoice was charged twice this month. Can you fix it?",
  "questions": {
    "is_question": { "type": "noul", "instructions": "Is the message a question?" },
    "category": { "type": "choice", "instructions": "Which team should handle it?", "criteria": { "billing": null, "technical": null } },
    "urgency": { "type": "score", "instructions": "How urgent is the message?", "criteria": ["not urgent", "somewhat urgent", "very urgent"] }
  }
}
```

The response returns one answer per question id and a `usage` block (values are illustrative):

```json
{
  "model": "jev-latest",
  "answers": {
    "is_question": { "noul": 0.97, "confidence": 0.91 },
    "category": { "choice": "billing", "probabilities": { "billing": 0.88, "technical": 0.12 } },
    "urgency": { "score": 1.2 }
  },
  "usage": { "input_tokens": 142, "output_tokens": 9 }
}
```

Rules:

- Responses are not streamed.
- The body must be a valid JSON object whose `questions` is an object keyed by question id, with at least one question and at most `TypeSafe.MaxQuestionsPerRequest` questions (default 64, minimum 1, maximum 1024). Otherwise Conductor returns `400` with `Code: "DecisionRequestInvalid"` and does not forward the request. The message names the problem, for example `The decision request has 65 questions; the maximum is 64.`, or `'questions' must be an object keyed by question id, for example {"q1":{"type":"noul","instructions":"..."}}.` when `questions` is an array.
- Model configurations are never applied to decision requests.
- A decision request on a VMR with `AllowDecisions=false` gets `403` (`DecisionsNotAllowed`). Validation already requires `AllowDecisions=true` on `TypeSafe` VMRs.
- In strict mode, a decision request for a model definition without `SupportsDecisions` gets `404` (`ModelDoesNotSupportDecisions`), and a completion or embedding request for a model definition that supports only decisions gets `404` (`ModelSupportsOnlyDecisions`).
- Model access policies evaluate decision requests with the `Decisions` action. Allowing `Completions` does not allow `Decisions`.
- Usage capture records `usage.input_tokens`, `usage.output_tokens`, and `DecisionQuestionCount`.

Health checks differ by endpoint type. Hosted TypeSafe has no `/v1/models` route, so its health check is the one-question `POST /v1/systemone` probe (the same probe PolyPrompt's `TypeSafeClient` uses). Each probe is billed, so hosted TypeSafe health checks are off by default (`HealthCheckEnabled=false`) and the endpoint is treated as healthy; when enabled, the default interval is 60,000 ms. Ollaya endpoints use `GET /v1/models` every 5,000 ms.

Example:

```bash
curl -X POST http://127.0.0.1:9000/v1.0/api/decide/v1/systemone \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer YOUR_TOKEN" \
  -d '{"model":"jev-latest","state":"Is this spam? WIN A FREE CRUISE","questions":{"spam":{"type":"noul","instructions":"Is the message spam?"}}}'
```

### Proxy behavior controls on the VMR

These VMR fields affect proxied behavior:

| Field | Meaning |
| --- | --- |
| `LoadBalancingMode` | Built-in selection mode used directly or as a policy fallback. Supported values: `RoundRobin`, `Random`, `FirstAvailable`, `LeastRecentlyUsed`, `Adaptive`. |
| `LoadBalancingPolicyId` | Optional advanced policy attachment. |
| `AdaptiveLoadBalancing` | Optional adaptive scoring settings used when `LoadBalancingMode` is `Adaptive`. |
| `EndpointGroupIds` | Optional reusable endpoint group attachments evaluated before the final selection strategy. |
| `EndpointGroups` | Legacy inline priority or traffic-split endpoint groups retained for compatibility. Prefer `EndpointGroupIds`. |
| `AllowEmbeddings` | If `false`, embedding routes are rejected. |
| `AllowCompletions` | If `false`, completion/chat routes are rejected. |
| `AllowModelManagement` | If `false`, model management routes such as list/pull/delete are rejected. |
| `AllowDecisions` | If `false`, decision requests are rejected with `403`. Must be `true` on a `TypeSafe` VMR. |
| `StrictMode` | If `true`, only attached `ModelDefinitions` are accepted. A request without a model gets `400` (`StrictModeModelRequired`); an unattached model, or a VMR with no active definitions, gets `404` (`StrictModeModelRejected`, `StrictModeNoModels`). |
| `SessionAffinityMode` | Enables sticky routing by source IP, API key, or a custom header. |
| `TimeoutMs` | Maximum proxy wait time per request. |
| `Retry` | Same-request retry on another endpoint. See [Retries](#retries). |

### Retries

When an attempt fails before any byte reaches the client, Conductor routes the same request again, excluding every endpoint it has already tried. It stops when an attempt succeeds, when `Retry.MaxAttempts` is reached, or when no untried endpoint is available. In the last two cases the client gets the last attempt's failure unchanged. Retries work with every `LoadBalancingMode`.

- **What is retried:** a connection failure (`RetryOnConnectionFailure`, default `true`), Conductor's time-to-first-byte limit (`RetryOnTimeout`, default `false`), and the status codes in `RetryOnStatusCodes` (default `429`, `500`, `502`, `503`, `504`). A response with `x-should-retry: false` is never retried.
- **Which requests:** completions, embeddings, decisions, model listing, and Anthropic token counting. Model management (pull, delete) and unclassified passthrough requests are never retried.
- **Never after streaming starts:** the decision is made on the response status, before anything is sent to the client. A stream that fails partway through is not retried.
- **Each attempt is a new routing decision:** reservations, model access, and model configuration are evaluated again for the next endpoint. An endpoint already tried appears as a candidate with exclusion reason `EndpointAlreadyAttempted`. A session-affinity pin to an endpoint already tried is bypassed (`SessionAffinityOutcome` `RetryBypassed`), and a successful retry re-pins the client to the endpoint that served it.
- **No waiting:** a retry uses the next endpoint only if it has a free slot immediately. It does not wait in the QoS queue again.
- **Visibility:** a retried response carries `X-Conductor-Attempt-Count` (2 or more). The routing decision's `AttemptCount` and its timeline record each failed attempt (`UpstreamAttempt`) and the reroute (`Retry`). Request history records the endpoint that produced the final response. Each retry increments `conductor_inference_retries_total`.
- **Runtime statistics:** each failed attempt is charged to the endpoint that failed, so adaptive backoff applies to it.
- **Validation:** a status code outside `400`–`599` is an error (`RetryStatusCodeInvalid`). Retries enabled with nothing that triggers them is a warning (`RetryHasNoTriggers`).

### Health probe on the VMR base URL

`GET` or `HEAD` on a VMR's base URL (`/v1.0/api/{vmr}/` or `/v1.0/api/{vmr}`) is a health probe. It needs
no authentication, never enters a QoS queue, does not count against any endpoint's `MaxParallelRequests`,
and never reaches a model runner. It returns `204` when at least one of the VMR's endpoints is active, in
the `Normal` service state, and passing its health checks, and `503` otherwise (with a JSON error body for
`GET`). Point monitors and health checkers at this URL instead of at `/v1/models` or `/api/tags`.

### Admission under load

Every proxied request is admitted through the VMR's QoS profile (the tenant's `Default (FIFO)` profile
unless another is linked):

- When every endpoint is at `MaxParallelRequests`, the request queues in its traffic class instead of
  being rejected immediately. It is released in the profile's scheduling order as capacity frees.
- An admitted request that finds its endpoint busy (for example, because another VMR shares the
  endpoint) waits for a free slot until the profile's `MaxQueueWaitMs` deadline, measured from arrival.
- A request that is not admitted gets the profile's `RejectionStatusCode` (default `429`) with
  `Retry-After`: `QosRejected` when the queue is full, `QosTimedOut` when it waited past
  `MaxQueueWaitMs`, and `EndpointAtCapacity` when no endpoint slot freed before the deadline. These
  outcomes are recorded in request history with the denial reason and a `QosAdmission` timeline stage.

### Request timeouts (time to first byte)

`TimeoutMs` on a VMR and on a model runner endpoint limits how long Conductor waits for the upstream endpoint to
return **response headers**. It does not limit the whole response:

- The limit applied is the smaller of the VMR's and the endpoint's `TimeoutMs`. The VMR `effective` response
  shows the applied value per endpoint and which side set it. Both default to 300,000 ms (5 minutes).
- It must cover model load time. Ollama sends nothing while it loads a model, so a cold load of a large model
  counts against the limit. If Conductor gives up, Ollama abandons the load, and every retry starts over.
- For streamed requests (`"stream": true`), headers arrive with the first token, so the limit covers load and
  prompt evaluation only. After that the stream is not limited.
- For non-streaming requests, Ollama sends headers only when generation ends, so the whole generation must
  fit inside the limit. Use streaming for long generations.
- The runner has its own limits. Ollama abandons a load after `OLLAMA_LOAD_TIMEOUT` (default 5 minutes)
  regardless of Conductor's setting. Raising Conductor's `TimeoutMs` past the runner's load timeout does not
  help a model that cannot load in time.

When Conductor's limit expires, the client gets `504 Gateway Timeout`, never `502`:

```json
{
  "Error": "No response headers from endpoint Dell GB10 within 60,000 ms (virtual model runner qwen3.5:122b TimeoutMs). A cold model load or a non-streaming generation can take longer; raise TimeoutMs or use streaming.",
  "StatusCode": 504,
  "Code": "UpstreamTimeout",
  "Timestamp": "2026-10-22T12:00:00Z"
}
```

The response also carries `X-Conductor-Error-Code: UpstreamTimeout`, and request history records status `504`
with the same message. A `502` means the upstream could not be reached at all.

When an upstream answers with Ollama's `timed out waiting for llama-server to start`, Conductor passes the
upstream status and body through unchanged, adds `X-Conductor-Error-Code: RunnerLoadTimeout`, and records
`RunnerLoadTimeout` as the request's analytics error type. The fix is on the runner (raise `OLLAMA_LOAD_TIMEOUT`)
or the model size, not Conductor's `TimeoutMs`.

At startup Conductor logs a warning listing VMRs and endpoints whose `TimeoutMs` is still 60,000 ms, the
default before v0.6.1. Records are not changed automatically.

## Practical examples

### Create a tenant

```bash
curl -X POST http://127.0.0.1:9000/v1.0/tenants \
  -H "Content-Type: application/json" \
  -H "x-admin-email: admin@conductor" \
  -H "x-admin-password: password" \
  -d '{"Name":"Production"}'
```

These are the administrator credentials created on first run. Change them before the server is reachable by anyone else. Creating a tenant requires a system administrator, so a tenant bearer token, even a global admin's, gets `401`. The admin API key works as well: `-H "x-admin-apikey: conductoradmin"`.

### Login and receive a bearer token

```bash
curl -X POST http://127.0.0.1:9000/v1.0/auth/login/credential \
  -H "Content-Type: application/json" \
  -d '{"TenantId":"default","Email":"admin@conductor","Password":"password"}'
```

### Create a load-balancing policy

```bash
curl -X POST http://127.0.0.1:9000/v1.0/loadbalancingpolicies \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer YOUR_TOKEN" \
  -d '{
    "TenantId":"default",
    "Name":"Least In-Flight",
    "Filters":[],
    "Ranking":[
      {
        "Metric":"health.inFlightRequests",
        "Direction":"Ascending",
        "Weight":1.0
      }
    ],
    "FallbackMode":"UseLegacyLoadBalancingMode",
    "TieBreaker":"RoundRobin",
    "Active":true
  }'
```

### Call a VMR's OpenAI-compatible chat route

```bash
curl -X POST http://127.0.0.1:9000/v1.0/api/my-vmr/v1/chat/completions \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer YOUR_TOKEN" \
  -d '{
    "model":"llama3.2:latest",
    "messages":[
      {"role":"user","content":"Hello"}
    ]
  }'
```

### Load or verify a model on an endpoint

```bash
curl -X POST "http://127.0.0.1:9000/v1.0/modelrunnerendpoints/mre_123/load-model?tenantId=default" \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer YOUR_TOKEN" \
  -d '{
    "Model":"gemma3:4b",
    "ProbeKind":"Auto",
    "KeepAlive":"30m",
    "VerifyLoaded":true
  }'
```

### Load or verify a model through a VMR

```bash
curl -X POST "http://127.0.0.1:9000/v1.0/virtualmodelrunners/vmr_123/load-model?tenantId=default" \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer YOUR_TOKEN" \
  -d '{
    "Model":"gemma3:4b",
    "TargetMode":"SelectedEndpoint",
    "ProbeKind":"Auto",
    "VerifyLoaded":true
  }'
```

### Reveal an endpoint's API key

```bash
curl "http://127.0.0.1:9000/v1.0/modelrunnerendpoints/mre_123/apikey?tenantId=default" \
  -H "Authorization: Bearer YOUR_TOKEN"
```

`YOUR_TOKEN` must belong to a tenant admin or a global admin; standard users get `401`.

### Create a TypeSafe endpoint and VMR

```bash
curl -X POST http://127.0.0.1:9000/v1.0/modelrunnerendpoints \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer YOUR_TOKEN" \
  -d '{"TenantId":"default","Name":"TypeSafe","ApiType":"TypeSafe","ApiKey":"YOUR_TYPESAFE_KEY"}'

curl -X POST http://127.0.0.1:9000/v1.0/virtualmodelrunners \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer YOUR_TOKEN" \
  -d '{"TenantId":"default","Name":"decide","BasePath":"/v1.0/api/decide/","ApiType":"TypeSafe","ModelRunnerEndpointIds":["mre_typesafe"],"AllowDecisions":true}'
```

Replace `mre_typesafe` with the `Id` returned by the first call.

### Call an Anthropic VMR

```bash
curl -X POST http://127.0.0.1:9000/v1.0/api/claude/v1/messages/count_tokens \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer YOUR_TOKEN" \
  -d '{"model":"claude-opus-5-5","messages":[{"role":"user","content":"Hello"}]}'
```

## Related documentation

- [LOAD_BALANCING_POLICIES.md](LOAD_BALANCING_POLICIES.md)
