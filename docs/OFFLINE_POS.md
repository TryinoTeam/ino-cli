# POS offline tolerance — store-and-forward guide

This document is for POS integrators whose terminals must keep selling when the network to Ino Loyalty is
down, and reconcile correctly once connectivity returns. It covers `campaign.inquiry` and `transaction.create`
(see [REALTIME_API.md](REALTIME_API.md) for the full request/response contract of both).

## 1 · What can go offline, what can't

- **Points earning can be queued and submitted later.** `campaign.inquiry` and `transaction.create` both
  accept an optional `transactionDate` field — the actual moment of sale at the register, which may be
  hours or days before the request reaches the server. Campaign evaluation uses `transactionDate` (when
  given) instead of "now", so a campaign that was active at the time of sale is evaluated correctly even if
  it has since ended.
- **Spend/redemption online** goes through the real-time check below; **offline**, the till spends from the member's offline wallet
  (§1b). Without an offline wallet: Paying with `LOYALTY_POINT` goes through
  `point.provision` → `transaction.create`, which checks the customer's live balance to prevent
  double-spending a blocked amount across two terminals. There is no offline-safe way to reserve points
  without a real-time balance check, so this flow is **not** covered by `transactionDate` — if the network
  is down, either fall back to a non-points payment method for that sale, or hold the whole sale until
  connectivity returns.

## 1b · Spending points offline (offline wallet)

Since #128 K5 a till that sells offline can let the member pay with points, up to the member's **offline spendable** amount:

- Every night, when the central server takes the member list (`member.snapshot`, REALTIME_API.md §11f), part of each member's balance
  (default 50 %, at most 500 points; Integrations → Channels → *channel* → Offline wallet) is **reserved for that channel** and sent as
  `offlineSpendable`. Each **full** list closes the channel's reservation and opens a new one from the current balance (so it grows with
  new points); a change run (`since=`) keeps it. The reservation lasts at most 48 hours — take a full list every night when the offline
  wallet is used. Only points still valid when the reservation ends are reserved. Only POS channels get a wallet.
- Other channels — the online shop, other central servers — cannot spend the reserved part (their redemption offer and the ledger check
  leave it out). The member still sees the full balance.
- The reservation belongs to the **channel**, not to one till: the central server must keep one running total per member for all its
  tills (two tills must not each spend the full amount). The till lets the member spend at most what is left of `offlineSpendable`. The sale is sent later like any
  other (`transaction.batch` / file) with the points payment; when it is recorded the points come out of the reservation first.
