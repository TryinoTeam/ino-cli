# Real-time Channel API — partner reference

This is the reference for the `POST /api/v1/{channelCode}/{operation}` endpoint — the real-time
request/response API that point-of-sale, e-commerce and call-center channels use to earn/spend points,
run campaigns, manage customers and vouchers.

**Out of scope:** `/partner/v1/*` (used by loyalty program *partners* redeeming vouchers issued by Ino
Loyalty) is a separate surface with its own auth (`X-Partner-Key`) and error envelope (`{"error":{"code",
"message"}}`). It is not covered by this document.

## 1 · Base URL and versioning

```
POST https://<your-host>/api/v1/{channelCode}/{operation}
```

- `channelCode` identifies your integration (e.g. `MODERN_ECOM`); it is provisioned by Ino Loyalty and
  tied to your credentials and field mapping.
- `v1` is the current, stable version. We do not make breaking changes within `v1` — only additive ones
  (new optional fields, new operations). A breaking change ships as `/api/v2/...` while `v1` keeps
  working; we will tell you the sunset timeline before retiring a version. There is no `v2` yet, so there
  are no `Deprecation`/`Sunset` response headers today — they will be added when `v2` ships.
- Every channel gets its own field mapping (request/response field names, units, auth strategy). The
  examples below use the **standard mapping** (`src/InoLoyalty.Api/mappings/example_modern_ecom.json`),
  which is also the template new integrations should copy and adapt. A channel that needs different field
  names (e.g. a legacy POS protocol) gets a custom mapping — see §6 for how that changes error handling.

## 2 · Authentication

Two strategies, chosen per channel at provisioning time.

### API_KEY_HMAC

Every request carries three headers:

| Header | Meaning |
|---|---|
| `X-Api-Key` | Your channel's API key |
| `X-Timestamp` | Unix seconds, must be within 300s of server time (replay protection) |
| `X-Signature` | `hex(HMAC-SHA256(hmacSecret, "{X-Timestamp}." + rawRequestBody))`, lowercase |

```
signature = HMACSHA256(hmac_secret, timestamp + "." + raw_body)
```

#### Signature version 2 (recommended)

Version 1 above signs only the timestamp and the body. Version 2 also signs **what you are calling** and a **one-time value**, so a captured
request cannot be sent again or pointed at another operation. Send two more headers and sign a longer string:

| Header | Meaning |
|---|---|
| `X-Signature-Version` | `2` |
| `X-Nonce` | 16 to 128 letters, digits, `-` or `_`; a new random value for every request (a UUID without dashes is fine) |
| `X-Signature` | `hex(HMAC-SHA256(hmacSecret, "v2.{X-Timestamp}.{X-Nonce}.{METHOD}.{path-and-query}." + rawRequestBody))`, lowercase |

```
signature = HMACSHA256(hmac_secret, "v2." + timestamp + "." + nonce + "." + "POST" + "." + "/api/v1/MY_CHANNEL/transaction.create" + "." + raw_body)
```

`METHOD` is upper case. `path-and-query` is the path exactly as you call it, with the query string if there is one (for example
`/t/tabc1234/api/v1/MY_CHANNEL/events?after=10`). A nonce is accepted once; when you retry a request, sign it again with a new nonce and
timestamp (the `requestId` in the body keeps the retry idempotent). Version 1 keeps working until your channel is switched to
"version 2 only" (`Channels:<code>:RequireSignatureV2`), which we do together with you.

Sign the **exact raw bytes** you send — not a re-serialized version of your JSON object, since whitespace
differences change the signature.

#### Managed API keys

Your administrator issues keys in **Settings → Developers → API keys**. A managed key starts with `ik_`
and comes with its own secret; the headers and the signature above are exactly the same. Each calling
system (a POS fleet, the online shop, a partner) should get its own key, so one can be rotated or revoked
without touching the others. A key may be limited to:

- **operations** — e.g. only `campaign.inquiry` and `transaction.create`; the webhook subscription endpoints
  need the `webhooks` permission and the bulk job endpoints the `jobs` permission. A call outside the key's
  permissions returns `ResponseCode: "FORBIDDEN"` with HTTP **403**;
- **IP addresses or ranges** — calls from any other address are rejected;
- **an expiry date**.

**POS chains: one key per central server.** Give every central server (for example "Istanbul server – 55 tills" and "Ankara server – 70
tills") its own key. Each key can carry its own **request limit per minute** (10–6000; empty = the default 600 per minute per address and key) —
set it in the key editor. Integrations → Channels → *channel* → **Connected central servers** then shows per server the last call, the last
batch (OK / failed rows), rows still pending and rows failed in the last 24 hours, and marks a server that has not called for more than 26 hours.

When a key is rotated, the old key keeps working for the overlap the administrator chose (24 hours, 1 hour or
not at all). Rejections say why: `Invalid api_key.`, `This API key has been revoked.`, `This API key has expired.`,
`This API key cannot be used from this IP address.` Keys set in the server configuration before managed keys
existed keep working unchanged.

Revoking a key also ends what was opened with it: the tokens from `member.session.create` and `game.session.create` stop within ten
seconds, so a page that was open has to ask for a new one with a key that works. A key that only expired does not end them early. If the
engine cannot read a key at that moment it answers HTTP **503** (`UPSTREAM_UNAVAILABLE`); send the same request again later, the key itself is fine.

### OAUTH2_CLIENT_CREDENTIALS

Send `Authorization: Bearer <token>`. Tokens must be signed with **RS256 or ES256** (HS256 is rejected).
We validate issuer, audience, expiry and the token's client id (`azp` or `appid` claim) against what was
provisioned for your channel.

Either way, auth failure returns `ResponseCode: "AUTHENTICATION_ERROR"` with HTTP **401**.

## 3 · Request envelope

Every operation's inbound mapping reads a `requestId` field from your JSON body — a **GUID you generate**, new for each new request.
It is your idempotency key (see §7) and is echoed back in every response as `RequestId`. It is **required**: a call without it is refused
with `PARAMETER_ERROR` ("The required field 'requestId' is missing"). `ino test run` adds one to every step that does not set it.

**Responses.** Which fields a successful answer carries is set by your channel's outbound mapping. With the standard mappings a success is
HTTP 200 with `httpStatus` and `message` plus the operation's own fields at the top level (for example `pointBalance`, `spendablePoints`,
`transactionId`; points earned on a sale are in `customer.get360` and the `points.earned` webhook, not in the sale's answer); `ResponseCode` appears on errors (`PARAMETER_ERROR`, `NOT_FOUND`, …). An error answer still carries the operation's fields with their empty values (a `customer.get360` for an unknown member returns 404 with `pointBalance: 0`), so check success by the HTTP status or `httpStatus`, never by the fields.

## 4 · Operations

26 operations are available. Field names in the examples follow the standard mapping; your channel's mapping may use other
names if you asked for custom field names. "Read" means the operation changes nothing you asked for. A read can still write an audit row,
or mark an expired voucher as expired. `ino api list` shows the same list with the same classes. The local MCP server (`ino mcp serve`)
is stricter: it reads only `order.loyalty`, `transaction.return.inquiry`, `transaction.return.quote` and `game.programs`, does not offer
`customer.get360`, and treats everything else as a write.

| Operation | Class | Purpose |
|---|---|---|
| `campaign.inquiry` | read | Price a cart: which campaign rewards it would get (call on every cart change); with a voucher code it may mark an expired voucher as expired |
| `customer.get360` | read | Read a member: profile, point balance, tier, segments, consent |
| `customer.create` | changes data | Register a member directly (no SMS check) |
| `customer.register.initiate` | changes data | Start SMS-verified registration (sends an SMS) |
| `customer.register.confirm` | changes data | Finish SMS-verified registration with the code |
| `transaction.create` | changes data | Commit a completed sale: earns/spends points and applies campaign rewards (call once after checkout) |
| `transaction.return.inquiry` | read | Preview what returning items does to points and discounts, nothing saved |
| `transaction.return.quote` | read | Dry-run refund quote for a return, nothing saved |
| `transaction.return.commit` | changes data | Commit a return or cancellation |
| `transaction.reconcile` | changes data | Send sales made offline later (reconciliation) |
| `transaction.batch` | changes data | Send up to 500 sales and returns in one call (nightly offline sync); processed in order in the background |
| `transaction.batch.status` | read | Read a batch's progress and each row's result |
| `transaction.file.import` | changes data | Import a POS file (CSV or JSON Lines; sales, payments and returns) as batches; read results with transaction.batch.status |
| `order.loyalty` | read | Read the current net loyalty result of an order already sent (for order pages) |
| `order.sync` | changes data | Sync an order's later status changes |
| `voucher.validate` | read | Check whether a voucher code can be used; marks an expired voucher as expired |
| `voucher.redeem` | changes data | Redeem a voucher against an order |
| `referral.info` | changes data | Read a member's refer-a-friend code, link and invites (creates the member's code on first call) |
| `referral.apply` | changes data | Attach a friend's referral code to a new member |
| `member.session.create` | changes data | Create a short session token for the member panel on your site |
| `member.verify.pin` | changes data | Confirm the member with the PIN they type on a device that faces them (the key must name this operation) |
| `member.card.give` | changes data | Give the member a printed card the cashier scans, right after an SMS code confirmed them at this till (sends an SMS) |
| `member.card.link` | changes data | Create a short-lived link to the signed-in member's own Wallet card (the key must name this operation) |
| `member.card.end` | changes data | End all cards of the signed-in member, on phones and printed, for a lost phone (the key must name this operation or member.card.link) |
| `member.phone.change` | changes data | Change the phone number of the member signed in on your site: a code goes to the new number; without a number, sends the current code again (the key must name this operation) |
| `member.phone.confirm` | changes data | Confirm a phone number change with the code the member received: first the new number's, then the old number's (the key must name member.phone.change) |
| `game.programs` | read | List the games a member can play |
| `game.session.create` | changes data | Start a game session for a member |

### `transaction.create`

```json
POST /api/v1/MODERN_ECOM/transaction.create
{
  "requestId": "6a5d1f2e-0b3a-4c1d-9e8f-1a2b3c4d5e6f",
  "orderNumber": "ORD-10045",
  "customerId": "a1b2c3d4-...",
  "cart": {
    "currentTotal": "100.00", "originalTotal": "100.00", "totalDiscount": "0",
    "lineItems": [
      { "lineNumber": 1, "sku": "SKU-1", "qty": 1, "unitPrice": "100.00", "originalUnitPrice": "100.00" }
    ]
  },
  "payments": [ { "type": "CASH", "amount": "100.00" } ]
}
```

**Benefits always come from the loyalty engine.** On `transaction.create` Ino evaluates the campaigns itself, once, for the sale's date and basket, and records
points, discounts, vouchers and campaign webhook calls from that result. A channel never grants its own loyalty benefit: an `awards` array sent by older
integrations is accepted for compatibility but **ignored** (an `awards.channel_ignored` audit note is written). Campaign usage limits and budgets are counted
again under a lock when the sale is committed, so two simultaneous sales cannot exceed a limit. Discounts the POS applies on its own (price markdowns) are
recorded as external discounts (`externalTotalDiscount`), not as loyalty benefits.

