# Vault reads are slow, especially on macOS: code review (2026-11-23)

**Claim:** users say pulling data from Vault is slow, and worse on Macs.

**Verdict:** the code supports the claim. Nothing was measured; this is a static read of the code.
Part of the slowness is shared by every OS (findings 1–3). The Mac-only part comes from
`WebJsonInsight`, the Photino + Blazor window that Mac users run, and from how .NET 8 networking behaves on macOS
(findings 4–5).

## Findings, ranked by likely impact

| # | Where | What smells | Why it is slow | OS |
|---|---|---|---|---|
| 1 | `JsonInsight.Core/Vault/TierRefresher.cs` `RefreshAsync` (`foreach … await provider.LoadAsync`) | The tiers are read **one after another** | Total time is the sum of the four round trips, not the slowest one. One tier that hangs blocks the rest for up to 30 s (`VaultClient.Timeout`) before the next read even starts. Example: the beta Vault host is unreachable off-VPN, so prod waits behind it | all |
| 2 | `VaultTierLoader.LoadAsync`, `VaultPusher` (×2), `VaultVm.TestAsync`, `VaultBrowser`, `SecretHistory`: each runs `using var client = new VaultClient(connection)` | A **new `HttpClient` + `HttpClientHandler` for every operation** | No connection is reused, so every read pays a fresh DNS lookup, TCP connect and TLS handshake. dev and stage share one Vault host and still open separate connections. A push runs a preflight read and then a write, with two handshakes | all, worst on macOS (see 5) |
| 3 | `VaultClient` constructor | **No `ConnectTimeout`** and a single 30 s budget covering connect, TLS and body | A black-holed host (VPN split tunnel, firewall dropping packets) burns the full 30 s per tier rather than failing in about 5 s. Together with #1, two dead tiers make about a minute of "Reading every source…" | all, worse on macOS |
| 4 | `WebJsonInsight/Components/Shared/ObservingComponent.cs` `Rerender`, `AllTiersTab.razor` `Observe(vm?.Rows, …)`, `TiersVm.Rebuild` (`Rows.Clear()` then `Rows.Add` per node) | **One re-render per added row, and no virtualization** | Every `CollectionChanged` runs `InvokeAsync(StateHasChanged)`. When the rebuild runs on the Blazor dispatcher (it does after the `ConfigureAwait(true)` in `MainVm.RefreshFromVaultAsync`), each `StateHasChanged` can render synchronously, so building N rows can re-diff the table about N times (O(N²)). The `<tbody>` is a plain `@foreach` over every row × every tier cell with no `<Virtualize>`, so a prod-sized tree (hundreds of keys × 4 tiers) puts thousands of `<td>`s into WKWebView. Users would see this as "Vault is slow", but it starts after the data has arrived | **macOS/Linux only** (WPF list controls virtualize by default; not checked in `TiersView.xaml`) |
| 5 | .NET 8 on macOS: `HttpClientHandler` → `SocketsHttpHandler` + `SslStream` on Apple Security | Each handshake (from #2) costs more on a Mac | .NET 8 `SslStream` on macOS has no TLS 1.3, so every connection does a full TLS 1.2 handshake. Apple's trust evaluation can also fetch certificates or revocation data over the network (AIA/OCSP) per handshake. .NET 8 does not do Happy Eyeballs: if a hostname has an AAAA record whose route is broken, the IPv4 attempt waits for IPv6 to fail. macOS also reads the system proxy/PAC per handler, so a fresh handler per call means fresh proxy resolution | macOS (hypothesis, needs a timing on a Mac) |

## Smaller smells found on the way

| # | Where | What |
|---|---|---|
| 6 | `VaultTierLoader.LoadAsync` `catch (OperationCanceledException)` | Every cancellation is reported as "timed out after 30s", including a user cancel and a `TaskCanceledException` that came early. The message can blame Vault for something else. |
| 7 | `JsonInsight/appsettings.json` → `Connections:prod:Address` | **prod Vault is reached over plain `http://`**, so the `X-Vault-Token` for prod travels unencrypted. `AllowInsecureTls: true` there does nothing because there is no TLS. This is a security finding, not a speed one, and the most serious item here. |
| 8 | `Connections:beta:AllowInsecureTls: true` | Certificate checks are off for beta. That is acceptable for a self-signed internal Vault, but worth knowing. |
| 9 | `JsonInsight.Core/CheckRunner.cs:44` `.GetAwaiter().GetResult()` | Sync-over-async. Harmless in the CLI path, but a deadlock risk if it is ever called from a UI thread. |
| 10 | `SecretHistory` reads the wanted versions one by one | It reuses one client (good), but N versions still take N sequential round trips. It is user-triggered, so lower priority. |

## Fixes (1–4 implemented 2026-11-23; 5 and 6 still open)

1. **Parallel tier reads:** in `TierRefresher.RefreshAsync`, start all `LoadAsync` calls, then
   `Task.WhenAll`, and assemble the lines in tier order so the report reads the same.
   Total time drops from the sum to the slowest tier.
2. **One shared handler per Vault address:** keep a static `SocketsHttpHandler` keyed by
   (address, AllowInsecureTls), with `PooledConnectionLifetime` of a few minutes, and pass the
   token per request rather than as a default header. dev and stage then share one connection.
3. **Separate connect timeout:** `SocketsHttpHandler.ConnectTimeout = 5 s` (keep the 30 s overall).
   An unreachable tier then says so quickly.
4. **Blazor grid:** batch row changes, either by building a `List<TierRowVm>` and swapping
   it in with one Reset notification, or by coalescing `Rerender` so it renders at most once per
   dispatcher turn. Then wrap the `<tbody>` rows in `<Virtualize>` (fixed row height). This is likely the biggest win
   that only Mac users will notice.
5. **Timing log:** log per-tier elapsed time (DNS+connect, TLS, response, flatten, render) in
   `LogVm`. Without it, "slow" cannot be split between network and UI.
6. **prod over HTTPS:** ask DevOps whether the prod Vault host serves HTTPS, and switch the
   address if it does.

## How to confirm on a Mac (before fixing)

- `time curl -s -o /dev/null -w "dns %{time_namelookup} conn %{time_connect} tls %{time_appconnect} total %{time_total}\n" -H "X-Vault-Token: …" <address>/v1/<mount>/data/<path>`,
  run once per tier from the same Mac. If curl is fast and the app is slow, the cost is in the app
  (#1/#2/#4), not in the network.
- Open the app with `"LoadTiersAtStartup": false`, press **Pull from Vault**, and watch whether the
  wait ends when the status line says "read from Vault" (network) or after it (rendering, #4).
- `dig AAAA <host>`: if it returns an address and IPv6 does not work on that network, #5 applies.

## Status (2026-11-23)

- Fixed: 1 (parallel reads), 2 + 5 (shared pool, `VaultHttpHandlers`), 3 (5 s connect limit),
  4 (one Reset per grid rebuild via `BulkObservableCollection`, `<Virtualize>` rows in the Blazor grid),
  6 (cancel vs timeout, one wording via `VaultClient.DescribeFailure` / `TimeoutLimits`).
- Also fixed: version history (`DiffSideVm`, `NodeHistoryVm`, `SecretHistory`) took an HttpClient
  timeout for a cancel and went silent; it now reports the timeout, or skips that one version with it.
- Open: 7 (prod over HTTPS — config, DevOps), 8, 9, 10; per-tier timing log (fix 5 in the list above).
- To check on a Mac: scroll the prod grid once — virtualized rows can make column widths shift.
