---
name: ino-setup
description: Set up an Ino Loyalty program end to end with the `ino` CLI - read what is missing, ask the firm's business questions, write the setup folder, plan and apply it on the TEST firm, run the acceptance scenarios, check go-live readiness, and promote to the live firm only after the person approves. Use when someone says "let's set up our loyalty program", "configure Ino for our stores", "copy test to live", or asks what is left before going live.
---

# Setting up an Ino Loyalty program

Work on the **test firm** until everything passes. The live firm is changed only by `ino promote`, and only after the person has read the plan and typed the live firm's code. Never type that code for them (in `promote`, or as `--live-firm` in another command), and never run `promote` on your own initiative.

A firm works either in Ino Console or in Power Apps. "Console" below means the one the firm uses.

## 1. Read the state
- `ino login` (once per firm; the person signs in with their own Microsoft account). Writes on a test firm need `--scopes "offline_access docs:read integration:read integration:write connector:install"`.
- `ino setup --json` lists the steps (program, tiers, catalog, channels, campaigns, webhooks) and what each one is missing. Start from the first step that is not done.
- `ino doctor --go-live --json` says what blocks going live (approvers, signature version, IP limits, failing webhooks).

## 2. Ask the business questions (do not guess)
Ask the person, one topic at a time, and write down their answers:
- **Program:** point value in the firm's currency (`pointvalue`, `currencycode`), how long points stay valid (`expirymode` DAYS_AFTER_EARN with `defaultpointvaliddays`; an empty mode means points never expire), the largest share of an order points may pay (`maxredeempercent`; `maxdiscountpercent` is a different limit, on all campaign discounts together), rounding. `ino docs open Program settings` explains every field.
- **Tiers:** names, how a member gets in (spend or orders in a window), grace days when a member falls below, what each tier gives (point multiplier, extra discount, vouchers on entry or every N days).
- **Returns:** whether points earned on returned items come back.
- **Channels:** which systems send sales (web shop, store tills through a central server), how many days late an offline sale may arrive, how much of a balance a till may spend offline.
- **Webhooks:** which systems need events (CRM, marketing tool) and which events.
Use the firm's language and currency (the `currencycode` in `program.yaml`) in your answers, names and test data; test members get fictional names.

## 3. Write the folder, plan, apply
- `ino init ino-setup` writes the firm's current setup as files (`program/program.yaml`, `program/tiers.yaml`, `channels/settings.yaml`, `webhooks/webhooks.yaml`). Edit those files; do not create other formats.
- Webhook URLs are secrets: the folder keeps only `host` and `urlSha256`. For a new endpoint put its URL in a file the person keeps (`INO_WEBHOOK_URL_<first 8 of urlSha256>=https://…`) and pass `--webhook-urls`. Signing secrets of new endpoints go to `--webhook-secrets <new file>` (mode 0600); never print them.
- `ino plan ino-setup` shows every difference and changes nothing. Read it back to the person in plain words.
- `ino apply ino-setup` writes the test firm as the signed-in person (each change is in the Console → Developers → audit log).
  - Tier changes that move members or issue vouchers show a preview first ("12 members: Downgrade → SILVER", "300 vouchers, up to 6,000 face value"). Show the preview to the person; add `--allow-member-impact` only after they agree.
  - Removing a tier or benefit makes it inactive (history stays); a removed tier with members locked in it is refused.
  - Fields `apply` cannot write are listed with where to change them: tell the person.
  - In a firm that works in Ino Console, `ino apply` does all of it: the first program, currency, returns, tier switches (`tiersenabled`, `tierentrymode`, `tiergracedays`) and publishing (`programstatus: PUBLISHED`). Do not send the person to the Console for these. Publishing is final (the currency is fixed, no draft again): say so in the plan summary and publish only when they agree.
- Run `ino plan ino-setup` again: it should say "No changes."

## 4. Acceptance scenarios
- Write scenarios in `ino-setup/tests/*.yaml` for the person's real cases: earning on an order, spending points, a return, an offline (backdated) sale, entering a tier.