- Returning a point-paid sale gives the points back to the member's normal balance (not to the reservation).
- If a sale with points arrives after the reservation expired and the free balance is not enough, it is refused (`CONFLICT`, "not
  enough points") — send the night's sales **before** taking the next member list.
- In a program that **enforces** the member check at the till, points cannot be spent offline: the list has
  `"offlineSpending": false`, the channel's reservations are released, and a queued sale paid with points is refused. Treat every stored
  `offlineSpendable` as `0`, also of members that did not come in the run.

## 2 · `transactionDate` validity window

`transactionDate` is rejected with a `PARAMETER_ERROR` validation error if it is:

- **In the future** — more than 5 minutes ahead of server time (a small allowance for clock skew between
  the POS terminal and the server).
- **Too far in the past** — further back than the channel's **offline window**: 7 days by default, settable per channel from
  1 to 30 days in Integrations → Channels → *channel* → Offline window (the change is audited and reaches every server within
  30 seconds). The error names the channel and its window, e.g. `'transaction_date' is too old for channel POS_CENTRAL_A (at most 30 days back)`.

Choose a longer window for central servers whose stores may stay offline for days (e.g. a store server that syncs only at night
and can miss several nights). Submit backdated requests as soon as the terminal reconnects; don't let the local queue grow past
the window, or the submission will be rejected outright.

**What a longer window means:**
- Every sale dated more than 7 days back writes a `transaction.backdated` audit event (channel, store, till, operator, days back),
  so a pattern of late-dated sales from one store or cashier is visible.
- A backdated sale is evaluated against the campaigns as they are **today**, with the sale date as "as of": a campaign that
  ended within the last 30 days still applies to sales made while it ran, but a campaign that was paused, cancelled or
  withdrawn since the sale does not, and a campaign that was changed and re-approved since then applies with its new rules.
- Partner campaign calls are skipped for sales older than 72 hours, whatever the window.
- Duplicate protection: the same `requestId` replays the first answer for 24 hours; after that the per-channel `orderNumber`
  uniqueness rejects a second recording (409), so always resubmit with the original `orderNumber`.

## 3 · Store-and-forward implementation guidance

- **Generate `requestId` locally, at the moment of sale**, not when the request is finally sent. It's a
  GUID the terminal controls — see REALTIME_API.md §4 for idempotency semantics — so the same sale retried
  after a crash or timeout replays to the same result instead of double-booking.
- **Keep the local queue FIFO per customer.** Campaign rules and point balances are evaluated against the
  state at the time each request is processed; delivering a customer's queued sales out of order can
  produce different (though each individually valid) results than delivering them in the order they
  actually happened.
- **Resubmit with both `transactionDate` and `orderNumber` intact.** `orderNumber` uniqueness is scoped per
  channel (two different channels may reuse the same order number; the same channel may not), so don't
  regenerate it on retry.
- **Treat a validation error on `transactionDate` as terminal, not retryable.** If the local queue held a
  sale past the channel's window (e.g. the terminal was offline for an extended outage), resubmitting it
  unchanged will keep failing — this needs a manual/back-office decision, not an automatic retry loop.

## 4 · Keeping store caches fresh (events)

Tills that cache loyalty data refresh it from events instead of polling every member or campaign:

- `campaign.changed` — a campaign was created or changed (dates, status, rules): refresh the cached campaign list.
- `voucher.redeemed` / `voucher.redemption_reversed` — a voucher was used (or a partner use was reversed) in
  another channel or store: mark the cached voucher accordingly so it cannot be used twice while offline.
- `member.updated`, `tier.changed`, `points.adjusted` — refresh the cached member profile, tier or balance.

Events carry the channel code (`originchannel`) and store (`storeid`) that caused them, so a till can ignore
its own changes. Two ways to receive them:

**Pull (recommended for tills behind NAT).** `GET /api/v1/{channel}/events?after={cursor}&types=a,b&store={store}&limit=100`,
signed like any channel call (for a GET the signature is computed over an empty body; a managed API key needs the
`events` scope). Same events and CloudEvents envelope as webhooks (public types only).

- The first call (no `after`) returns no events and the cursor at the end of the stream: load the cache first, then
  poll with the returned `cursor`. Each response returns the next `cursor` and `hasMore` (call again at once when true).
- `cursors` has the position after each returned event, in the same order. If you stop part-way through a page, for example
  because applying event k failed, continue with `cursors[k-1]` (or the previous page's `cursor` when k is the first event).
  Then nothing is skipped and nothing is repeated. `ino listen` uses this.
- Order follows committed transactions: no event is skipped, even when a slow transaction commits late.
- `store` returns that store's events plus events that belong to no store (campaigns, members).
- Events are kept 30 days. An older cursor gets **410 CURSOR_EXPIRED**: reload the cache and start again without `after`.

**Push.** A webhook subscription can be limited to channels and stores — `originChannels` and `storeIds` on
`POST/PATCH /api/v1/{channel}/webhooks/subscriptions`, or in Developers → Webhooks. The store filter keeps the store's own
events and events that belong to no store.

## 5 · Reconciling an offline queue

After an outage, ask which queued sales Ino Loyalty has recorded instead of guessing:

```
POST /api/v1/{channel}/transaction.reconcile
{ "requestId": "…", "orderNumbers": ["NYC05-0001", "NYC05-0002", …] }      // 1–500 order numbers
```

The answer lists every order in the same order with `found`, `transactionId`, `status` (`COMPLETED`, `PARTIALLY_RETURNED`,
`REFUNDED`, `CANCELLED`), the sale time (`transactionDate`) and when it was recorded, plus `missing` — the order numbers that
were not recorded. Resubmit missing sales with their original `requestId` and `transactionDate` while they are inside the
channel's offline window (§2); older ones need a back-office decision. Order numbers are matched within the channel type of the request
(POS, ECOM, …), like `transaction.create`.

## 5b · Nightly batch from a central server

A central server that collects its stores' sales during the day (or after an outage) sends them with `transaction.batch` — up to 500
sales and returns per call, processed in order, safe to resend (see [REALTIME_API.md](REALTIME_API.md) §11d). A typical night:

1. Send the day's sales and returns in batches of ≤500 rows, oldest first, each row with its original `requestId` and `transactionDate`.
2. Poll `transaction.batch.status` until `DONE`; fix and resend only `FAILED` rows (new batch, same row `requestId`s are safe).
3. Optionally confirm with `transaction.reconcile` (§5).
4. Refresh store caches from the event feed (§4).

## 6 · Connectors for point-of-sale systems

POS platforms with a cloud API can be connected without custom code through Integrations → Connectors (see
[CONNECTORS.md](https://github.com/TryinoTeam/ino-cli) (connector docs)): the same framework as the e-commerce connectors (orders in, loyalty result back), with the
store and till taken from the platform's data. Platform-specific POS connectors are added on request.