Optional: `transactionDate` (ISO 8601, e.g. `2026-11-25T09:00:00+03:00`) for a sale made earlier, such as a till that was offline. It may be at
most the channel's `backdateDays` old (Ino Console → Integrations → the channel; in a firm that uses Power Apps, Power Apps → Developers → the channel); older is refused with
`'transaction_date' is too old for channel …`. Without it the sale is dated now.

**Weighed and measured goods.** A line may say its `unit`: `kg`, `g`, `l`, `ml`, `cl`, or `pc` (also `adet`, `ea`, `C62`) for counted goods, which is
also what a line without `unit` is. `qty` keeps up to three decimals: `{ "sku": "BANANA", "qty": 0.375, "unit": "kg", "unitPrice": "49.90" }`. Ino keeps
weighed goods in kilograms and measured goods in litres, so `qty` 375 with `unit` `g` and a price per gram is kept as 0.375 kg at the price per kilogram;
the line's amount does not change. Any other unit (a length, a box) is refused with `PARAMETER_ERROR`, and so is more than 1,000,000 on one line. Each
weighed line may differ from the basket total by a cent (the till rounds every weighed line on its own). A return names the same unit or none; a line
sold in kg cannot be returned in l.

```json
200 OK
{ "httpStatus": 200, "message": "Success", "transactionId": "..." }
```

### `campaign.inquiry`

Same cart shape as `transaction.create` (minus `orderNumber`/`payments`/`awards` — this is a dry run).
Response adds `spendablePoints`; each `awards[]` row also carries `CampaignName` (display name; "Program base earn" for the program's base earning; a guest cart
without a member gets no awards) so the cart can show a readable label instead of the code. For a recognised (non-guest) customer it adds a `redemption` object (points payment, see §12). Optional request field `pointsToSpend` (the points the customer wants to use, e.g. from a slider).

### `transaction.return.inquiry` / `transaction.return.quote` / `transaction.return.commit`

```json
{
  "requestId": "...", "orderNumber": "ORD-10045",
  "returnedItems": [ { "lineNumber": 1, "sku": "SKU-1", "qty": 1 } ],
  "returnType": "RETURN"
}
```

`transaction.return.quote` takes the same `orderNumber` and `returnedItems` (plus an optional `returnReason`) and saves nothing. It answers the refund
breakdown: `cashRefund`, the points given back and taken back, the discount that is reversed, a row per returned line, and the return policy that applied.
`returnType` is only for `transaction.return.commit` (RETURN or CANCEL). A call without `returnedItems`, or with the items under another name, is refused
with `PARAMETER_ERROR` that names the field; a quote of no items tells nothing.

### `customer.get360`

Find the member by one of `customerCode`, `mobilePhone`, `cardNumber` or `email` (not by the `customerId` that `customer.create` returns).

```json
{ "requestId": "...", "mobilePhone": "+905551234567" }
```
```json
{
  "httpStatus": 200, "message": "Success",
  "customerId": "...", "fullName": "...", "pointBalance": 150.0,
  "lifetimePointEarned": 400.0, "segments": ["VIP"],
  "smsPermission": true, "emailPermission": false
}
```

### `customer.create` / `customer.register.initiate` / `.confirm`

```json
{ "requestId": "...", "fullName": "Jane Doe", "mobilePhone": "+15550001234", "email": "jane@example.com" }
```
`mobilePhone` is required. Response includes `customerId`, `cardNumber`, and — for the register flow — `needsVerification` +
`verificationId` (used in `.confirm` with the SMS code). A new member gets the program's welcome points
(`welcomebonuspoints`) once, with the program's expiry and a `points.earned` event whose campaign code is `WELCOME`; a member who already
existed gets none. The program decides when (`welcomebonusrelease`): on joining, after the first purchase, or some days later; until then the
points are not in the balance and no event is sent.
While the firm enforces member verification (Ino Verify), an update of an existing member never changes their phone number: the other fields are saved and the
answer has `warning: "PHONE_NOT_CHANGED: …"` (a till gets `409 CONTACT_LOCKED`). The firm's staff change the number in Ino Console, and the member can change it on your site (§13e).
For 72 hours after such a change the member earns points but cannot spend: a basket with `pointsToSpend`, a sale paid with points or a member's voucher, and
`voucher.redeem` answer `409` with `reason: SPENDING_ON_HOLD` (and `until`, a UTC time, when known); a basket offers no points and `voucher.validate` answers that the voucher is not
valid. Take the payment another way; the firm's staff can lift the hold in Ino Console.
Call `transaction.create` before you take the payment, so that a refusal still changes something. A platform connector (Shopify, ikas, Akinon, SAP) records an order that is
already paid as it is, and a discount code that was sent to the platform before the change still works in the platform's own checkout.

**Marketing consent (since 2026-12-16, till and web shop channels).** `customer.create` and `.confirm` take two optional fields, `emailConsent` and
`smsConsent` (`true` / `false`): what the member answered when you asked them. Leave a field out when you did not ask; nothing is recorded then. A
connected marketing tool such as Klaviyo gets a member's e-mail or phone only after that consent is `true`. When `customer.create` finds a member who
was already registered, the decision they have is kept; a new decision is recorded with `customerId` in the request, or at `.confirm` after the SMS code.

**Joining at the till, with one code (since 2026-12-25).** While the firm's member verification is on (`policyMode` MONITOR or ENFORCE), the code that a till's
`.initiate` sends also confirms the purchase there, and the text says so (a person who is already a member gets the text of `member.verify.start`). `.confirm` then also
answers `verifySessionId` and `verifySessionExpiresAt`. Use that session as if it came from `member.verify.confirm`; no second code is needed.
- Keep this order: `.confirm`, then `referral.apply` if the person has a friend's code (not when `alreadyExisted` is true), then the basket, then `transaction.create`. A sale
  uses the session up, and after a first sale the person is no longer new, so a friend's code is refused.
- Confirm with the same `storeCode` as `.initiate`. From another store the membership is made all the same, without a session.
- The two fields are missing when no session was opened: verification is off, no code was needed (under MONITOR the firm may not ask for one at registration: `.initiate`
  then makes the member at once), the call centre, a test number, or a mapping without the fields. Call `member.identify` then, as usual.
- If the answer of `.confirm` is lost, send the same `verificationId` and `code` again from the same store within 10 minutes: you get the same member, and the same session if no
  sale has used it. `409` with `reason: STILL_RUNNING` means that your first call is still working: ask again in a few seconds, do not start over.
- After too many wrong codes at one store `.confirm` answers `409` with `reason: TOO_MANY_CODES` for a few minutes.
- A queued `customer.create` that would need a code sends no SMS (the person has left); its row fails with `VERIFICATION_REQUIRED` as before.

**Enough to earn, not enough for member prices.** A firm can accept a weaker proof for earning than for member prices, for example a phone number for earning and a card for prices. While
verification is required, a basket with the weaker proof is priced as a guest's, and its `verification` has `required: true`, `reason: STEP_UP_REQUIRED` and the `methods` that help. Two ways to go on:
- Ask the member for the stronger proof and send the basket again. A code confirmed with `member.verify.start` and `member.verify.confirm` keeps the **same** `verifySessionId`; a scanned card
  opens a new one with `member.identify`.
- Send the sale as it is. It is recorded for the member, at the guest prices of the basket, and earns the program's base points; campaigns that need a member do not run.

**Paying with many points (since 2026-12-25).** A firm can set how many points a member may pay with in person (tills and call centre) in 24 hours before an SMS code is needed. The basket's
`verification` then has `points_without_code`: what the member can still pay with (the balance may be lower). When the points the basket takes (`redemption`) are above it, `required` is true with
`reason: STEP_UP_REQUIRED`. A sale above it answers `409` with that `reason`, `pointsWithoutCode` and `methods: ["SMS"]`, and nothing is recorded. The ways to go on:
- Call `member.verify.start` and `member.verify.confirm` for the **same** `verifySessionId`, then send the same sale again (same `requestId` and `orderNumber`).
- With `confirmOnPhone: true` in the refusal (`confirm_on_phone` in the basket's `verification`), the member can confirm on their phone instead: they open "Your code", confirm with face, fingerprint or screen lock, and the till scans the code that
  appears. Call `member.identify` with it and send the same sale again with the **new** `verifySessionId` (13l). The field is missing when the member has not set this up.
- With `confirmWithPin: true` in the refusal (`confirm_with_pin` in the basket's `verification`), the member can type their PIN on a device that faces them: `member.verify.pin` with the **same** `verifySessionId`, then the same sale again (13m).
- Take fewer points and the rest with another payment. Without `methods` the member has no phone number for a code, so this is the only way.

If the sale named no valid session, the `reason` is `VERIFICATION_REQUIRED`: identify the member first (`member.identify`).

A return gives the points of its own sale back to the limit. Sales the member confirmed with a code do not count towards it. No limit is set unless the firm sets one.

**Existing members (since 2026-11-19).** If the phone or email already belongs to a member, the channel does not get that
member directly. When SMS verification is required for registration, the code goes to the phone **on the membership** (not the phone you sent):
the response has `alreadyExisted: true`, `needsVerification: true`, `maskedPhone` of that number and no `customerId`;
`.confirm` with the right code returns the same member with `alreadyExisted: true` (no new member, no welcome or friend
reward). With verification off (or not required for registration), only a request whose phone matches the member returns it; an email that belongs to a
member with another phone is refused with `CONFLICT`. Always check `needsVerification` before `customerId`.

### `voucher.validate` / `voucher.redeem`

```json
{ "requestId": "...", "code": "INOL-ABC12345", "orderNumber": "ORD-10045" }
```
Response includes `isValid`/`voucherMessage` (validate) or `status` (redeem).

### Response shapes

An answer has one of two shapes, and which one depends on the operation, not on the call:

- **The channel's own fields.** An operation that has an outbound block in your channel's mapping answers the fields that block names, for
  example `{ "httpStatus": 200, "message": "Success", "transactionId": "…" }` for `transaction.create` in the standard mapping. Values the
  mapping takes over without renaming keep the engine's names (`transaction.return.commit`'s `refund` holds `cash_refund` and the like).
- **The engine's envelope.** An operation without an outbound block (`order.loyalty`, `transaction.batch`, `transaction.batch.status`,
  `game.programs` in the standard mapping) answers `{ "ResponseCode": "SUCCESS", "ResponseMessage": "…", "RequestId": "…", "Data": { … } }`.

The shape of an operation does not change between calls, so an integration reads each operation the way it was built against. The HTTP status
is the same in both (200, 400 for `PARAMETER_ERROR`, …). `ino api call --json` adds `result: { ok, code, message, data }`, one shape for every
operation, for scripts. A later major version of the API may answer every operation in one shape; this one stays as it is.

