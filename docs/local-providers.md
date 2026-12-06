# Local provider setup and acceptance

Status26/11/2026: no AI or SMTP credential exists; no real provider request or external notification was sent. Test VAPID keys were generated into backend User Secrets, not Git. Provider acceptance remains BLOCKED_ENV until configuration and an explicitly enabled owned test runtime/profile are available. An in-app inbox row, SMTP acceptance and device receipt are different assertions.

## Configuration loading

`src/BrewForge.Api/Program.cs` loads standard ASP.NET configuration, then (outside Testing) optional `appsettings.Local.json`, Development User Secrets, then environment variables. Environment variables win. User Secrets ID is `BrewForge.Api.Local`. Testing skips Local.json and User Secrets; ordinary API tests substitute model/mail/push adapters. Do not put credentials into FE, `VITE_*`, tracked JSON, CLI transcripts or reports. User Secrets is local plaintext storage under the current user's profile, not a production secret vault.

Use `dotnet user-secrets set` against `src/BrewForge.Api/BrewForge.Api.csproj` in a private local terminal, or import a private JSON object through stdin. Do not paste secrets into chat. Example keys below contain placeholders only. `.NET` environment equivalents replace `:` with `__` (for example `Llm__ApiKey`); there is no custom guessed provider variable.

| Channel | Implementation and exact keys | Required / behavior |
| --- | --- | --- |
| AI recipe draft | `OpenAiRecipeDraftModel`: `Llm:BaseUrl`, `Llm:ApiKey`, `Llm:Model`, `Llm:JsonMode`, `Llm:TimeoutSeconds` | OpenAI-compatible POST `/chat/completions`. API key and model required; default API root `https://api.openai.com/v1`. `StructuredOutput` uses strict `json_schema`; `JsonObject` includes the schema in the prompt and validates the returned object locally (for compatible services without Structured Outputs). Model must support the selected mode. No model/key is fabricated. Default timeout30s. |
| Email | `SmtpEmailSender`: `Email:From`, `Email:FromName`, `Email:Host`, `Email:Port`, `Email:Username`, `Email:Password`, `Email:EnableSsl`, `Email:PickupDirectory` | SMTP, default587/TLS enabled. `From` and Host or PickupDirectory enable channel. Provider-specific credentials/TLS policy come from the operator. Nonempty PickupDirectory overrides SMTP and writes local `.eml`; this is local integration, never external delivery. Set it empty for real SMTP. |
| Web Push | `WebPushSender`: `WebPush:Subject`, `WebPush:PublicKey`, `WebPush:PrivateKey`, `WebPush:TtlSeconds` | Direct Web Push/VAPID, not inherently paid. Subject mailto/https; uncompressed P-256 public point65bytes and private scalar32bytes encoded base64url. Default TTL86400s. Public key is exposed by authenticated push-config; private key remains BE-only. Browser supplies its own endpoint/p256dh/auth subscription, which must not enter public reports. |

Placeholder import shape (do not import without replacing placeholders privately):

```json
{
  "Llm:BaseUrl": "https://<OPENAI_COMPATIBLE_PROVIDER>/v1",
  "Llm:ApiKey": "<SERVER_SIDE_API_KEY>",
  "Llm:Model": "<SUPPORTED_MODEL>",
  "Llm:JsonMode": "<StructuredOutput_OR_JsonObject>",
  "Llm:TimeoutSeconds": 30,
  "Email:From": "<VERIFIED_SENDER>",
  "Email:Host": "<SMTP_HOST>",
  "Email:Port": 587,
  "Email:Username": "<SMTP_USERNAME>",
  "Email:Password": "<SMTP_PASSWORD>",
  "Email:EnableSsl": true,
  "Email:PickupDirectory": ""
}
```

Do not replace the generated VAPID keys with placeholders. To generate keys only when none exist:

```powershell
dotnet run --project tools/BrewForge.ProviderSetup -- mailto:<CONTROLLED_TEST_OPERATOR_ADDRESS>
```

The helper refuses to overwrite either existing VAPID key, retains other User Secrets, prints no key and contacts no provider. Key rotation invalidates existing browser subscriptions, so keep the test pair for resumption.

## Safe runtime before delivery

Use a generated loopback `brewforge_test_<UUID>` and private browser profile. Set startup/migration and scheduler options only on that explicitly isolated process; never change real `.env`/launch settings to bypass a shared runtime guard. `Scheduler:NotificationIntervalSeconds=0` prevents automatic dispatch; pilot/reminder intervals must also be0. Keep shared API5113 unchanged while its Development startup has `Database:InitializeOnStartup=true` / seeding enabled. No schema change is required by the provider configuration patch, but startup still reapplies scripts and seeds, so restarting it remains blocked under the current task's shared-DB rule. Admin-approved startup/migration separation is needed before deployment.

## Acceptance when operator configuration is ready

AI: use RD_SPECIALIST and a new owned DRAFT version, short synthetic description. UI generate-draft -> BE -> real adapter -> provider -> schema/parser -> UI. At most3 initial requests total; log timestamp/correlation if available, never request headers/prompt internals. Wrong-role403 must precede model call. The generator's persistence follows its actual contract; inspect returned draft/version and refetch before describing it as an unsaved suggestion. Cancellation/rate-limit/timeout remain isolated regressions, not deliberate paid failures. The current adapter does not preserve provider request IDs in its response, so do not invent one.

Mail: controlled recipient is held in private test state; operator approved at most2 emails, subject containing runId. No send is authorized until configuration is available and operator resumes delivery. Trigger a fixture-owned business event through the official API/UI, identify its notification ID and intended recipient before dispatch. Dispatcher is a batch service, not a recipient allowlist: never run it over a shared/demo queue or queue containing other recipients. Record enqueue, SMTP accepted and user-confirmed inbox/spam separately. The user will inspect the inbox; do not request their mailbox password. Never publish token-bearing links. Worker retry/restart and invalid-recipient cases belong on isolated/local transports.

Push: authenticated `GET /api/v1/push/config` and `/api/v1/me/push-subscriptions` subscribe/mine/unsubscribe operations are separate from in-app notifications (see controller for exact routes). Use `/push-worker.js` on localhost or HTTPS, a fresh owned browser profile and explicit permission gesture. Verify subscription creation, targeted event, provider result, actual `getNotifications()`/device display and click route/authorization separately. Provider201/202 is not proof of visual receipt. No closed-browser/offline claim without observing it. Headless/OS limitations must be reported. Current worker click focuses an existing app window or opens `/`; it does not implement resource-specific deep linking. FE now detaches the browser subscription on explicit sign-out and before fresh login, closes existing notifications and attempts server removal with the captured old identity; local cleanup survives remote refusal. Adapter regressions cover this, not real provider delivery. Forced expiry/other-tab identity interleavings still need acceptance. No outbound notification was used to prove these source findings.

## Ready data and resumption

Private ledgers under FE `e2e-private/provider-20261126-*` contain owned rollout and historical-upgrade IDs without credentials. Test77 resumes the retained rollout graph;78 prepares/resumes two distinct pilot decisions after27/11 00:00 UTC+7;79 checks a genuine pre020 fixture upgraded in a separate retained test DB. Mail/push/AI real E2E are not marked PASS by those tests. Never restart a generic test factory and call its fake provider a live integration.
