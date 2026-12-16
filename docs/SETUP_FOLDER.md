# Setup folder

## Setup folder (ino.yaml)

`ino init <folder>` writes a firm's setup as files; you edit them, `ino plan <folder>` shows the difference to a firm and `ino apply <folder>`
makes it. This document explains every field. Empty means "not set" (the engine's default applies). Choice fields take the option names below,
in capitals. Percentages are 0–100. Amounts are in the program's currency (`currencycode`). `ino.yaml` says which firm the folder was
written from, which sections it manages, and the catalogue codes the files refer to; `ino plan` reads it and you rarely change it.

A firm that works in Ino Console is set up with `ino apply` alone, also from nothing: it creates and publishes the program, writes the tiers, then
switches them on (CLI 0.16 or later). Only the translations stay in the Console. In a Power Apps firm the currency, returns, tier switches, links
and status are changed in Power Apps; `ino plan` lists them apart.

## Program settings (program/program.yaml)

Points and money:

| Field | Meaning | Values |
|---|---|---|
| `name` | Program name shown to members. | text |
| `pointvalue` | What 1 point is worth when a member pays with points. | amount, e.g. 0.01 |
| `currencycode` | The program's currency. | ISO code, e.g. TRY, USD, EUR |
| `currencysymbol` | Shown in messages. | e.g. ₺, $ |
| `pointnamesingular`, `pointnameplural` | What a point is called ("Star", "Stars"). | text |
| `roundingmode` | How point amounts are rounded to whole points. | BANKERS, HALF_UP, UP, DOWN |
| `minredeempoints` | Fewest points a member may spend at once. | whole number |
| `maxredeempercent` | Largest share of an order that points may pay. 50 = points pay at most half. | percent |
| `maxdiscountpercent` | Safety limit on all campaign discounts together, as a share of the basket. Not about points. Empty or 100 = no limit. | percent |
| `welcomebonuspoints` | Points a member gets once when Ino creates the membership (channel `customer.create`, SMS registration, Power Apps, storefront sign-up), with the program's expiry. Not for members brought over from another system or members who already existed. 0 or empty = none. | whole number |
| `welcomebonusrelease` | When the welcome points are given: `IMMEDIATELY` (on joining; also when empty), `AFTER_FIRST_PURCHASE` (when the first purchase is recorded; with `pointpendingdays`, when that purchase's points are released), `AFTER_DAYS` (`welcomebonusdelaydays` after joining). A waiting bonus is not in the balance until it is given; its expiry counts from that day. Changing the setting applies to members who join afterwards: a member already waiting keeps the rule they joined under (given at their first purchase, or on its day). | option |
| `welcomebonusdelaydays` | Days to wait with `AFTER_DAYS` (1–365). Without it, `AFTER_DAYS` gives the points on joining. | whole number |
| `shippingcost` | Average cost of one delivery. Reports only (free-shipping benefits are valued with it). | amount |
| `defaulttimezone` | Time zone for campaign dates and day boundaries. | IANA name, e.g. Europe/Istanbul |

Earning on every purchase (without a campaign):

| Field | Meaning | Values |
|---|---|---|
| `baseearnenabled` | Members earn on every purchase. Off = points come only from campaigns. | true, false |
| `earnpoints`, `earnperamount` | Rate: `earnpoints` for every `earnperamount` spent. 1 and 10 = 1 point per 10 spent. | numbers |
| `earnexcludedcategories`, `earnexcludedproducts` | Catalog codes that earn no base points (comma-separated; sub-categories included). | codes |
| `earnrateoverrides` | Category rates: `CATEGORY:points:amount;CATEGORY2:points:amount`. First match wins. | text |
| `pointpendingdays` | Points from a purchase wait this many days (for example the return period) before they can be spent. 0 = at once. | 0–365 |

Expiry. A validity in days works only with `expirymode: DAYS_AFTER_EARN`; with an empty mode points never expire, and `ino apply` refuses a
field the mode does not use:

| Field | Meaning | Values |
|---|---|---|
| `expirymode` | When points expire. | NEVER, DAYS_AFTER_EARN, END_OF_YEAR |
| `defaultpointvaliddays` | DAYS_AFTER_EARN: days a point stays valid. 365 = 12 months. | whole number |
| `expiryyearendmonths` | END_OF_YEAR: extra months after 31 December. | 0–120 |
| `expirynotifyenabled`, `expirynotifydays` | Wallet notice before points expire, and how many days before. | true/false, 1–365 |

Campaigns and publishing:

| Field | Meaning | Values |
|---|---|---|
| `conflictmode` | Campaigns that cannot be combined: the best one for the member, or the highest priority. | BEST_OFFER, PRIORITY |
| `programstatus` | Campaigns can be created only after the program is published. PUBLISHED publishes it on apply or promote: from then on the currency is fixed and it cannot become a draft again. Without it a new program starts as a draft. | DRAFT, PUBLISHED |
| `programdescription`, `programurl`, `programtermsurl` | Shown to members. | text, https addresses |

Returns (see "Return policy" in the Console or Power Apps for the full meaning):

| Field | Meaning | Values |
|---|---|---|
| `returntemplate` | Ready-made policy. Empty = BALANCED. The fields below apply only with CUSTOM. | CUSTOMER_FRIENDLY, BALANCED, STRICT, CUSTOM |
| `returnallownegative` | Spent points taken back may make the balance negative. | true, false |
| `returngracedays` | Extra days for points given back after a return that had already expired. | 0–365 |
| `returnvoucherreasons` | Return reasons that give back a voucher used as payment (comma-separated codes). | e.g. DEFECTIVE,WRONG_ITEM |
| `returndefaultbehavior` | Campaigns without their own return rule. | REEVALUATE, KEEP, PRORATE |

Tiers (the tiers themselves are in `tiers.yaml`). On a firm with members a change of `tiersenabled` or `tierentrymode` needs `--allow-member-impact`:

| Field | Meaning | Values |
|---|---|---|
| `tiersenabled` | Turns the tier engine on. | true, false |
| `tierentrymode` | A new member starts with no tier, or in the lowest one. | NONE, LOWEST_TIER |
| `tiergracedays` | Days a member keeps a tier after no longer meeting its rule. | 0–3650 |

SMS and Apple Wallet: `sms…` and `wallet…`/`applewallet…` fields. The provider credentials are never in the files; fields listed under
`needsTargetCredentials` must be set in the Console or Power Apps in each firm.

## Tiers (program/tiers.yaml)

`tiers:` lists the tiers, `benefits:` what each tier gives. A tier: `tiercode` (stable code, e.g. GOLD), `name`, `rank` (1 = lowest),
`color` (#RRGGBB), `description`, `gracedays`, `rule`.

`rule` is the condition to be in the tier, in the segment rule language (JSON). Example, at least 5,000 spent in the last 365 days:
`{"op":"AND","children":[{"field":"SPEND","cmp":"gte","values":[5000],"windowDays":365}]}`. Groups: AND, OR, NONE_OF, AT_LEAST (with `min`).
Common fields: SPEND, ORDER_COUNT, POINTS_EARNED (with `windowDays`), LIFETIME_POINTS, POINT_BALANCE, DAYS_SINCE_REGISTRATION. Comparisons:
eq, neq, gt, gte, lt, lte, between.

A benefit: `tier` (the tier's `tiercode`), `name`, `benefittype`, `value`, `categories` (optional catalog codes), and for vouchers `vouchertype`, `voucherexpirydays`, `grantfrequency`, `intervaldays`.

| `benefittype` | `value` means |
|---|---|
| EARN_MULTIPLIER | multiplier on earned points, e.g. 1.5 |
| SPEND_MULTIPLIER | multiplier on the value of spent points |
| BASKET_DISCOUNT_PERCENT | percent off the basket |
| VOUCHER | voucher amount or percent (`vouchertype` FIXED_AMOUNT, PERCENTAGE, FREE_ITEM; `grantfrequency` ON_ENTRY or EVERY_N_DAYS with `intervaldays`) |

Removing a tier or benefit that members hold needs `--allow-member-impact`; `ino plan` shows how many members move.

## Channel settings (channels/settings.yaml)

Per channel code: `backdateDays` (backdated sales: how many days back a sale may be dated, e.g. 7 for store tills that send late),
`walletPercent` and `walletCap` (share and limit of an order that wallet balance may pay). The file lists only channels the firm already has.

A channel comes with a connector (Ino Console → Connectors, or Power Apps → Integrations → Connectors) or with its first API key. On a test firm the sample channels
EXAMPLE_POS (a till system) and MODERN_ECOM (a web shop) open with their first key, for trying the API and `ino test run`:
`ino keys create --channel EXAMPLE_POS --name "Test till" --scopes customer.create,customer.get360,transaction.create,campaign.inquiry,events --save-profile tr-pos`
(`events` lets `ino listen` forward webhook events to your machine). Run `ino init`
again afterwards to get the channel into `channels/settings.yaml`.

## Webhooks (webhooks/webhooks.yaml)

Each endpoint: `name`, `description`, `host`, `urlSha256` (the full address is not kept in the file), `channelCode`, `events` (`all` or a
list), `signatureScheme`, `timeoutMs`, `maxConcurrency`, `maxBacklog`, `backlogMaxAgeHours`, `paused`. For a new endpoint `ino apply` takes the
address from `--webhook-urls` (a file of `INO_WEBHOOK_URL_<first 8 of urlSha256>=https://…`, else it asks) and writes the new signing secrets
to the file given with `--webhook-secrets`. On a live firm new endpoints start paused.

## Tests (tests/*.yaml)

Acceptance scenarios for `ino test run <folder>/tests --profile <channel profile>` (a test firm's API key). One file is one scenario: `name` and
`steps`. A step calls one channel operation (`ino api list`) with a `body`, checks the answer with `expect`, and may keep values with `save`.

```yaml
name: First order earns points
steps:
  - call: customer.create
    body: { fullName: Elif Yıldırım, mobilePhone: "+9055${digits}", email: "elif.${run}@example.com" }
    expect: { status: 200 }
    save: { member: customerId }
  - call: transaction.create
    body: { orderNumber: "ORD-${run}", customerId: "${member}", cart: { currentTotal: "1000", originalTotal: "1000", totalDiscount: "0",
            lineItems: [ { lineNumber: 1, sku: SKU-1, qty: 1, unitPrice: "1000", originalUnitPrice: "1000" } ] },
            payments: [ { type: CASH, amount: "1000" } ] }
    expect: { status: 200 }
  - call: customer.get360
    body: { mobilePhone: "+9055${digits}" }
    expect: { status: 200, pointBalance: 100 }
```

- `expect`: `status` is the HTTP status; other keys are paths in the answer (`a.b`, `items.0.code`), compared as values (100 = 100.0).
- `save`: `name: path` keeps a value from the answer for later steps as `${name}`, in `body` and in `expect` (`customerId: "${member}"`).
- Values: `${run}` is new on every run, `${digits}` is 8 digits that are new on every run (`+9055${digits}` is a 10-digit Turkish mobile number, new
  on every run, so each run makes a new member), `${uuid}` is a new GUID wherever it is written. A step without `requestId` gets a new one.
- Field names are the channel's (REALTIME_API.md §4); success is HTTP 200, `ResponseCode` comes only with errors.
- A failure names the step, the field and expected against actual; `ino logs tail --outcome failed` shows why the engine refused a call.