## 5 · Standard error catalog

Without an outbound mapping a response carries `ResponseCode` (string), `ResponseCodeValue` (its numeric form), `ResponseMessage`,
`RequestId`, `Data`, `Warnings`. With a mapping (the standard templates) the answer has the mapped fields, and an error adds `ResponseCode`. The HTTP status is chosen the same way for every channel using the
standard mapping:

| `ResponseCode` | HTTP status | Meaning | Retryable? |
|---|---|---|---|
| `SUCCESS` | 200 | Request succeeded | — |
| `PARAMETER_ERROR` | 400 | Validation failed | No — fix the request |
| `AUTHENTICATION_ERROR` | 401 | Bad/missing signature or token | No — fix credentials |
| `FORBIDDEN` | 403 | Authenticated but not allowed to call this operation | No |
| `NOT_FOUND` | 404 | Channel, operation, or referenced record not found | No |
| `CONFLICT` | 409 | Duplicate order number, concurrent update, etc. | No |
| `PROVISION_EXPIRED` | 410 | A point provision/reservation expired | No — re-reserve |
| `IDEMPOTENCY_REPLAY` | 409 | Same `requestId`, different payload | No — use a new `requestId` |
| `GENERAL_ERROR` | 500 | Unexpected server error | Yes, after a delay |
| `UPSTREAM_UNAVAILABLE` | 503 | A dependency (database, Dataverse) is temporarily down | Yes — honor backoff |

This table is the **default**; a channel's mapping may override the HTTP status per operation (and, for
some legacy protocols, may carry a protocol-specific numeric code in the response body that is *not* the
HTTP status — see §6).

## 6 · Note on custom (non-standard) field mappings

If your channel was onboarded with its own field names (common for legacy POS protocols), your response
body may carry a protocol-specific status field instead of (or in addition to) the standard envelope. In
that case the field's meaning is documented in your channel's own integration sheet, not here — but the
**HTTP status code** you receive always follows §5's table, so you can always branch on it generically
before looking at the body.

## 7 · Idempotency

`requestId` is your idempotency key. Replaying the exact same request body with the same `requestId`
within **24 hours** returns the original response without re-executing the operation. Sending the same
`requestId` with a **different** body returns `IDEMPOTENCY_REPLAY` (HTTP 409) — treat this as a bug in your
retry logic (you should only retry with the *same* body, or generate a new `requestId` for a genuinely new
request). `member.phone.change` and `member.phone.confirm` answer a repeat with where the change stands now (§13e).

## 8 · Rate limiting

Requests are limited per caller address and API key — 600 requests/minute by default. Exceeding the limit returns HTTP `429` with a
`Retry-After` header (seconds to wait).

Failed sign-ins are counted per caller address: after 30 requests in a minute that end in `401`, that address gets `429` for the rest of the
minute, whatever it sends. A correctly configured integration never reaches this; if you see it, check your key, secret and clock.

### Rules that changed on 2026-11-15 (security hardening)

- `customerId` is the member's id (a GUID) or is left out for a guest sale. Any other value is refused with `400 PARAMETER_ERROR`; it used to be
  recorded as a guest sale.
- `orderNumber` and the other identifiers (voucher and coupon codes, provision id, sequence number) are at most 100 characters and plain text.
- `returnedPointAmount` on `transaction.return.commit` can lower the points given back, never raise them above what the order spent.
- The asynchronous endpoints (`/jobs`, `/webhooks`, `/events`) need the matching scope on a managed key, or `jobs` / `webhooks` / `events` in the
  channel's allowed operations. Without it the answer is `403`.
- One `point_load` row moves at most 100,000 points.

## 9 · Correlation

Send an `X-Correlation-Id` header to tie a request to your own logs/traces; it is echoed back in the
response `X-Correlation-Id` header. If you don't send one, we generate one and still echo it back — always
log the response header's value for support requests.

## 11 · Integration notes (learned from the Try Retail reference integration)
- **Real-time cart pricing:** call `campaign.inquiry` with the **whole cart on every change**; Ino keeps no cart state. Send list prices (`currentTotal = originalTotal`, `totalDiscount = 0`)
  and `sku` = the product code held in Ino's catalog (for catalogs synced at colour level this is *not* the size-level variant code).
- **Per-line awards:** the response `awards[]` carries `RowNumber` (the cart `lineNumber`; null = basket-wide, e.g. points), `DiscountAmount`, `Point`, `CampaignCode`, `PointValidDays`.
  Basket-level discount rewards (`BASKET_FIXED_DISCOUNT` / `BASKET_PERCENTAGE_DISCOUNT`) are spread across **all** lines proportionally to the remaining line value (after other discounts). Points campaigns are evaluated **after** all discount campaigns,
  so percent-of-amount points are based on the discounted basket total. A **basket total condition** (`BASKET_TOTAL`, e.g. "double points on baskets of $100+") compares the basket
  value **after the discounts applied before that campaign** (campaign, tier and voucher discounts; paying with points is a payment, not a discount): a $103 basket with a
  $10.30 discount is a $92.70 basket for a later points campaign. A campaign's channel list (Web/Mobile/POS) is enforced. The set of response fields is defined by the channel mapping (see §6); the `TRY_RETAIL` mapping returns all of the above.
- **Failure policy (recommended for channels):** use a short timeout (≈1 s) for inquiries; on failure show list prices and never block checkout. Save the order locally **before** calling `transaction.create` and retry with the **same `requestId`** —
  duplicate sends return the original transaction (no double points).
- **`transaction.create` prices:** send list prices in `cart`/`lineItems` (`current = original`, no external discount). Do not send campaign awards: Ino re-evaluates the basket and records the benefits itself (see `transaction.create`); charge the customer the amounts `campaign.inquiry` returned.
  `payments[].type` must be one of the seeded codes: `CASH`, `CREDIT_CARD`, `LOYALTY_POINT`, `GIFT_CARD` (an unknown code returns 404).
