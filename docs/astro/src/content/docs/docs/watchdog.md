---
title: Watchdog
description: Learn how to enable and use the Watchdog feature in Void.
---

The Watchdog feature in Void is designed to monitor the health of the Void Proxy and schedule a restart if required. 
This is particularly useful for long-running processes or when running Void in a [**production environment**](/docs/containers/).

## Enable Watchdog
Watchdog is disabled by default. To enable it, you need to set the `Enabled` setting in the [**configuration file**](/docs/configuration/in-file/#watchdog) to `true`, or set the [**environment variable**](/docs/configuration/environment-variables/#watchdog) `VOID_WATCHDOG_ENABLE` to `true`.

## Health Check
`/health` endpoint is used to check the health of the Void Proxy.

```bash
$ curl http://localhost:80/health
OK
```

### Status Codes
- `200 OK`: The Void Proxy is running and healthy.
- `503 Service Unavailable`: The Void Proxy is not running or unhealthy.

### Response
- OK: The Void Proxy is running and healthy.
- PAUSED: The Void Proxy is not accepting connections.
- STOPPING: The Void Proxy is shutting down.

Status code `200 OK` may be in any combination of the above responses.
It just means that the Void Proxy is still running and healthy.

## Bound Check
`/bound` endpoint is used to check if the Void Proxy is bound and accepting incoming connections.
```bash
$ curl http://localhost:80/bound
OK
```

### Status Codes
- `200 OK`: The Void Proxy is bound and accepting connections.
- `503 Service Unavailable`: The Void Proxy is not accepting connections.

### Response
Responses are the same as for the `/health` endpoint.

:::tip
Use `/bound` to see if the proxy accepts connections; `/health` only checks if the proxy is running. A running but unbound proxy returns `503` on `/bound` and `200` on `/health`.
:::

## Pause
`/pause` endpoint is used to pause the Void Proxy. This will stop accepting new connections but connected players will still be able to play.
```bash
$ curl http://localhost:80/pause
```

## Continue
`/continue` endpoint is used to continue the Void Proxy. This will allow new connections to be accepted again.
```bash
$ curl http://localhost:80/continue
```

When the port is in use, this call waits until it is free. If something calls `/pause` in the meantime, the Void Proxy stays paused, although this call succeeds.

## Stop
`/stop` endpoint is used to stop the Void Proxy. This will kick all players and shut down the Void Proxy immediately.
```bash
$ curl http://localhost:80/stop
```

## Slow Stop
`/slow-stop` endpoint is used to pause accepting new connections and wait for existing players to leave, then shut down the Void Proxy.
```bash
$ curl http://localhost:80/slow-stop
```

Calling `/continue` afterwards lets new players join again, but doesn't cancel the slow stop: the Void Proxy still shuts down once everyone has left.  
Proxy will wait indefinitely for players to leave, but you can call `/stop` to forcefully shut down the Void Proxy.
