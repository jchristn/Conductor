# High Availability (Active/Passive)

This guide runs two Conductor server containers behind [Switchboard](https://github.com/jchristn/Switchboard), an
open-source load balancer that runs headless from a single settings file. Switchboard sends all traffic to the
**primary**. When the primary goes down or stops answering its health checks, Switchboard sends traffic to the
**standby**, and returns it to the primary once the primary is healthy again. Both Conductor containers use the
same PostgreSQL database, the same `conductor.json`, and the same request-history directory.

It takes about 15 minutes and changes four files in `docker/`.

## What you get, and what you don't

You get:

- **Automatic failover** when the primary crashes, is killed, is stopped, or is being upgraded. Tested with 20
  requests per second (half `GET`, half `POST`): every request sent while the primary was stopped or killed
  succeeded. Requests that arrived while it went down waited up to 2 seconds (the connect timeout) and were then
  served by the standby. This includes `POST` requests, because Switchboard retries a request on the standby only
  when the primary never received it. A `POST` that is being sent to the primary at the instant it dies may have
  reached it, so Switchboard returns `502` for it instead of risking running it twice.
- **Detection of a hung primary.** Switchboard probes both containers every second. A primary that accepts
  connections but stops answering is taken out of rotation within about 2 seconds, and new requests go to the
  standby.
- **Automatic failback** about 3 seconds after the primary passes its health checks again.
- **Upgrades and restarts** of either Conductor container without taking the API down.
- **No client changes.** Clients, SDKs, and the dashboard keep using `http://<host>:9000`. Streaming responses
  (server-sent events and Ollama's line-delimited JSON) pass through as they are produced, and a client that
  disconnects mid-stream stops the generation on the model backend, as it does without Switchboard.

You do not get:

- **Continuity of in-flight work.** Requests and streams in progress on the primary fail when it dies. Requests
  already sent to a hung primary wait until it answers or until the endpoint timeout (10 minutes in this guide).
  QoS queues, session affinity pins, and endpoint runtime statistics live in the server's memory and start empty
  on the standby, and again on the primary when traffic returns to it.
- **Protection from host failure.** Everything runs on one Docker host. PostgreSQL, Switchboard, and the host
  itself are still single points of failure.

## Requirements

- Docker with Compose v2, and the stack from `docker/compose.yaml` (it already uses PostgreSQL).
- Conductor server v1.1.1 (`jchristn77/conductor-server:v1.1.1`), pulled on or after December 6, 2026. The
  `v1.1.1` tag was re-published that day: the current image re-reads endpoints and QoS profiles from the database
  periodically, so the standby picks up changes made through the primary, and it fixes intermittent `502`s on
  streaming requests through Switchboard. If you pulled it earlier, pull it again
  (`docker compose pull conductor-primary conductor-standby`). **With an earlier pull, the standby keeps the
  endpoints and QoS profiles it loaded at startup**: restart it (`docker compose restart conductor-standby`) after
  you add, change, or delete endpoints or edit QoS profiles. See [How the standby stays current](#how-the-standby-stays-current).
- Switchboard v6.0.0 or newer (`jchristn77/switchboard:v6.0.0`). The `v6.0.0` tag was re-published on
  December 6, 2026 with the `/_sb/health` route and disconnect handling this guide relies on. If you pulled it
  earlier, pull it again (`docker compose pull conductor-lb`).
- Not SQLite for Conductor. Two containers cannot share a SQLite file safely. (Switchboard's own SQLite file is
  fine: only Switchboard uses it.)

## Step 1: Give the Compose network fixed addresses

Switchboard addresses the two Conductor containers by IP, and Conductor trusts Switchboard's address for
`X-Forwarded-For`. Both need addresses that do not change when containers are recreated.

At the end of `docker/compose.yaml`, add a `networks` section that fixes the subnet of the default network:

```yaml
networks:
  default:
    ipam:
      config:
        - subnet: 172.30.0.0/24
```

If `172.30.0.0/24` is already used on your host, pick another private `/24` and use it everywhere this guide
shows `172.30.0.x`.

## Step 2: Replace the `conductor` service with a primary and a standby

In `docker/compose.yaml`, delete the whole `conductor:` service and put these two services in its place:

```yaml
  conductor-primary:
    image: jchristn77/conductor-server:v1.1.1   # pulled on or after December 6, 2026, see Requirements
    container_name: conductor-primary
    volumes:
      - ./conductor.json:/app/conductor.json:ro
      - ./data:/app/data
      - ./logs/primary:/app/logs
    environment:
      - DOTNET_RUNNING_IN_CONTAINER=true
      - OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317
      - OTEL_EXPORTER_OTLP_PROTOCOL=grpc
    depends_on:
      conductor-db-init:
        condition: service_completed_successfully
      otel-collector:
        condition: service_started
    networks:
      default:
        ipv4_address: 172.30.0.10
    restart: unless-stopped
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:9000/"]
      interval: 5s
      timeout: 2s
      retries: 3
      start_period: 5s

  conductor-standby:
    image: jchristn77/conductor-server:v1.1.1   # same image as the primary
    container_name: conductor-standby
    volumes:
      - ./conductor.json:/app/conductor.json:ro
      - ./data:/app/data
      - ./logs/standby:/app/logs
    environment:
      - DOTNET_RUNNING_IN_CONTAINER=true
      - OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317
      - OTEL_EXPORTER_OTLP_PROTOCOL=grpc
    depends_on:
      # Start after the primary so first-run setup (default tenant, QoS profiles) runs once.
      conductor-primary:
        condition: service_healthy
    networks:
      default:
        ipv4_address: 172.30.0.11
    restart: unless-stopped
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:9000/"]
      interval: 5s
      timeout: 2s
      retries: 3
      start_period: 5s
```

Notes:

- Neither container publishes a port. All traffic goes through Switchboard.
- Both mount the same `./data`, so request-history bodies written by either are readable by both.
- Each writes logs to its own directory. Two processes must not write the same log file.

## Step 3: Add the Switchboard service

Add this service to `docker/compose.yaml`. It takes over host port `9000`:

```yaml
  conductor-lb:
    image: jchristn77/switchboard:v6.0.0
    container_name: conductor-lb
    ports:
      - "9000:9000"
    volumes:
      - ./switchboard/sb.json:/app/sb.json:ro
      - ./switchboard/data:/app/data
      - ./switchboard/logs:/app/logs
    depends_on:
      conductor-primary:
        condition: service_healthy
    networks:
      default:
        ipv4_address: 172.30.0.5
    restart: unless-stopped
```

Mount the whole `data` directory, not just the database file. Switchboard keeps its SQLite database in write-ahead
log mode, and the `-wal` and `-shm` files next to it must persist with it.

The service needs no `healthcheck:` entry. The image's built-in check probes Switchboard's own liveness route,
`GET /_sb/health`, on the configured port (`9000` here), and works with the management API off. Switchboard answers
that route itself and never forwards it to Conductor. Point any external monitor at
`http://<host>:9000/_sb/health`, not at `/_sb/v1.0/health`, which belongs to the management API and does not exist
when it is off.

Then point the services that depended on `conductor` at the load balancer. In `conductor-mcp` and `conductor-ui`,
change:

```yaml
    depends_on:
      conductor:
        condition: service_healthy
```

to:

```yaml
    depends_on:
      conductor-lb:
        condition: service_started
```

The dashboard needs no other change: its `CONDUCTOR_SERVER_URL` is `http://localhost:9000`, which is now
Switchboard.

## Step 4: Create the Switchboard settings file

Create `docker/switchboard/sb.json`:

```json
{
  "Logging": {
    "LogDirectory": "./logs/",
    "LogFilename": "switchboard.log",
    "ConsoleLogging": true,
    "MinimumSeverity": 1
  },
  "Database": {
    "Type": "Sqlite",
    "Filename": "./data/switchboard.db"
  },
  "Management": {
    "Enable": false
  },
  "RequestHistory": {
    "Enable": false
  },
  "OpenApi": {
    "Enable": false
  },
  "Telemetry": {
    "Enable": false
  },
  "Webserver": {
    "Hostname": "*",
    "Port": 9000,
    "Ssl": {
      "Enable": false
    }
  },
  "Forwarding": {
    "TrustedProxies": [],
    "TrustXForwardedHeaders": false,
    "TrustForwardedHeader": false,
    "SendXForwardedFor": true,
    "SendXForwardedProto": true,
    "SendXForwardedHost": true,
    "SendXForwardedPort": true
  },
  "Origins": [
    {
      "Identifier": "conductor-primary",
      "Name": "Conductor primary",
      "Hostname": "172.30.0.10",
      "Port": 9000,
      "Ssl": false,
      "HealthCheckUrl": "/",
      "HealthCheckIntervalMs": 1000,
      "UnhealthyThreshold": 2,
      "HealthyThreshold": 3,
      "HealthCheckRules": {
        "TimeoutMs": 1000
      },
      "MaxFailures": 0,
      "MaxParallelRequests": 1000,
      "RateLimitRequestsThreshold": 1000
    },
    {
      "Identifier": "conductor-standby",
      "Name": "Conductor standby",
      "Hostname": "172.30.0.11",
      "Port": 9000,
      "Ssl": false,
      "HealthCheckUrl": "/",
      "HealthCheckIntervalMs": 1000,
      "UnhealthyThreshold": 2,
      "HealthyThreshold": 3,
      "HealthCheckRules": {
        "TimeoutMs": 1000
      },
      "MaxFailures": 0,
      "MaxParallelRequests": 1000,
      "RateLimitRequestsThreshold": 1000
    }
  ],
  "Endpoints": [
    {
      "Identifier": "conductor",
      "Name": "Conductor",
      "LoadBalancing": "RoundRobin",
      "TimeoutMs": 600000,
      "MaxRetries": 1,
      "RetryOn5xx": false,
      "Timeouts": {
        "ConnectTimeoutMs": 2000
      },
      "Unauthenticated": {
        "ParameterizedUrls": {
          "GET": [ "/{*path}" ],
          "HEAD": [ "/{*path}" ],
          "POST": [ "/{*path}" ],
          "PUT": [ "/{*path}" ],
          "PATCH": [ "/{*path}" ],
          "DELETE": [ "/{*path}" ],
          "OPTIONS": [ "/{*path}" ]
        }
      },
      "OriginServers": [
        { "Identifier": "conductor-primary", "Priority": 0 },
        { "Identifier": "conductor-standby", "Priority": 1 }
      ]
    }
  ]
}
```

Why these settings:

- **`Priority` 0 and 1** make this active/passive. Switchboard uses the lowest priority number among healthy origins,
  so the standby gets traffic only while the primary is unhealthy.
- **Health checks every second, with a 1-second timeout.** Two failed probes (`UnhealthyThreshold`) take an origin
  out of rotation, which is how a hung primary is detected in about 2 seconds. Three passing probes
  (`HealthyThreshold`) bring it back. Conductor answers `GET /` with `200` when it is up.
- **`MaxFailures: 0` and `RetryOn5xx: false`.** Conductor returns `502` and `503` when a model backend fails. That is
  not a reason to fail over: the standby would reach the same failing backend. These settings make Switchboard
  judge the containers only by their health checks and by connection failures.
- **`MaxRetries: 1` with `ConnectTimeoutMs: 2000`.** When the primary cannot be reached, the request is sent to the
  standby. Switchboard never re-sends a `POST` the primary may have received, so a request is never run twice.
- **`TimeoutMs: 600000`** (10 minutes) is how long Switchboard waits for response headers. A non-streaming
  completion sends no headers until it finishes, so this must be longer than your longest generation and your
  slowest cold model load.
- **`MaxParallelRequests` and `RateLimitRequestsThreshold`.** Switchboard's defaults (10 and 30 per origin) are
  far too low for an inference gateway and would return `429`. Conductor enforces its own limits per endpoint.
- **`Unauthenticated` routes.** Conductor authenticates every request itself; Switchboard only forwards. The
  catch-all `/{*path}` route forwards every path and query string unchanged.
- **Management API, dashboard, request history, and telemetry are off.** The settings file is the whole
  configuration. With the management API off, nothing on port 9000 belongs to Switchboard, so every path,
  including Conductor's `/openapi.json` and `/swagger`, reaches Conductor.
- **IP addresses** match the fixed addresses from Steps 1 and 2.

## Step 5: Trust Switchboard's forwarded client address

In `docker/conductor.json`, add `TrustedProxies` to the `Webserver` section so request history, logs, access
policies, and source-IP session affinity see the real client address instead of Switchboard's:

```json
  "Webserver": {
    "Hostname": "*",
    "Port": 9000,
    "TrustedProxies": ["172.30.0.5"],
```

Leave the rest of the file as it is. Both containers read this same file.

## Step 6: Collect logs from both containers

The OpenTelemetry collector reads Conductor log files from `./logs`. In
`docker/otel/otel-collector-config.yaml`, under the `filelog` receiver's `include` list, add the per-container
directories:

```yaml
    include:
      - /logs/*.log*
      - /logs/*/*.log*
```

Skip this step if you do not use the bundled observability stack.

## Step 7: Start and verify

```bash
cd docker
mkdir -p logs/primary logs/standby switchboard/data switchboard/logs
docker compose up -d
docker compose ps
```

`conductor-primary`, `conductor-standby`, and `conductor-lb` should all show `healthy`. Switchboard's log file shows the settings it
imported and both origins becoming healthy:

```bash
grep -hE "import complete|now healthy" switchboard/logs/switchboard.log*
```

Send a request and check which container served it. Switchboard names it in the `x-sb-origin-id` response header:

```bash
curl -s -o /dev/null -D - -H "Authorization: Bearer conductoradmin" http://localhost:9000/v1.0/tenants | grep -i x-sb-origin-id
```

The answer is `x-sb-origin-id: conductor-primary`. (`conductoradmin` is the factory admin API key; use yours if you
changed it.)

## Step 8: Test failover

Stop the primary, and the same request is served by the standby:

```bash
docker compose stop conductor-primary
curl -s -o /dev/null -D - -H "Authorization: Bearer conductoradmin" http://localhost:9000/v1.0/tenants | grep -i x-sb-origin-id
# x-sb-origin-id: conductor-standby

docker compose start conductor-primary
sleep 10
curl -s -o /dev/null -D - -H "Authorization: Bearer conductoradmin" http://localhost:9000/v1.0/tenants | grep -i x-sb-origin-id
# x-sb-origin-id: conductor-primary
```

To see hang detection, freeze the primary instead of stopping it:

```bash
docker compose pause conductor-primary
sleep 5
curl -s -o /dev/null -D - -H "Authorization: Bearer conductoradmin" http://localhost:9000/v1.0/tenants | grep -i x-sb-origin-id
# x-sb-origin-id: conductor-standby
docker compose unpause conductor-primary
```

## Operating the pair

**Upgrading Conductor.** Change the image tag on both services. Then upgrade the standby first, while it is idle,
and the primary second, which fails traffic over to the upgraded standby during the restart:

```bash
docker compose up -d --no-deps conductor-standby
docker compose up -d --no-deps conductor-primary
```

Streams in progress on the primary when it restarts are cut. If a release changes the database schema, read its
upgrade notes first: both containers share the database, and the standby must work with the schema while the
primary is down.

**Changing `conductor.json`.** Both containers read it only at startup. Edit it, then restart the standby, wait
for it to be healthy, and restart the primary:

```bash
docker compose restart conductor-standby
docker compose restart conductor-primary
```

**Changing `sb.json`.** Switchboard reads it at startup. Edit it, then restart Switchboard:

```bash
docker compose restart conductor-lb
```

This interrupts all traffic for about 2 seconds: the restart itself, then three passing health checks before the
primary receives traffic. Requests in progress through Switchboard are cut. Do it in a quiet period.

Switchboard copies the settings file into its database (`./switchboard/data`) on first start, and the settings
file takes precedence on every later start. If you remove or rename an origin or the endpoint in `sb.json`, stop
Switchboard and delete `./switchboard/data` before starting it again, so no stale copy remains. The directory holds
nothing else you need: it is rebuilt from `sb.json`.

**If the primary cannot start.** The standby and Switchboard are set to start after the primary is healthy, so a
plain `docker compose up -d` waits on a broken primary. Start them without it:

```bash
docker compose up -d --no-deps conductor-standby conductor-lb
```

This dependency only affects `docker compose up`. After all are running, Docker restarts each container
independently.

**Seeing which container is serving.** Every response carries `x-sb-origin-id` (`conductor-primary` or
`conductor-standby`). `grep -h "is now" switchboard/logs/switchboard.log*` shows each origin's health changes.

## How the standby stays current

All configuration lives in PostgreSQL, so both containers read the same data. Each container also keeps some of
it in memory. In the current `v1.1.1` image, changes made through the primary reach the standby's memory as follows:

| Change made through the primary | Picked up by the standby |
|---|---|
| Endpoint created, changed, or deleted | Within 30 seconds (endpoint reconciliation) |
| QoS profile edited | On the next request the standby handles for an affected VMR (the standby checks at most every 10 seconds while it serves traffic) |
| Model access policy changed | Within 30 seconds (policy cache lifetime) |
| VMRs, model definitions, configurations, credentials, users | Immediately (read from the database per request) |

The same applies in the other direction, and to changes made through the MCP server.

## Limitations

- **Requests already on a hung primary wait.** Hang detection moves new requests to the standby within about
  2 seconds. Requests the primary had already accepted wait until it answers or until `TimeoutMs` (10 minutes).
  A primary that stays hung is not restarted automatically; restart it with `docker compose restart conductor-primary`.
- **State resets on every switch.** QoS queues, session affinity pins, endpoint in-flight counts, and adaptive
  load-balancing statistics are held in memory. They start empty when traffic moves to the standby and again when
  it moves back to the primary, so expect brief extra model swaps from lost affinity. Traffic returns to the
  primary about 3 seconds after it is healthy again, so a primary that keeps crashing and recovering moves traffic
  back and forth.
- **Endpoint concurrency limits are per container.** If the primary is cut off but its requests are still running
  on a model backend, the standby does not count them, and that backend can briefly receive more than its
  `MaxParallelRequests`.
- **Both containers health-check every endpoint.** Model backends and RigMonitor sidecars receive probes from both
  containers, twice the probe traffic of a single server. Keep-warm runs on both but loads a model only when it is
  not already loaded, so models are not loaded twice.
- **Switchboard is a single point of failure.** If it stops, Conductor is unreachable until Docker restarts it
  (`restart: unless-stopped`).
- **Single host.** To survive the loss of a host, run each Conductor container on its own host. That needs
  PostgreSQL reachable from both, with its own high availability; the request-history directory on shared
  storage (for example NFS); and a load balancer that is itself redundant (for example two Switchboard hosts
  sharing a virtual IP through keepalived). That setup is beyond this guide.
- **Switchboard creates an unused admin account.** On first start it creates a default `admin` user in its
  database and logs a warning that its password is the default. With the management API off, nothing can log in
  with it, and the warning can be ignored.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| Every request returns `502` "no origin servers are available" | Neither container passes Switchboard's health check. Check `docker compose ps` and `docker logs conductor-primary`. Right after Switchboard starts, this lasts about 2 seconds |
| `conductor-lb` shows `unhealthy` but traffic flows | The Switchboard image predates the `/_sb/health` route, so its built-in check probes the management API. Run `docker compose pull conductor-lb` and `docker compose up -d conductor-lb` |
| Requests alternate between primary and standby | The `OriginServers` entries have no `Priority`. Set the priorities from Step 4 and restart `conductor-lb` |
| Every request goes to the standby | The primary is down or failing its health check. Check `docker compose ps` and `docker logs conductor-primary` |
| Requests fail with `429` under load | `MaxParallelRequests` and `RateLimitRequestsThreshold` are missing from the origins in `sb.json` |
| Long requests fail with `504` | Raise the endpoint's `TimeoutMs` in `sb.json` |
| Request history shows Switchboard's address as the client | `Webserver.TrustedProxies` does not contain Switchboard's address (`172.30.0.5`), or the containers were not restarted after the change |
| A change to `sb.json` has no effect | Restart Switchboard. If you removed or renamed an entry, also delete `./switchboard/data` first |
| Standby does not route to an endpoint created recently | The Conductor image was pulled before December 6, 2026. Pull it again (see Requirements), or restart the standby |
| `Pool overlaps with other one on this address space` on `docker compose up` | Choose another subnet in Step 1 and update every `172.30.0.x` address |