```yaml
name: Earn on a first order
steps:
- call: customer.create
  body: { fullName: Elif Yıldırım, mobilePhone: "+9055${digits}", email: "elif.${run}@example.com" }
  expect: { status: 200 }
  save: { member: customerId }
- call: transaction.create
  body: { orderNumber: "ORD-${run}", customerId: "${member}", cart: { currentTotal: "1000", originalTotal: "1000", totalDiscount: "0", lineItems: [ { lineNumber: 1, sku: SKU-1, qty: 1, unitPrice: "1000", originalUnitPrice: "1000" } ] }, payments: [ { type: CASH, amount: "1000" } ] }
  expect: { status: 200 }
- call: customer.get360
  body: { mobilePhone: "+9055${digits}" }
  expect: { status: 200, pointBalance: 100 }
```
- `ino docs open "Tests (tests/*.yaml)"` explains the format; `ino api describe <operation>` shows each operation's body. Success is HTTP 200 (`ResponseCode` only comes with errors). `${run}` and `${digits}` are new on every run (use `${digits}` in phone numbers so each run makes a new member), `${uuid}` is a new GUID; `save` keeps a value for later steps as `${name}`; a missing `requestId` is added.
- `ino test run ino-setup/tests` runs them with the channel profile (a test firm's API key; `ino keys create --channel <code> --save-profile <name>`). A failure names the step, the field, and expected vs actual. Use `ino logs tail --outcome failed` to see why the engine refused a call, then fix the setup (not the expectation) when the setup is wrong.

## 5. Campaigns, segments and connectors
- Campaigns and segments are not in the setup folder. With the remote MCP (`ino agent setup --client claude-code --remote`, sign-in with `loyalty:read drafts:write` too) use `ino_campaign_draft` and `ino_segment_draft`: they write drafts; read them back with `ino_campaign_get` and `ino_segments_search`. Never say a draft is live.
- In a firm that works in Ino Console the rest is done from here too, after one sign-in: `ino login --full`.
  - Whatever Ino Console can do, `ino console` can do: `ino console list [area]`, `ino console describe <operation>` (values, filters, body), `ino console run <operation> name=value … --data @body.json`. Do not send the person to the Console for something in that list. Read first (most changes need the `rowVersion`, `version` or `contentVersion` of the current state), tell the person what will change, then run it. The same operations are in the remote MCP as `ino_console_operations`, `ino_console_read` and `ino_console_change` (changes on test firms only).
  - The person runs these themselves, never you: approving or rejecting, anything that asks for a secret or answers with one (`--output` file), members' personal data, erasure requests. Giving roles is only in Ino Console.
  1. `ino campaigns approval <code>` shows what would run and its content version; show it to the person, then `ino campaigns submit <code> --version <n>`.
  2. Another person with the Campaign Approver role approves it (`ino campaigns approve <code> --version <n>` with their own sign-in, or the Console). Never approve for them.
  3. `ino campaigns start <code>` starts it, `ino campaigns pause <code>` stops it, `ino campaigns list` shows what runs.
  - `ino segments on <code>` switches a segment on and counts its members; `ino segments list` shows them. A segment must be on and counted before a campaign can use it.
- In a Power Apps firm approval, start and segment switches are done there.
- A connector comes from Ino Hub into each environment: `ino hub search`, then `ino hub install <hub id>`. A marketing tool is then connected with the firm's own account: `ino console describe marketing.official-connect`, and the person runs it and types the account's key when it asks (or does it in the Console → Connectors); the key never goes in this conversation. Which members it gets and sending the existing ones: `marketing.audience-*` and `marketing.import-*`.

## 6. Go live
- `ino doctor --go-live` must show nothing blocking. Fix approvers and roles in the Console; the person does that.
- `ino login` on the **live** profile with `--scopes "offline_access docs:read integration:read integration:write:live"` (the token lasts 15 minutes).
- `ino promote ino-setup --to <live profile>` shows the plan and the member preview for the live firm, then asks the person to type the live firm's code. API keys and secrets are never copied: create live keys with the person. New webhook endpoints start paused on the live firm; the person resumes each in the Console → Developers after checking its receiver.
- A campaign that works on the test firm goes to the live firm as a draft with `ino campaigns promote <code> -p <test profile> --to <live profile>`; the person types the live firm's code. Then it is submitted, approved by another person and started there, as in step 5.
