# shop

The ShopHub shop application (Requirements 2.1–2.3): one web app per shop, deployed by
[shop-operator](https://github.com/nikola031ue/shop-operator-spec) for every `Shop` resource.

- **Customers** search items, fill a cart and place orders, then pay in mUSDT on Ethereum
  Sepolia with MetaMask (since 0.3.0, [Payments](#payments)).
- **The admin** signs in, manages items (name, stock, price), and lists orders, their
  payments and the transfers that match no order.
- **One image** holds the .NET 10 API and the Angular app, and runs on either database the operator
  provides: PostgreSQL (CloudNativePG, `database: standard`) or Redis (`database: light`).

Specification, plan and contracts: `shophub-specs/specs/003-shop-app` (HTTP API:
`contracts/http-api.md`, data model: `data-model.md`). Payments: `specs/005-crypto-payments`
(`contracts/shop-api.md`, `contracts/shop-internal-api.md`). Observability: `specs/006-observability`.

## Settings

The app reads only environment variables; shop-operator 0.2.0+ sets all of them
(`contracts/operator-0.2.0.md`). Secrets are passed by Secret reference, and their values never
appear in responses or logs.

| Variable | Required | Meaning |
|----------|----------|---------|
| `SHOP_NAME` | ✓ | Shown in the storefront header |
| `WALLET_ADDRESS` | ✓ | Stored on every order as the payment address |
| `ADMIN_PASSWORD` | ✓ | Initial admin password (operator Secret `<shop>-admin`, key `password`) |
| `DATABASE_URL` | one of these two | PostgreSQL URI, e.g. `postgresql://app:pw@host:5432/app` (CNPG Secret `<shop>-db-app`, key `uri`) |
| `REDIS_URL` | one of these two | `redis://host:6379`, no credentials |
| `REDIS_PASSWORD` | with `REDIS_URL` | Redis password (operator Secret `<shop>-redis-auth`; after the operator recovers a deleted Secret, `<shop>-redis-auth-<n>`, see the Redis resource's `redisSecret.name`) |
| `TRUSTED_PROXY_HOST` | – | DNS name of the entry point's pods (shop-operator 0.3.0+ sets `traefik-proxies.traefik.svc.cluster.local`). See [Client address](#client-address) |
| `ORDER_RATE_LIMIT_PER_MINUTE` | – | Orders per minute per client address; default 10 |
| `TOKEN_ADDRESS` | – | mUSDT contract. Unset: checkout is refused (409 `paymentsUnavailable`) |
| `CHAIN_ID` | – | Chain the storefront asks MetaMask for; default 11155111 (Sepolia) |
| `EXPLORER_TX_URL` | – | https prefix of transaction links; default `https://sepolia.etherscan.io/tx/` |
| `ORDER_PAYMENT_MINUTES` | – | Payment window of an order; default 30 (1–1440) |
| `INTERNAL_TOKEN` | – | Bearer token of the internal API, at least 32 characters (operator Secret `<shop>-internal`, key `token`). Unset: no internal API |
| `INTERNAL_PORT` | – | Port of the internal API; default 8081; must differ from the public port |
| `METRICS_PORT` | – | Port of the metrics (`/metrics`, for Prometheus only). Unset: none |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | – | Where traces go (OTLP over HTTP), e.g. `http://tempo.monitoring:4318`. Unset: no traces. Only an allow-list of attributes is sent, never a path, query, header, body or database value |

Missing or invalid settings stop the start with a message that names the variable, never its
value. Until the database answers, the app does not open port 80, so the operator's readiness
probe waits.

## Observability

- **Metrics** (since 0.4.0): `GET /metrics` on `METRICS_PORT`, a listener that serves nothing else; `/metrics`
  on the public port is a 404. `shop_orders{state}` (`waiting`, `paid`, `expired`) and `shop_database_bytes` are read
  from the database, so every copy reports the same: use `max`, not `sum`. A number that can't be read
  is left out, never 0. `http_request_duration_seconds` has the route template as label, never the path.
- **Logs** (since 0.5.0): one line per entry on stdout, with `trace=<id>` while a request is traced. Line breaks
  in texts are escaped.
- **Traces** (since 0.5.0): one per answered request, with its database calls; none for health checks and
  scrapes. The allow-list is `AllowedOnly` in `Observability/Tracing.cs`; add an attribute there only
  if it can't hold anything a client typed. A trace id sent through the entry point is ignored. An
  unreachable collector doesn't slow requests; those traces are lost.

Known limits: an ordinary request writes no log entry, so its trace is found by time and shop. The
operator's reports (`POST /internal/chain`) are traced too and are most of the traces of a quiet shop.

## Payments

Since 0.3.0. The app never talks to a blockchain node: the browser sends the payment with MetaMask,
and shop-operator reads the chain and delivers what it finds to the internal API.

- **Checkout** needs the paying account. An account can have one order waiting per shop; a second
  checkout is refused (409 `waitingOrder`, with the waiting order's reference).
- **Matching**: a transfer pays the account's waiting order when it goes to the order's address,
  has exactly the order's total, and its block time is not before the order or after its deadline.
  Any other transfer changes no order and is listed for the admin with a reason: `amount`,
  `account`, `late`, `duplicate` or `unknown`. There are no refunds or partial payments.
- **Expiry**: an unpaid order becomes `Expired` only after the chain was read past its deadline.
  Its stock comes back exactly once. While the chain is being read this takes up to 3 minutes
  after the deadline, because 6 confirmations, the operator's poll and the expiry job add up
  (spec 005 DEV-1).
- **Get test mUSDT** mints 1,000 mUSDT to the connected account. The token has no value.

**Internal API** (`INTERNAL_PORT`, for shop-operator only): `POST /internal/chain` takes confirmed
transfers and how far the chain was read, and is safe to repeat;
`GET /internal/wallets/{address}/waiting` counts the orders still waiting on an address. Both need
the bearer token and answer 404 on the public port; that listener serves nothing else. The
NetworkPolicy the operator creates admits the port only from the operator's pods.

> ⚠️ **Do not paste `INTERNAL_TOKEN` anywhere**: whoever has it and reaches the port can report
> payments that never happened.

## Client address

Lockouts and order limits are keyed by the client's address (since 0.2.0).

- The app resolves `TRUSTED_PROXY_HOST` at start and then every 30 s. `X-Forwarded-For` and
  `X-Forwarded-Proto` are honoured only when the TCP peer is one of those addresses, and only
  their last value, the one the proxy added.
- Requests from any other peer keep their peer address, even from inside the cluster (ShopHub
  reads `GET /api/shop` directly and can't choose an address).
- Unset, or a failed lookup, means no proxy is trusted until the next successful lookup.

## The admin password

> ⚠️ **Do not paste the admin password anywhere**: not in chat, tickets, commits or logs.

1. The operator generates the initial password into Secret `<shop>-admin` (24 random characters).
   Read it yourself in your own terminal:

   ```bash
   kubectl get secret <shop>-admin -n <namespace> -o jsonpath='{.data.password}' | base64 -d
   ```

2. Sign in at `/admin`. While the generated password is in use, the admin area asks you to choose
   your own (at least 12 characters).
3. After the change, the Secret no longer matters: the app never resets a password the admin has
   chosen. If the Secret is deleted while the generated password is still in use, the operator
   creates a new one and the app switches to it.

Sessions:

- **Sign-in**: an HttpOnly, `SameSite=Strict`, always `Secure` cookie, valid for 8 hours. Every
  cookie the app writes is `Secure`, so use HTTPS (browsers also accept `Secure` cookies on
  `http://localhost`). It works on every
  replica, because the cookie keys are kept in the shop's database.
- **Sign-out and password change** end every admin session: a copied cookie stops working.
- **Lockout**: after 5 wrong passwords from one client address within 15 minutes, sign-in from
  that address is refused for 15 minutes, even with the right password; other addresses can still
  sign in. Across all addresses, 50 wrong passwords within 15 minutes lock sign-in for the whole
  shop for 15 minutes. Counts are kept in the database, so they apply across replicas. There is
  no override: wait for the lock to expire.
- **Hand-off**: `GET /api/shop` returns `{name, adminPasswordChanged}`; `adminPasswordChanged` is
  false while the generated password is still in use (ShopHub shows it to the shop's owner only
  then).
- **Headers**: every response carries `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`,
  `Content-Security-Policy: frame-ancestors 'none'` and `Referrer-Policy: same-origin`.

## Order rules

- Prices and totals always come from the shop's item records. The price the customer saw is only
  compared: if it changed, the order is refused (409) and the cart shows the difference.
- Stock goes down when the order is placed, in the same step that stores it. It comes back
  when an unpaid order expires ([Payments](#payments)), except for items deleted since.
- At most 50 lines and 1,000 pieces per item per order. Order placement is limited per client address
  (`ORDER_RATE_LIMIT_PER_MINUTE`), with 429 and `Retry-After` beyond it.

## Run locally

Requirements: .NET SDK (version in `global.json`), Node 24 (or 22), Docker.

```bash
# A database (pick one)
docker run -d --name shop-pg -p 5432:5432 -e POSTGRES_USER=app -e POSTGRES_PASSWORD=dev -e POSTGRES_DB=app postgres:18.7
docker run -d --name shop-redis -p 6379:6379 redis:7.2.16 redis-server --requirepass dev

# Build the Angular app into src/Shop.Api/wwwroot
(cd src/Shop.Web && npm ci && npx ng build)

# Run the API (serves the app on http://localhost:5080)
export SHOP_NAME="Dev shop" WALLET_ADDRESS=0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed ADMIN_PASSWORD=dev-admin-password
export DATABASE_URL=postgresql://app:dev@localhost:5432/app      # or: REDIS_URL=redis://localhost:6379 REDIS_PASSWORD=dev
dotnet run --project src/Shop.Api
```

After a frontend change, run `npx ng build` again; the API serves the built files.

The image works the same way:

```bash
docker build -t shop:dev .
docker run --rm -p 8080:80 -e SHOP_NAME=… -e WALLET_ADDRESS=… -e ADMIN_PASSWORD=… -e DATABASE_URL=… shop:dev
```

## Tests

```bash
dotnet test --solution Shop.slnx          # unit + integration (Testcontainers: needs Docker)
(cd src/Shop.Web && npx ng lint && npx ng test --watch=false)
dotnet format Shop.slnx --verify-no-changes
```

- One store contract suite (`tests/Shop.Api.Tests/Integration/ShopStoreContract.cs`) runs against
  PostgreSQL 18.7 and Redis 7.2.16 (with a password). The API suite runs through the full app on
  both.
- They include concurrent orders that must never oversell, the lockout, stolen-cookie refusal,
  rate limiting, and a log scan for leaked secrets.

## Layout

```text
src/Shop.Api/        .NET 10 minimal API
  Endpoints/         Public.cs (storefront), Admin.cs, Internal.cs (operator), OrderRateLimit.cs
  Payments/          the expiry job
  Auth/              admin sign-in, lockout, session version, Data-Protection keys in the store
  Domain/            items, orders, payment matching, admin rules
  Storage/           IShopStore + Postgres/ (SQL scripts) + Redis/ (Lua scripts)
src/Shop.Web/        Angular app: store/ (storefront, cart, order page, MetaMask), admin/ (items, orders, password)
tests/Shop.Api.Tests/ unit + Testcontainers integration tests
```

## CI

`.github/workflows/ci.yaml`:

| Job | When | What | Limit |
|-----|------|------|-------|
| `lint` | PR, push to `main` | linters | 10 min |
| `test` | PR, push to `main` | unit and integration tests | 10 min |
| `image` | PR | builds the image exactly as `release` does, without pushing (spec 007) | 15 min |
| `workflows` | every run | shared workflow check (`workflows / check`) | 10 min |
| `release` | tag `vX.Y.Z` on `main` | after `lint` and `test`, pushes `ghcr.io/nikola031ue/shop:X.Y.Z` | 15 min |

Required on `main`: `lint`, `test`, `image`, `title / check`, `workflows / check`. Every PR also runs two shared checks from helm-charts-spec, pinned to a tag commit (`@<sha> # vX.Y.Z`):
`title / check` (the PR title must be a Conventional Commit; squash merges land with the PR title) and `workflows / check`
(actionlint, GitHub-hosted runners only, `GITHUB_TOKEN` as the only secret, every action pinned to a commit). Every job has a time
limit. Dependabot proposes action updates once a month in one PR (`.github/dependabot.yml`). The full contract is
`shophub-specs/specs/007-ci/contracts/ci.md`.

## Releases

Images are published to `ghcr.io/nikola031ue/shop:X.Y.Z` by the `release` CI job when a `vX.Y.Z`
tag is pushed. The job requires `lint` and `test` to pass, and refuses tags that are not SemVer
or whose commit is not on `main`. It never overwrites an existing version or publishes `latest`.

To roll a release out, set `shopImage.tag` in kube-state `clusters/local/shop-operator/values.yaml`;
shop-operator then rolls every Shop to the new image. `main` is protected: PRs only, CI
required, linear history.