- **`customer.create` requires a mobile phone** (`mobilePhone`, e.g. `+15551234567`) — omitting it returns `400 Phone number is required`. If SMS verification is enabled in program settings the call does not create the member and returns `needsVerification: true`
  (use the `customer.register.initiate/confirm` pair, or disable verification for the channel's program).
- **`walletPassUrl`** (when Apple Wallet is enabled) is a **relative** path (`/wallet/apple/pass/{customerId}`); prefix it with the API base URL. Opening it on an iPhone in Safari adds the card to Wallet. Use the address exactly as it comes: it is signed and belongs to the key that asked for it. **It stops opening when that key is revoked** (also with "rotate now"); a key that expires after a normal rotation leaves its links open. After a revocation read the member again with the new key and replace the links you stored.

## 11b · Order loyalty summary (`order.loyalty`)
`POST /api/v1/{channel}/order.loyalty` with `{ "requestId": "...", "orderNumber": "WEB-100245" }` returns the order's **current, net** loyalty result —
the sale plus every return so far: `Status` (COMPLETED, PARTIALLY_RETURNED, REFUNDED, CANCELLED), `PointsEarned`, `PointsSpent`, `LoyaltyDiscount`,
`VoucherUsed`, `Campaigns[]` (net points, discount and voucher value per campaign), `VouchersIssued[]` (code, type, value, status, expiry),
`Returns[]`, `PointsPending` / `PointsPendingUntil` (when the program holds points until the return period ends) and a `Version` that only grows —
ignore a summary whose version is lower than one you already stored. It is the same summary Ino's connectors write back to e-commerce platforms.
Add `order.loyalty` to the channel mapping's `allowed_operations` (TRY_RETAIL and MODERN_ECOM have it).

**At a till, when the program requires verification**, send `verifySessionId`: the session the sale was made with. Without it `MemberId` and `TierCode` are
`null` and `VouchersIssued` is empty, because an order number alone must not tell a till whose order it is. Amounts, points and campaigns are always answered.

## 11c · Offline reconciliation (`transaction.reconcile`)

Body: `requestId`, `orderNumbers` (1–500). Answer per order: `found`, `transactionId`, `status`, `transactionDate`, `recordedAt`,
`returns`; plus `recorded` (count) and `missing` (order numbers not recorded). Read-only; matched within the request's channel
type. Use it after a till was offline — see [OFFLINE_POS.md](OFFLINE_POS.md) §5. Event feed for store caches: §4 there.

## 11d · Bulk sales and returns (`transaction.batch`, `transaction.batch.status`)

For a central POS server that syncs its stores once a night (offline tills). One signed call carries **1–500 rows**; each row is
`{ "operation": "transaction.create" | "transaction.return.commit" | "customer.create", "requestId": "<GUID>", "body": { … } }` where `body` is exactly the
body you would send to that operation in real time (multi-line sales, payments, returns) and carries the same `requestId`.

```
POST /api/v1/{channel}/transaction.batch
{ "requestId": "<batch GUID>", "items": [ { "operation": "transaction.create", "requestId": "…", "body": { "requestId": "…", "orderNumber": "NYC05-0001", "transactionDate": "…", "cart": { … }, "payments": [ … ] } },
                                          { "operation": "transaction.return.commit", "requestId": "…", "body": { "requestId": "…", "orderNumber": "NYC05-0001", "returnedItems": [ … ] } } ] }
→ Data: { "batchId", "status": "QUEUED", "totalRows", "pendingRows", … }

POST /api/v1/{channel}/transaction.batch.status   { "requestId": "<new GUID>", "batchId": "…" }
→ Data: { "status": "QUEUED|PROCESSING|DONE", "okRows", "alreadyRecordedRows", "failedRows", "pendingRows", "lastError", "nextAttemptAt",
          "rows": [ { "index", "operation", "requestId", "status": "PENDING|OK|ALREADY_RECORDED|FAILED", "code", "message", "reason", "data" } ] }
```

- The call answers at once; rows are processed by the server **in the order sent**, one batch of a channel at a time (a channel's next
  batch waits for the previous one). Send each store's sales in the order they happened.
- Every sale row needs `transactionDate`. The channel's offline window (see [OFFLINE_POS.md](OFFLINE_POS.md) §2) is measured from the
  moment the batch was **received**, not from when the row is processed.
- Safe to resend: the same batch `requestId` returns the same `batchId` (with different rows → 409); a row whose `requestId` was
  already recorded (in any earlier batch) is reported `ALREADY_RECORDED` and not recorded twice — returns included.
- A bad row (validation, unknown order, too old) is `FAILED` with its code and message; the other rows continue. A temporary server-side
  problem does not fail rows: the batch waits and retries (`lastError`, `nextAttemptAt`); after 24 hours the waiting row fails.
- `reason` is set only when it is about proving the member. `VERIFICATION_MISSING` on an `OK` row means that the sale was recorded but the
  member was not proven; if the program requires proof at the till, it is a guest sale without points. A failed row can have
  `VERIFICATION_REQUIRED`, `SESSION_USED` or `STEP_UP_REQUIRED`. Anything else is explained by `code` and `message`.
- The API key needs `transaction.batch`, `transaction.batch.status` **and** every operation used in the rows. Points spending in a row
  works only as online (needs a provision); see OFFLINE_POS.md.
- Batches are kept 30 days after they finish (row idempotency lasts as long). Each batch counts as one call in Developers → Inbound;
  the rows are counted as transactions in usage like real-time sales.
- **Members who joined offline.** A `customer.create` row also carries `"memberRef": "<the till's own id for the new member>"` (required,
  up to 64 characters). Sales of that member, in the same batch after the registration row or in a later batch, send
  `"customerId": "ref:<memberRef>"`; the server puts the recorded member's id in its place. If the registration row has not been
  recorded (it failed, or it comes later), those sales fail with `NOT_FOUND` and can be resent once it is. A registration row needs the
  member's consent captured at the till, as in real time. The link between `memberRef` and the member is kept 60 days. If the
  program requires phone verification for new members (Settings → SMS verification), a member cannot be created offline: the
  registration row fails with `VERIFICATION_REQUIRED`; register that member in real time (`customer.register.initiate` / `confirm`) when
  the till is back online.
- **The member's card code scanned offline.** A `transaction.create` row can carry `"scannedCode": "<the text of the QR code>"` beside
  `body`, never inside it. Ino Loyalty checks it when it records the row: the card must have been the member's at the moment of the sale
  (`transactionDate`). Then the sale is the member's, as if the card had been scanned online.
  - An installation that was not updated yet refuses the whole batch (400). Check with your test channel before you send it from the stores.
  - Only channels used in a store can send it. Send what the scanner read, also when it is not a card code: the row is still recorded.
  - A code that is not accepted never loses the sale. The row is `OK` with `reason` = `VERIFICATION_MISSING`.
  - If the body has no `customerId`, the member is taken from the card. Such a row earns points but cannot spend points or use a
    voucher that belongs to a member. If the body names another member than the card, the card is not accepted.
  - A renewed or revoked card is accepted for sales made before that moment if they arrive within 72 hours of it.
  - One card proves at most 10 offline sales of one day (UTC) and 30 received on one day; the rest are recorded without proof.
  - Delete the code from the till once the batch is accepted, and never write it to a log or a receipt. Sending the row again without the
    code is safe: it is the same row. Within one batch delete all codes or none; a batch sent again with only some of them gets 409. The code counts only when it comes with the row's first send, and the same `requestId` with
    **another** code is a different row (409, or `FAILED` in a new batch).
- **The till's own check made offline.** If your till verified the member itself (your app's code, a PIN), a `transaction.create` row can
  carry `"attestation": {"method", "entryMode", "ref", "at"}` beside `body`, with the same fields as on `member.identify`. The row must name
  the member (`customerId`).
  - **Do not send the field until Ino Loyalty tells you it is open for your installation.** Until then the whole batch is refused (400).
  - The API key needs the `verify:attest` permission when the batch arrives and still when the row is recorded; the program must accept the method.
  - `at` is when the member was checked, with an offset. It must be within 30 minutes of the sale's `transactionDate`.
  - `ref` is your own reference of that check (at most 200 characters; not the member's card code). It proves **one** sale, online or offline.
    If you already sent it on `member.identify` and the answer got lost, send the same `ref` with the queued sale.
  - A check that is not accepted never loses the sale. The row is `OK` with `reason` = `VERIFICATION_MISSING`, and `message` says why.
  - Send either `scannedCode` or `attestation` with a sale. With both, neither counts. The daily limits above are shared by the two.
  - The same row sent again without the check is the same row. The check counts only when it comes with the row's first successful send.
- **The phone number the member told offline.** Members can allow the program to accept their phone number alone at the till. A
  `transaction.create` row can carry `"mobilePhone": "<the number the member told>"` beside `body`; a number inside the body proves nothing.
  The row must name the member (`customerId`). It matters only where the program enforces the check at the till; elsewhere it changes nothing.
  - An installation that was not updated yet refuses the whole batch (400). Only channels used in a store can send it, a call centre cannot.
  - The number counts for what the member allowed **when the sale was made**: earning, or also member prices. Points are never paid this way.
  - A choice that ended after the sale still counts for sales that arrive within 72 hours of its end.
  - A number that is not accepted never loses the sale. The row is `OK` with `reason` = `VERIFICATION_MISSING`, and `message` says what you can
    correct. It does not say whether the number, the member or the choice was the reason.
  - Beside a `scannedCode` or an `attestation` the number is ignored. The daily limits above are shared by all three.
  - Send the number the member told, not the one in your own records, and only if they told it at that sale. Ino Loyalty keeps a keyed hash of
    it until the row is recorded. Delete it from the till once the batch is accepted, and never write it to a log or a receipt.
- **A points code your offline till prints.** Where the program enforces the check at the till, a sale whose member could not be confirmed is a guest's. The
  member can take its points later with a code on the receipt (§13h). Offline, your till makes that code and sends it as `"claimCode"` beside `body`.
  - Make a new random code for every receipt: 12 characters of `0123456789ABCDEFGHJKMNPQRSTVWXYZ` from a cryptographic random source, then a check character.
    For the check character, take each character's position in that list (0 to 31), multiply it by its place in the code (1 to 12), add all up, take the rest of a
    division by 31 and look up the character at that position. Print it in groups: `K7Q2-M9XD-4TRB-Q`. Never build it from the receipt number or the time.
  - Print it only when a member was named and nothing proved them. Ino Loyalty keeps it only if the sale really became a guest's and gives points for its amount.
  - An installation that was not updated yet ignores the field. Do not print codes before Ino Loyalty tells you that it is open for your installation.
  - A code that is not one, that another sale has, or that gives no points never loses the sale. The row is `OK` and `message` says it.
  - If you had sent the same sale online and got no answer, send the row with the **same `requestId`** within 24 hours, with your code: the code on the receipt is then the one that works. Later, or with another `requestId`,
    the row fails on its order number and the code gives nothing.
  - Send the code with the row's first send. A row that an earlier batch recorded is `ALREADY_RECORDED`, and a code that comes only then does not count.
  - A `claimCode` inside `body` refuses the batch (400).
  - Delete the code from the till once the batch is accepted, and never write it to a log.
- Body limit 1 MB per call: split larger nights into several batches. `data` of a row is the canonical answer of the operation (not the
  channel's custom outbound mapping).

## 11e · POS files (`transaction.file.import`)

A day's receipts as one file (CSV "Ino POS file v1" or JSON Lines; UTF-8 or Windows-1254), base64 in the body; parsed at once and sent as
`transaction.batch` batches. Columns, examples and re-send rules: [BATCH_FILE_IMPORT.md](BATCH_FILE_IMPORT.md) §5.

**Markdowns.** A line with `originalUnitPrice` above `unitPrice` counts the difference as that line's own discount; send
`totalDiscount` = the sum of those differences (and `currentTotal` = `originalTotal` − `totalDiscount`). If no `businessDayDate` is sent,
the business day is the day of `transactionDate`. A `transactionDate` without an offset is read as UTC in the API and in JSON Lines;
only local times in a CSV POS file are read as Turkey time (+03:00) — always send the offset.

## 11f · Member list for offline tills (`member.snapshot`)

Read-only, paged list of the program's members for a till that must recognise members without a connection. Data is kept to the minimum:
`memberId`, `status` (`ACTIVE` / `REMOVED`), `code`, `cardNumber` (current active card), `displayName` (first name + last initial, e.g.
"Ayşe K."), `tier`, `balance`, `offlineSpendable` (points the till may let the member spend offline — see OFFLINE_POS.md), `phoneHash`.
No plain phone number, e-mail, full name or birth date is sent. When the program checks members at the till, `cardCodeHashes` and `phoneLevel` come too (below).

```
POST /api/v1/{channel}/member.snapshot   { "requestId": "…", "limit": 500 }                          → first page of the full list
POST /api/v1/{channel}/member.snapshot   { "requestId": "…", "cursor": "<nextCursor>" }              → next page
POST /api/v1/{channel}/member.snapshot   { "requestId": "…", "since": "<asOf of the last full run>" } → only members changed since then
→ Data: { "mode": "FULL" | "CHANGES", "members": [ … ], "hasMore", "nextCursor", "asOf" }
```

- Keep `asOf` from the first page of a run and ask `since=asOf` next time (`asOf` is two minutes before the run, so runs overlap; a member
  may come twice — treat rows as upserts). `REMOVED` rows (membership closed, record deactivated, member erased on request) must be
  deleted from the till. Take a **full list at least once a week** and replace the till's list with it (a record deleted directly in the CRM
  is only caught by a full run). Only loyalty members (with a member code) are listed. Card changes (lost, blocked, new card) appear in the
  next change run.
- **Phone lookup:** `phoneHash` = hex(HMAC-SHA256(UTF-8 bytes of the channel's phone key, normalized number)). Normalize like this: keep
  digits only, drop a leading `00`, and write Turkish numbers with `90` in front (`0532 111 22 33` → `905321112233`, `5321112233` →
  `905321112233`). The phone key is shown once per request in Integrations → Channels → *channel* → Offline member list (recorded in the
  audit log); keep it in the POS server's configuration, not on receipts or logs.
- **Card codes (when the program checks members at the till).** Every page then has `"cardCodes": true` and every `ACTIVE` row has
  `cardCodeHashes`, the member's valid card codes as hex(SHA-256(UTF-8 bytes of the code)), possibly an empty list. To recognise a scanned
  code that starts with `INO1.`: trim it, write it in upper case, hash it and look the hash up. Then:
  - Queue the sale with the member's `memberId` as `customerId` and the scanned text as `scannedCode` (§11d). Never send the hash: it is not a
    card code and proves nothing. Without `customerId` the sale still earns for the card's owner, but points and member vouchers are refused.
  - A code that is not in the list may be a new card. Queue the sale with `scannedCode` all the same; Ino finds the member.
  - New and ended codes come with the next change run. The sale is judged by Ino again: a card that had ended before the sale does not count.
  - If the previous run did not have `"cardCodes": true` on **every** page, take a full list. If the field is gone, delete the stored hashes.
  - A row replaces that member's own hashes only. After a merge the same hash can come with another member; a `REMOVED` row of the old
    member must not delete it there.
- **Phone number alone.** When the program enforces the check at the till and lets members allow this, every page has `"phoneSales": "<mark>"` and every `ACTIVE` row has
  `phoneLevel`: what you may do offline when the member only tells their number. `EARN` = record the sale as theirs at guest prices,
  `PRICES` = also member prices, `NONE` = ask for the card. `phoneUntil`, when present, is the moment the level ends: after it, ask for the
  card, or queue the sale at guest prices with the number and let Ino decide.
  - Queue the sale with the member's `memberId` as `customerId` and the number as `mobilePhone` (§11d). Ino judges it again at the sale's moment.
  - The mark changes when the program's rules change. If it is not the same on **every** page as in the previous run, or the previous run
    had none, take a full list. If the field is missing, delete the stored levels: no phone number alone
    counts then.
  - A changed choice comes with the next change run.
- **`"offlineSpending": false`** on a page means the program **enforces** the check at the till: queued sales paid with points are refused
  (§11d). Treat **every** stored `offlineSpendable` as `0`, also of members that are not in this run. When the field is gone again, take a
  full list; a change run does not bring the amounts back.
- The list is personal data: it may be stored only on the retailer's own store servers, for the till's use, and replaced by each run.
  The phone hash protects a copy of the list that leaks **without** the key; with the key, Turkish mobile numbers can be recovered by trying
  all of them. Keep the key and the list apart (key in the POS server's configuration, list in its database) and treat both as personal
  data.

## 11g · Voucher pack and rules for offline tills (`voucher.pack`, `rules.export`)

- `voucher.pack` — same paging as `member.snapshot` (`cursor`, `since`, `limit`). Each row: `codeHash`, `status` (`USABLE` / `REMOVED`),
  `type`, `value`, `expiresAt`, `memberId` (member vouchers), `freeItemProductCode`. The code itself is never sent: the till computes
  hex(HMAC-SHA256(UTF-8 bytes of the channel's voucher key, the code in upper case)) for the code it is given and looks it up. The voucher key
  comes with the phone key (Integrations → Channels → Offline member list). A member voucher used offline in two stores on the same night:
  the second sale is recorded without the voucher at sync and the case is written to the audit log.
- `rules.export` — what a till can apply itself while offline: `program` (currency, point value and rounding, base earn rate with category
  exceptions, redemption limits, discount cap, conflict mode), `tiers` (earn/spend multipliers and basket percentage per tier) and
  `campaigns` — campaigns running within the next 8 days whose conditions and rewards a till can evaluate (product, category, brand,
  family, tier, store, sales channel, basket/line amount or quantity, payment type; percentage or amount discounts, bonus points, points
  multiplier) and that use no member segments, hold-out group, usage limits or budget. Only campaigns for the calling channel are listed.
  Each entry is `{ "version", "campaign": { … } }`: `campaign` has the engine's own rule tree, `evaluationOrder` (the engine's order:
  item discounts, then basket discounts, then points; higher priority first) and `comparisonPool` (`null`: applied in order, and a
  campaign that cannot be combined stops the ones after it; `BEST_OFFER` or a group name: of the campaigns in the same pool only the one
  giving the customer the most applies). `version` changes whenever the campaign's rules change. Take a new export before `refreshBy`
  (24 hours) and do not apply an older one: a campaign stopped in between disappears from the next export. Schedules use the campaign's
  `timeZone` (an IANA or Windows time zone id; empty = UTC). Campaigns in `notExported` (code and reason only) are applied only when the sale is
  synced, as points. Send offline sales with the lines **before**
  loyalty discounts, as in real time: the engine re-evaluates at sync and records the result.

## 12 · Paying with points (redemption)
Points can be spent on **any channel** that is online. The flow is stateless — there is no reservation to manage:
1. **Inquire.** Send `campaign.inquiry` as usual. For a recognised customer the response contains `redemption` (PascalCase keys): `MaxPoints` / `MaxAmount` (the most the customer may spend on this basket today: balance, program minimum and
   "max share of the purchase" limits applied — the top of your slider), and — when you sent `pointsToSpend` — `Points` / `Amount` (what was applied) and `Payable` (the cash still due), `LineAmounts` (row → amount paid with points) and `Note` (why it was reduced).
2. **Value.** Points are always whole numbers; a point is worth the program's point value (e.g. 50 points = $5). A *point value multiplier* campaign ("spend points on denim: 2×") makes points worth more on the matching lines;
   points go to the most valuable lines first. Spending is calculated on the **discounted** basket. Points paid with do **not** earn points: base earning uses the cash actually paid.
3. **Pay.** Send `transaction.create` with `pointsToSpend` and a `LOYALTY_POINT` payment whose **`amount` is the money value** (`redemption.Amount`) next to your cash payment(s). Ino **re-quotes the basket** (campaigns, multipliers, balance, limits) and rejects with
   `409` if it no longer matches what you were shown (e.g. a campaign ended) — inquire again. The balance is checked under a customer lock, so concurrent sales cannot spend the same points twice; points are taken from the lots that expire first.
4. **Returns** restore the points like any other return — only for the returned lines: points are recorded per line at sale time, so returning a line gives back exactly the points that paid for it (a full return restores all). The cash refund for a line is its price minus discounts minus the money value of the points paid on it. Offline POS: redemption needs the API, so a sale made offline is simply completed without points.

## 13 · Vouchers in the basket, return quotes
- **Voucher:** send `voucherCode` with `campaign.inquiry` and `transaction.create`. Ino validates it (amount or percentage vouchers; free-item vouchers cannot be applied to a basket total), applies it **after campaign discounts and before points**, and returns
  `voucher: { Code, IsValid, Message, Amount }`. `transaction.create` re-prices the basket and rejects with `409` if the voucher is no longer valid; once the sale is saved Ino marks the voucher used. Points and base earning are calculated on what is left after the voucher.
- **Return quote** (`transaction.return.quote`, dry run) and the `refund` block of `transaction.return.commit`: `cashRefund`, `returnedGross`, `discountReversal` (discount that stops being valid when the remaining basket is re-priced), `pointsValue` (paid with points — returned as points, not cash),
  `voucherValue`, `spendPointReversal`, `earnPointReversal` and per-line `lines[]`. Which rewards survive a partial return is decided by re-pricing the remaining basket, so spend thresholds stay correct.

## 13b · Refer a friend (`referral.info`, `referral.apply`)
For point-of-sale systems and your own app. Add both to the channel mapping's `allowed_operations`. The program itself is designed in Power Apps ([`REFERRAL`](REFERRAL.md)).

`referral.info` with `{ "crm_customer_id": "...", "language": "en" }` returns the member's code, share link and invites (masked names):

```json
{ "enabled": true, "code": "7K2MQ9XT", "shareUrl": "https://shop.example.com/?ref=7K2MQ9XT", "title": "Invite a friend", "description": "...", "shareMessage": "...",
  "joined": 1, "waiting": 1, "rewarded": 2, "invites": [{ "name": "M***", "status": "WAITING", "joinedAt": "2026-11-03T10:00:00Z", "rewardDueAt": "2026-11-17T10:00:00Z", "rewardedAt": null }] }
```

`enabled: false` means the member cannot invite now (no live program, they do not qualify, or the invitation is hidden from them and they had no code before).

A program limited to a segment that is chosen by the members' own profile (purchases, age, city and so on) is a personal offer. `why.chosenBy` then says what was looked at, in the kinds of 13j; it is empty for a program open to everyone and `HAS_ORDER` for one open to
members with a completed order. The title, texts and milestones of such a program are empty for a member outside the segment, and when the invitation is hidden from a member in it; `hiddenBy` then says why:

| `hiddenBy` | Meaning |
|---|---|
| `PERSONAL_OFFERS_OFF` | The member switched personal offers off. A code they already had stays in the answer (`enabled: true`), without the promotion. |
| `UNDER_AGE` | A member known to be under 18. Do not promote the invitation. |
| `UNAVAILABLE` | The member's record or choice could not be read. Try again later. |

In all three cases a code already shared keeps working. Both fields are left out when there is nothing to say; a mapping of your own must name `hiddenBy` and `why` (as in the example mappings) to receive them.

When the program has milestone bonuses, `milestones` lists them: `[{ "invites": 3, "rewardType": "POINTS", "points": 1000, "label": null, "reached": false }]` (`rewardType` is `POINTS` or `VOUCHER`; `reached` is true once the member has the bonus). An empty list means the program has none.

`referral.apply` with `{ "crm_customer_id": "<the new member>", "referral_code": "7K2MQ9XT", "phone_verified": true }` right after the member is created. The result is `{ "ok": true, "held": false, "voucherCode": "REF-8QK2" }` or `{ "ok": false, "reason": "..." }`. Reasons: `INVALID_CODE`, `SELF`, `NOT_NEW`, `ALREADY_INVITED`, `NOT_ELIGIBLE`, `PROGRAM_OFF`, `PROGRAM_FULL`. A rejected code never blocks the membership. Send `phone_verified: true` only if you verified the phone yourself.

Calling it again with the same member and code returns the same result. Only members created in the last 24 hours with no orders count as new.

## 13c · Member panel on your own site (`member.session.create`, `<ino-loyalty>`)
A ready-made rewards panel for any site: balance, tier and progress, coupons, offers, recent activity, the invitation link and games. It is one script and one element; it draws inside a shadow root, so your styles and the panel's do not touch each other. English and Turkish.

**1. Allow it.** The member API is on; `Member:Enabled=false` (in Ino Cloud: the tenant setting `Member--Enabled`) switches it off. Add `member.session.create` to the channel mapping's `allowed_operations`.

**2. Your server asks for a member token** when it renders a page for a signed-in member (a normal signed channel call):

```json
{ "customerId": "5b0c1c5e-…", "allowGames": true }
```
```json
{ "member": true, "token": "imt1.eyJj….hR2…", "expiresAt": "2026-11-16T10:30:00Z", "reason": null }
```

- The token names that one member, lasts 30 minutes and only reads, apart from switching personal offers on or off (13j). With `allowVerification: true` the member can also change what the till may do on their phone number alone (13f). With `allowGames: true` it can also open the games you have published (a paid extra play spends the member's points); leave it out if the page should not offer games.
- `member: false` with `reason` `NOT_MEMBER` (not an active member), `NOT_ENABLED` or `NOT_CONFIGURED`: show nothing.
- Never put the channel key or secret in a page. The token is the only thing the browser gets.

**3. Put the panel in the page.**

```html
<script src="https://<engine>/widget/v1/ino-loyalty.js" async></script>
<ino-loyalty token="imt1.eyJj…" lang="en" accent="#1d5c4b"></ino-loyalty>
```

| Attribute | Meaning |
|---|---|
| `token` | The member token your server wrote into the page. |
| `token-url` | Instead of `token`: an address on **your own site** (same origin) that answers `POST` with `{ "token": "…" }` for the signed-in member. The panel calls it when it starts and again when the token has expired. |
| `lang` | `en`, `tr` or `auto` (the page's language). |
| `accent` | Your brand colour as `#hex`. |
| `view` | `panel` (default) or `balance` (a small pill for the header). |
| `api` | The engine address; by default the origin the script was loaded from. |

From code: `element.getToken = async () => "<token>"` (instead of `token-url`), `element.refresh()` after you know an order was placed. Events: `ino:ready` (`detail: { points, tier }`), `ino:error` (`detail: { status }`; 401 = the session ended), `ino:game` (messages of an open game, for example `game.completed`).

Without the element: `InoLoyalty.client({ api, token, getToken })` gives `summary()`, `referral(lang)`, `games()`, `gameSession(programCode)`, `logo()`, and for the till (13f) `tillPhone()`, `chooseTillPhone(level)` and `confirmTillPhone(code)`; they call `GET /member/v1/summary`, `/referral`, `/games`, `POST /member/v1/games/{program}/session` and `GET /member/v1/logo` with `Authorization: Bearer <token>`.

**What the browser can read.** Only that member's balance, tier, coupons, offers, recent point activity, invitation code and games. No name, phone, e-mail, member id or consent record; no wallet link. Coupon codes are shown to their owner, as on your account page.

**Pinning the script.** `GET /widget/v1/manifest.json` returns the current file name (`ino-loyalty.<hash>.js`, never changes) and its `integrity` value, for sites that load scripts with `integrity` + `crossorigin="anonymous"`. The plain name follows fixes by itself. The file of an earlier version (from 1.4.0) stays available under its own name after a release.

**If your site has a Content-Security-Policy,** allow the engine in `script-src` and `connect-src`, `blob:` in `img-src` (the logo), and the game address in `frame-src` if you offer games. No `unsafe-inline` is needed.

**Limits.** 600 requests a minute per client address; member traffic is counted apart from your channel calls and cannot slow them down. An answer for one member is reused for 30 seconds.

## 13d · The member's own Wallet card (`member.card.link`)
Two Apple Wallet cards exist. The **basic card** comes from the lasting `walletPassUrl` (it ends with the key that asked for it); its QR is the member number, which says who the member is but proves nothing. The **member's own card** comes from a link you ask for while the member is signed in; when your company has switched card codes on, its QR carries a secret code that is enough to earn and spend at a till without an SMS code.

```json
{ "customerId": "5b0c1c5e-…" }
```
```json
{ "url": "https://<engine>/wallet/apple/card/…", "expiresAt": "2026-12-24T10:10:00Z", "reason": null }
```

- Call it from your server when the signed-in member presses "Add to Apple Wallet", and send the browser there. The link works for 10 minutes and 3 downloads, and for 2 minutes once the card was downloaded; do not store it, e-mail it or put it in a page in advance. An installation that serves a single company may answer with a path (`/wallet/apple/card/…`): add your base URL.
- **Whoever opens the link holds the member's card.** Only ask for the member your own site has signed in, never for a phone number or e-mail someone typed.
- The key must name `member.card.link` among its permissions; a key with full access is refused. In-person channels are refused too. A link stops working when its key is revoked or loses the permission.
- `url: null` with `reason`: `NOT_ENABLED` (card codes are not switched on), `WALLET_OFF`, `NOT_MEMBER`: offer `walletPassUrl` instead. `ON_HOLD`: your staff ended the member's cards as stolen or misused and have not allowed new ones yet, or the member's phone number changed in the last 72 hours; ask the member to try again in a few days or to contact your customer service.
- At most 5 links in 10 minutes and 20 a day per member (`409`, `TOO_MANY_CODES`; the same answer when one key makes unusually many links). A member can hold 5 of these cards; the oldest then goes back to showing the member number.
- Adding this card replaces the basic card on the same phone. Opening the lasting link later puts the basic card back.

**A lost phone (`member.card.end`).** Offer the signed-in member "End my cards". The call takes the same `customerId` and ends every card of the member, the baskets a card opened at a till and the links that are still open:
```json
{ "ended": 2 }
```
- "Renew my card" is this call and then `member.card.link`.
- Tills that are connected refuse the old codes at once; a till working offline refuses them after its next `member.snapshot`. The phone's card goes back to showing the member number when it next updates.
- It works also while card codes are switched off. A key that names `member.card.link` may call it; a key that names only `member.card.end` can end cards but not give them. `404`: no such member.

**A printed card (`member.card.give`).** For members without an iPhone or an account on your site. The firm has them made in the Ino Console (Settings › Printed cards; or `ino console run cards.create-batch`) and printed; each has a QR code (`INO1.…`) under a scratch layer or in a closed envelope, and a serial number in plain sight. At the till:
1. `member.identify`, `member.verify.start` and `member.verify.confirm`: the member reads out the SMS code. The session of `customer.register.confirm` is as good.
2. Scan the new card and send `{ "requestId": "…", "verifySessionId": "…", "cardCode": "INO1.…", "storeCode": "S01", "tillId": "T2" }`, before the sale: a sale uses the session up.
```json
{ "serial": "P482913650174", "givenAt": "2026-12-25T10:10:00Z", "replacedCards": 1 }
```
3. Go on with the sale and the same `verifySessionId`. Next time, scan the card with `member.identify`, as any other card code.

- The member gets an SMS with the serial number, so that they notice a card somebody else linked. Compare the serial number of the answer with the one on the card, and never keep the code or print it.
- **A printed card recognizes the member and earns points; it does not pay by itself.** While the firm enforces identity checks, paying with points or a protected voucher answers `409` with `reason: STEP_UP_REQUIRED` and `methods: ["SMS"]` until the same session has an SMS code.
- A new printed card ends the member's earlier printed ones (`replacedCards`). Cards on phones stay.
- Cards are given only while the firm enforces identity checks (`400` before that). A printed card is read only at an in-person channel; a web shop or an app that sends its code gets `404`, as for an unknown card.
- No answer? Send it again: the same card for the same member gets the same answer, also after the sale.
- Refusals: `404` with `CARD_UNKNOWN` (not a card of this program); `409` with `CARD_ALREADY_GIVEN` or `CARD_BATCH_CANCELLED` (take another card), `STEP_UP_REQUIRED` or `SESSION_USED` (confirm the member with an SMS code first), `ON_HOLD` (the member's cards were reported stolen and the firm's office can allow new ones, or the member's phone number changed in the last 72 hours), `TOO_MANY_CODES` (five cards a day, or too many unknown cards at this store); `400` when the program does not give printed cards.
- Only at a till of an in-person channel, never queued. The firm switches it on; it is off by default. Companies that keep their members in their own CRM do not have this yet.

## 13e · A new phone number (`member.phone.change`, `member.phone.confirm`)
SMS codes go to the member's phone number, so changing it takes a code from both numbers. Offer it on your account page, for the member your site has signed in.

1. `member.phone.change` with `{ "requestId": "…", "customerId": "…", "newPhone": "+14155550143" }`: a code goes to the new number. Answer: `next: NEW_CODE`, both numbers masked, `expiresAt` (15 minutes, for the whole change). Each code is valid for 5 minutes.
2. `member.phone.confirm` with `{ "requestId": "…", "customerId": "…", "code": "123456" }`: the code from the new number. A code then goes to the old number: `next: OLD_CODE`. If that
   answer has a `reason` (`CODE_LIMIT`, `CODE_NOT_SENT`, `SMS_MISSING`), the first code counted but the second was not sent: call `member.phone.change` without a number.
3. `member.phone.confirm` with the code from the old number: `next: DONE`. The old number gets a notice.

- Lost the answer? Send the same request with the same `requestId`: it takes no second step and spends no try.
- `member.phone.change` without `newPhone` sends the code of the current step again, 30 seconds after the last one at the earliest.
- A refusal has a `reason`: `PHONE_INVALID`, `PHONE_SAME`, `CODE_WRONG`, `CODE_EXPIRED`, `CODE_WAIT`, `CODE_LIMIT`, `CODE_TOO_MANY` and `PHONE_EXPIRED` (start again), `PHONE_MOVED` (start again),
  `PHONE_TOO_OFTEN` (5 a day), `PHONE_TAKEN` (only after both codes), `SMS_MISSING`, `CODE_NOT_SENT`. `ASK_STAFF`: the member cannot use the old number, their cards are on hold, or staff are changing the number right now; send them to your customer service, who
  check their identity.
- **A number that belongs to another member gets the same answer, but no code arrives.** Tell every member: "No code? Contact customer service."
- While member verification is enforced, points and vouchers wait for 72 hours after the change (`SPENDING_ON_HOLD`). Say so before the member starts.
- The key must name `member.phone.change` among its permissions (it covers both calls); a key with full access is refused, and so are in-person channels. A channel can send 100 codes of each kind in
  10 minutes, for all its members together: limit how often one account can ask on your side. Companies that keep their members in their own CRM do not have these calls yet.

## 13f · The phone number alone at the till (`member.verification.self`, `/member/v1/till-phone`)
While member verification is enforced, a phone number alone shows nothing at a till. A member may decide otherwise for themselves, on your site or in your app, with one code. Only the member decides:
the code goes to the phone number on file, and no channel call can switch it on.

1. Your server calls `member.session.create` with `{ "requestId": "…", "customerId": "…", "allowVerification": true }` for the member your site has signed in. The key must name
   `member.verification.self` besides `member.session.create` (Console › Developers › API keys: "Members choose what tills accept"); a key with full access, an in-person channel and a call center are refused (`403`). The token lasts 30 minutes.
2. With the ready-made panel (13c, version 1.1.0 or later) there is nothing more to build: `<ino-loyalty>` shows an "At the till" tab when the token carries this right.
3. Or the page calls the member API with that token (`Authorization: Bearer imt1.…`):

| Call | Body | What it does |
|---|---|---|
| `GET /member/v1/till-phone` | – | What counts now. |
| `POST /member/v1/till-phone` | `{ "level": "POINTS" }` | More than now: sends a code, nothing changes yet. Less, or `NONE`: done at once, without a code. |
| `POST /member/v1/till-phone/confirm` | `{ "code": "123456" }` | Confirms exactly the choice the code was sent for. |

Every answer has `level` (what a till accepts under today's rules: `NONE`, `EARN`, `PRICES`, `POINTS`; each includes the ones before it), `phone` (masked), `until` (a year after the code, unless the firm set another period), `levels` (what can be chosen; while there is a `reason`, only what is allowed now and less), `renew` (a choice that ran
out and only needs a new code), `pending` and `pendingUntil` (a choice that waits for its code, 15 minutes; a code is valid for 5) and `reason` when nothing can be chosen: `NOT_OFFERED`, `NO_PHONE`,
`ON_HOLD`, `SMS_MISSING`. A refusal has a `reason` too: `CODE_WRONG`, `CODE_EXPIRED`, `CODE_TOO_MANY`, `CODE_LIMIT`, `CODE_NOT_SENT`, `CHOICE_EXPIRED` (choose again), `NOT_OFFERED`, `NO_PHONE`, `ON_HOLD`,
`SMS_MISSING`.

- `EARN`: the sale is the member's and earns. `PRICES`: also member prices and vouchers. `POINTS`: also paying with points, in as many sales in 24 hours as the firm allows (1 to 10, normally 3); after that the till asks for a code.
- At the till, `member.identify` with `mobilePhone` then answers `allowed` accordingly and `maskedName` (`H••• V•••`), so that the cashier can ask for the name. Send its `verifySessionId` with the sale; it is good for
  one sale. Where the program asks for an SMS code, the code is still needed.
- The company can tell a member once by SMS where to make this choice, after the member had to use a code at a till: the message carries the address of the member account from the verification settings and is not
  sent without one.
- The choice ends when the phone number changes, the member's cards are reported lost or stolen, memberships are merged, staff switch it off (they cannot switch it on), or the company stops enforcing verification. The member then chooses again.
- Companies that keep their members in their own CRM do not have this yet.

## 13g · The member's store purchases, "this was not me" (`/member/v1/till-sales`)
A member sees the till purchases recorded for them and can say that one was not theirs. It works with the same token as 13f (`allowVerification: true`) and also while the company does not enforce verification. The ready-made panel shows it
from version 1.2.0 as a "Purchases" tab; nothing more to build.

| Call | Body | What it does |
|---|---|---|
| `GET /member/v1/till-sales` | – | `sales` (newest first: the latest 20 completed till purchases of the last `days` = 90 days, and every one the member spoke up about) and `more` (`true`: there are older ones in these days). Each has `saleId`, `at`, `store`, `total`, `pointsEarned`, `pointsSpent` (what returns have not moved yet), `dispute` (`null`, `OPEN`, `DETACHED`, `KEPT`), `disputedAt`. |
| `POST /member/v1/till-sales/dispute` | `{ "saleId": "…" }` | Opens a case for the company and answers with that purchase. Said again, it answers with the case as it stands. |

- **No points move.** The company decides in Ino Console: it takes the purchase off the member (`DETACHED`) or leaves it (`KEPT`). `transaction.disputed` and `transaction.dispute_closed` tell your systems.
- What could be used again stops at once: the member's choice for the phone number alone (13f), and their wallet cards, unless Ino Loyalty recorded that something else than a card identified them for that purchase. The member can choose again and add a new card.
- Refusals: `404` with `UNKNOWN_SALE` (not a purchase in this member's list), `409` with `TOO_MANY` (ten cases in 90 days), `403` without the right in the token.
- A company that keeps its members in its own CRM has this too, once its Ino Loyalty pages in the CRM are up to date.

## 13h · Points later, with a code on the receipt (`claimCode`, `/member/v1/claims`)
Where the program enforces the check at the till, a purchase whose member was named but not confirmed is recorded for a guest. Its receipt can carry a code. The member signs in at home, types it and gets the points.

**At the till.** `transaction.create` then answers with three more fields. Print them; do not store them.

```json
{ "httpStatus": 200, "message": "Success", "transactionId": "…", "claimCode": "K7Q2-M9XD-4TRB-Q", "claimUntil": "2027-01-08T10:15:00Z", "claimUrl": "https://shop.example/account#ino-claim=K7Q2-M9XD-4TRB-Q" }
```

- The fields are there only if: the program enforces the check, this is a sale at a till, a member we know was named and not confirmed, the program gives points for the amount, and the company entered the address of its member account and did
  not switch the codes off. In every other answer they are missing.
- The same `requestId` sent again by the same channel answers with the same code until its points are taken. `claimUrl` is good for a QR code. The code stands after the `#`, so it reaches no server log.
- A channel with its own answer mapping adds the fields `claim_code`, `claim_until` and `claim_url` to its `transaction.create` answer.
- An offline till makes its own code (§11d).

**For the member.** The call works with the same token as 13f (`allowVerification: true`). The ready-made panel has the box from version 1.3.0 in the "Purchases" tab, and an address that ends in `#ino-claim=CODE` opens it filled in and then drops the code from the address. If your
members have to sign in first, bring them back to the full address, with the part after the `#`. `features.receiptClaim` in the summary says whether to show the box.

| Call | Body | What it does |
|---|---|---|
| `POST /member/v1/claims` | `{ "code": "K7Q2-M9XD-4TRB-Q" }` | Makes the purchase the member's. Answers `saleId`, `at`, `store`, `total`, `points` and `pendingUntil` (until then the points wait for a possible return; `null`: they can be used now). The same member gets the same answer again. |

- The member gets what the program gives for the amount. Points of campaigns, coupons and member prices are not given afterwards. If goods came back, only the rest counts.
- A code works for 14 days after the purchase and once. A member can take three purchases in 24 hours; ten wrong codes in 24 hours are the most.
- Refusals: `400` with `BAD_CODE` (mistyped, not counted), `409` with `UNKNOWN_CODE` (nobody has it, or it is used), `CODE_EXPIRED`, `SALE_RETURNED` or `TOO_MANY`, `404` with `NOT_OFFERED`, `403` without the right in the token.
- Afterwards the purchase is a member's like any other: `transaction.attributed` and `points.earned` tell your systems, and it shows in 13g.
- A company that keeps its members in its own CRM has this too, once its site key may let signed-in members use it (`member.verification.self`) and its Ino Loyalty pages are up to date.

## 13i · The code a member shows at a till (`/member/v1/till-code`)
A signed-in member shows a QR code on their phone and the till scans it: no SMS, no card. The company switches it on (Settings › Till verification, "Code on the member's phone"), after its tills can read codes that start with `INO2.`.

**On your site.** The ready-made panel has a "Your code" tab from version 1.4.0; there is nothing to add. It works with the same token as 13f (`allowVerification: true`), and `features.tillCode` in the summary says whether to show it. In a page or app of your own:

| Call | Body | What it does |
|---|---|---|
| `POST /member/v1/till-code` | – | Answers `{ "code": "INO2.…", "validSeconds": 60, "refreshSeconds": 30 }`. Draw `code` as a QR code (error correction M), ask again after `refreshSeconds` while the member looks at it, and take it off the screen after `validSeconds`. |

- Ask only while the code is on the screen, never in the background, and do not store, log or send the code anywhere else. The phone needs an internet connection.
- Count the seconds from the answer. The clock of the phone may be wrong.
- With the panel's script, `InoLoyalty.client({ api, token }).tillCode()` makes the call and `InoLoyalty.qr(code)` gives the squares to draw (25 rows of `true` / `false`; leave four empty squares around them).
- When a member reports a lost or stolen phone, also sign them out of your site on all their devices: a phone that is still signed in can show codes again once the report is settled. After "lost", codes come back when the member confirms an SMS code at a till; after "stolen", when your staff allow it.
- Refusals: `409` with `ON_HOLD` (the member reported a phone, a card or a purchase, or their phone number changed; an SMS code at the till or your staff can help) or `TOO_MANY_CODES`, `404` when the company does not offer it, `403` without the right in the token, `429` above 12 calls in a minute for one token.

**At the till.** Send the scanned text unchanged as `customerCode` or `cardNumber` of `member.identify`, with `entryMode: SCANNED`, exactly as a card code (§13d).

- The answer has `proofClass: K`, and `allowed` is what this basket may do. In the sale the code also counts where the program asks for an SMS code: earning, member prices, points and vouchers. More points than the program allows without an SMS code (`pointsWithoutCode`), the profile (`customer.get360`) and changes to it (`customer.create`), and a new card need the SMS code, on the same session. A member who has set up a passkey can confirm the code itself instead (13l), for the points and for `customer.get360`. Changing the member and giving a card always need the SMS code.
- A code opens one session, at one till. `409` with `CODE_EXPIRED` means it has ended, was used at another till or was read wrong: ask the member to show the code that is on the phone now. It never means that the person is not a member.
- If the answer got lost, scan or send the same code again at the same till within two minutes: the unused session comes back. The till is recognized by `tillId`, or by the operator if you send no till; without either, ask the member for the code on the phone now.
- `409` with `ON_HOLD`: identify the member another way and confirm with an SMS code. `403`: web shops and call centres cannot use these codes.
- A sale that waited in a till's queue counts as made with a card: it can earn, but points and vouchers are not taken without a connection.

## 13j · Why a member sees an offer, and personal offers on or off (`/member/v1/personal-offers`)
Turkish advertising rules (article 25/A) ask that a person who is shown an offer chosen by their profile can see what was looked at and change it. The ready-made panel does both from version 1.5.0; there is nothing to add. If you draw your own page, show both. It works with every member token.

`GET /member/v1/summary` carries for each offer:

| Field | Meaning |
|---|---|
| `personal` | The offer was chosen by the member's profile. An offer open to a tier or to every member is not personal. |
| `why.chosenBy` | What was looked at to choose it for this member. |
| `why.leavesOutBy` | What only leaves other members out of it. |

The kinds are `STATUS` (every member), `TIER`, `MEMBER_SINCE`, `HAS_ORDER` (a completed order, only for the invitation), `POINTS`, `PURCHASES`, `PRODUCTS`, `STORES`, `LIKES`, `GAMES`, `AGE`, `BIRTHDAY`, `GENDER`, `CITY`, `MARKETING` and `OTHER`. Treat a kind you do not know as `OTHER`. No segment name, limit or value is sent.

`personalOffers` in the same answer is `{ "on": true, "canChange": true, "reason": null }`. When it cannot be changed, `reason` says why: `UNDER_AGE` (a member known to be under 18 is shown no personal offer) or `UNAVAILABLE` (the choice could not be read; `on` is then `null` and no personal offer is shown). With `RECORD_UNAVAILABLE` the choice is on and can be switched off, but the member's record could not be read, so no personal offer is shown right now.

| Call | Body | Answer |
|---|---|---|
| `POST /member/v1/personal-offers` | `{ "on": false }` or `{ "on": true }` | `{ "offers": […], "personalOffers": { … } }`, the offers as they are now. 400 for anything but true or false; 409 with `reason` `UNDER_AGE` or `UNAVAILABLE`; 429 after 10 changes a minute. |

The choice also covers an invitation that goes to a segment chosen by the profile (13b). `GET /member/v1/referral` carries the same `hiddenBy` and `why` (null when there is nothing to say): a page of your own shows the reason next to the invitation and reads the invitation again after the choice changes. Ino's panel does this from version 1.6.0.

The choice holds for the offers and basket hints shown to the member on the panel and on your site through the Ino connector. It changes no price: a discount the member qualifies for is given at checkout and at the till as before. It does not cover e-mails and text messages; those follow the member's message permissions. From code: `InoLoyalty.client(…).personalOffers(true | false)`.

## 13k · A confirmation your app signs (`attestation.provider`, `attestation.assertion`)

Your own app can confirm its signed-in member and sign that. The till passes the signed text on. The till's API key needs no `verify:attest` permission, because the till adds nothing of its own.

**Set it up once.** Create a key pair on your server (ES256 on P-256, or RS256 with 2048 to 4096 bits). The private key never leaves your server. A person with the right to change the program adds the public key
and chooses which ways of confirming count, on the card "Confirmation by your own app" of the page Till verification, in Ino Console or in Power Apps. The ino CLI does the same for a program in Ino Console: `ino console run verification.provider` (`ino console describe verification.provider` shows the fields). After the first save the card shows the `audience`, a name that Ino makes for your program. Up to two keys can be active,
so you can change the key without a break. Removing a key, or switching the provider off, ends the baskets it confirmed at once.

**What your server signs** (a JWS in compact form):

```json
{ "alg": "ES256", "typ": "ino-verify+jwt" }
{ "aud": "ino:own-app:…", "jti": "8f0c2c1e-…", "member_code": "C-100482", "method": "passkey", "verified_at": 1798279200, "store": "S01" }
```

| Claim | |
|---|---|
| `aud` | the `audience` of your program, one value |
| `jti` | this confirmation's own id, 8 to 200 characters, a new one (random) every time. It is good once, in all channels together |
| `member_code` or `phone_number` | the member, one of the two. The number with its country code; a number that two members share is refused |
| `method` | `passkey`, `pin`, `sms`: up to the level of an SMS code. `app`: the level of the member's card, and never enough for the member's profile |
| `verified_at` | when the member confirmed, in seconds since 1970; at most 10 minutes ago |
| `store` | optional: the store this is for. The till's `storeCode` must be the same |
| `exp`, `nbf` | optional, respected when present |

The header may hold `alg`, `typ` and `kid`, nothing else. Sign only after the member did something at that moment (their passkey, their PIN, a tap on "confirm at the till"), never because the app is open.

**What the till sends:** `member.identify` with `{"storeCode": "S01", "attestation": {"provider": "own-app", "assertion": "eyJ…"}}` and no member code, phone number, card number or e-mail beside it. The answer is that of
every `member.identify`; send its `verifySessionId` with the sale.

| Answer | Meaning |
|---|---|
| 400 | the text is not valid, too old, for another program or another store, or something else was sent beside it |
| 403 | the program does not take confirmations from this provider, or not this way of confirming; or the channel is not a till |
| 404 | no such member |
| 409 `SESSION_USED` | this confirmation was already used: the app makes a new one |
| 409 `ON_HOLD` | the member reported their phone or card, or their number just changed: confirm with an SMS code |
| 409 `AMBIGUOUS_CONTACT` | two members share the phone number: name the member with `member_code` |
| 409 `TOO_MANY_CODES` | too many confirmations for this member or at this store in a short time: confirm with an SMS code |
| 409 `STILL_RUNNING` | the firm changed the settings at this moment: send the same request again |

If the answer got lost, send the same request again: the same channel, store and key get the unused session back. The confirmation is for a live sale. In `transaction.batch` a row that carries one is recorded without it.
It does not confirm the member's phone number. The signed text names the member: do not write it to a log.

## 13l · The member confirms the code with a passkey (`/member/v1/passkeys`)
The member confirms the code of 13i with their face, fingerprint or screen lock before it is shown. Such a code counts like an SMS code in the sale, also above the points the program allows without one, and the till may open the profile with it. A new card and a change of the phone number still need the SMS code.

**Switch it on.** Settings › Till verification, "Confirming on the member's phone", under the code on the phone. Name the website of each channel your members sign in through, up to five addresses for a channel. Its addresses must belong to one domain; the members' keys belong to that domain. If it changes, members set their phones up again. It is separate from any passkey sign-in of your own site.

**On your site.** The ready-made panel has it from version 1.7.0; there is nothing to add. If your page loads a fixed version of the panel's file, change it to 1.7.0 or later. It works with the same token as 13i, and `features.passkeys` in the summary says whether to show it. The member sets a phone up once with an SMS code. It counts 24 hours later, and the member gets an SMS that it was set up. In a page of your own:

| Call | Body | What it does |
|---|---|---|
| `GET /member/v1/passkeys` | – | The member's phones: `keys` (`id`, `name`, `createdAt`, `lastUsedAt`, `waitsUntil`, `here`, `renew`), `ready` (one can confirm now), `canAdd` and why not (`reason`), `site` (the domain). |
| `POST /member/v1/passkeys/code` | – | Sends the SMS code for setting up a phone. |
| `POST /member/v1/passkeys/options` | `{ "code": "123456" }` | What to pass to `navigator.credentials.create`. |
| `POST /member/v1/passkeys` | `{ "clientDataJSON": "…", "attestationObject": "…", "name": "My phone" }` | Keeps the new key. |
| `POST /member/v1/passkeys/challenge` | – | What to pass to `navigator.credentials.get`. |
| `POST /member/v1/passkeys/till-code` | `{ "id": "…", "clientDataJSON": "…", "authenticatorData": "…", "signature": "…", "userHandle": "…" }` | The answer of 13i with a confirmed code. |
| `POST /member/v1/passkeys/remove` | `{ "id": "…" }` | Takes a phone away. |

With the panel's script, `InoLoyalty.client({ api, token })` makes these calls and talks to the browser for you. The page must be on one of the addresses you named and must not be inside a frame.

**At the till.**

- Scan the code and call `member.identify` as in 13i. `confirmedByMember: true` in the answer says that the member confirmed it.
- `confirmOnPhone: true` in a refusal (`409` with `STEP_UP_REQUIRED`) says that this member can confirm on their phone now: ask them to do it, scan the code that appears, and go on with the new `verifySessionId`. The SMS code in `methods` works as before, so a till that does not know the field needs no change.
- A phone reported lost, a changed phone number, a phone the member takes away or staff ending all of the member's cards ends the open `verifySessionId` at once (`VERIFICATION_REQUIRED` with `session: expired`). Call `member.identify` again and go on with the new one.

## 13m · The member's PIN at the till (`member.verify.pin`)
The member sets a six-digit PIN on your site with an SMS code and types it at the till. In a sale it counts like an SMS code, also above the points the program allows without one, and the till may open the profile with it. A new card, a change of the member's details and the member panel still need the SMS code. This is not the method `PIN` of `attestation` (13k), which is a PIN of your own system.

**Before you use it.** The till needs a device on which the member types the PIN themselves, such as a PIN pad or a screen that faces them. The cashier never asks for the PIN and never types it. Do not store it, log it or print it, and mask it on the screen.

**Switch it on.** Settings › Till verification, "The member's PIN at the till"; SMS has to be connected, and till verification has to be on Watch or Required: while it is off, members cannot set a PIN. Then give a key of the till's channel the permission `member.verify.pin` by name. Full access does not include it, and whoever gives it confirms that the tills have such a device. A call-centre channel cannot have it. A channel with a mapping of its own needs the operation in its mapping, as in the example mapping.

**On your site.** The ready-made panel has it from version 1.8.0; there is nothing to add. If your page loads a fixed version of the panel's file, change it to 1.8.0 or later. It works with the same token as 13i, and `features.pin` in the summary says whether to show it. A PIN counts 24 hours after it is set, and the member gets an SMS that one was set. In a page of your own:

| Call | Body | What it does |
|---|---|---|
| `GET /member/v1/pin` | – | `set`, `setAt`, `waitsUntil` (counts from then), `renew` (has to be set again), `canSet` and why not (`reason`: `NO_PHONE`, `ON_HOLD`, `SMS_MISSING`), `phone` (masked), `codeUntil`. |
| `POST /member/v1/pin/code` | – | Sends the SMS code. |
| `POST /member/v1/pin` | `{ "code": "123456", "pin": "……" }` | Sets the PIN; an earlier one ends. If the answer got lost, read `GET /member/v1/pin` again: a new `setAt` says that it was set. |
| `POST /member/v1/pin/remove` | – | Takes the PIN away. |

A refusal has a `reason` in capitals: `BAD_PIN` (not six digits), `EASY_PIN` (too easy to guess, ask for another one), `CODE_WRONG`, `CODE_EXPIRED` and `CODE_TOO_MANY` (a new code is needed after these two), `CODE_LIMIT` (too many codes were sent to this number or member today), `CODE_NOT_SENT`, `NO_PHONE`, `ON_HOLD`, `SMS_MISSING`, `BUSY`, `NOT_OFFERED` (404: PINs or till verification are off). 429 is busy too: try again in a moment.

**At the till.**

1. `member.identify` as always (card, phone, member code). `verification.confirm_with_pin: true` in the answer of `campaign.inquiry`, or `confirmWithPin: true` in a refusal, says that this member has a PIN that works now. Only a key with the permission gets this field.
2. The member types the PIN: `POST /api/v1/{channel}/member.verify.pin` with `{ "requestId": "…", "storeCode": "S01", "tillId": "T2", "verifySessionId": "…", "pin": "……" }`.
3. The answer has the same `verifySessionId` with `confirmedByMember: true`, and `allowed` says what it is good for. `proofClass` does not change. Send the sale with it.

| Answer | Meaning |
|---|---|
| 400 `PIN_WRONG` | wrong PIN. `retryAfterSeconds`: the next try waits that long |
| 409 `PIN_WAIT` | too many wrong tries for this member; `retryAfterSeconds`. The first three wrong tries are free, then the wait grows from one minute to a day, and after ten wrong ones in a day the PIN waits until midnight UTC |
| 409 `PIN_NOT_SET` | no PIN that can be used now |
| 409 `TOO_MANY_CODES` | too many wrong PINs at this store or on this channel |
| 409 `STILL_RUNNING` | busy: send the same request again in a few seconds; nothing was counted |
| 400 without `reason` | `pin` is not six digits; nothing was counted |
| 403 | the key does not name the permission, or the channel is not a till |
| 404 | the `verifySessionId` has expired (start again with `member.identify`), or the program does not use PINs |

An SMS code works after each of them at once: go on with `member.verify.start`. If the answer got lost, send the same request again: a PIN that was right is not checked twice. One that was wrong counts as another try. A PIN is for a live sale: a row of `transaction.batch` that carries one is refused.
The PIN ends when the phone number changes, a phone or a card is reported lost, staff end all of the member's cards or the member takes it away. A `verifySessionId` that only the PIN confirmed then ends. One where the member also showed a card or gave an SMS code keeps that and loses what the PIN added; where that is not enough, the next call says `STEP_UP_REQUIRED`.

## 10 · OpenAPI

A machine-readable OpenAPI document is published at `/openapi/v1.json`. It lists only the partner contract
under `/api/v1/`:

- `POST /api/v1/{channelCode}/{operation}` — real-time operations (this document)
- `/api/v1/{channelCode}/webhooks/*` — webhook subscription management
- `GET /api/v1/{channelCode}/events` — event feed
- `GET /api/v1/meta/events` — event catalog
- `/api/v1/{channelCode}/jobs/*` — bulk jobs

Other routes the server answers (health checks, data feeds, platform connectors, wallet passes, the
`/partner/v1` surface) are not part of this contract and are not listed. The document has a `servers`
entry only when the server is configured with a public `https` base URL; otherwise use the base URL
you were given (§1). Operators can turn the document off entirely with `OpenApi:Enabled=false`.

Because the operation endpoint accepts a per-channel JSON body shape (see §1), the generated schema is
intentionally generic for `/api/v1/...` — this document, not the OpenAPI schema, is the source of truth
for request/response shapes.
