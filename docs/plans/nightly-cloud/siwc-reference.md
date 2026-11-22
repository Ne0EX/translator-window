# Sign in with ChatGPT: implementation reference

Read 2026-11-23 from developers.openai.com/siwc (token-sharing-open-source pages, UI/UX guidelines) and
`https://auth.openai.com/.well-known/openid-configuration`. The sign-in page was truncated: points marked (unconfirmed)
need a recheck before coding.

## Endpoints

| Use | URL |
|---|---|
| Authorize (system browser) | `https://auth.openai.com/api/accounts/authorize` |
| Token / refresh | `https://auth.openai.com/api/accounts/oauth/token` (form POST) |
| Revoke | `https://auth.openai.com/api/accounts/oauth/revoke` |
| Models | `GET https://api.openai.com/v1/models` (keep `visibility == "list"`, server order, show `display_name`, send `slug`) |
| Inference | `POST https://api.openai.com/v1/responses` |

No registration or end-session endpoint. PKCE S256 only. Public client (`token_endpoint_auth_method none`).

## Sign-in

- First sign-in: `client_id=dynamic_agent_client`, `agent_name_hint=Tsuzuki` (same in every install),
  `ext_agent_host_id` (stable per install, `urn:uuid:`), `response_type=code`, `redirect_uri`, `scope`,
  `resource=https://api.openai.com/v1`, fresh `state`, `nonce`, `code_challenge_method=S256`, `code_challenge`.
- Scope: `openid profile email offline_access resource.invoke chatgpt.tokens.use.direct`.
- Redirect: `http://127.0.0.1:<port>/auth/callback` (127.0.0.1, not localhost). Start the listener first.
- Callback carries the issued client ID (`oaiapp_...`); persist it per account. Parameter name (unconfirmed).
  No issued ID → registration incomplete.
- Exchange: `grant_type=authorization_code` (unconfirmed, implied), issued `client_id`, `code`, `code_verifier`,
  `redirect_uri`, `resource`. `invalid_grant` → discard code, restart.
- Check the granted `scope` contains `chatgpt.tokens.use.direct`; otherwise keep sign-in, disable plan use, offer API key.
- Reauthorize: saved issued client_id, same host ID, no `agent_name_hint`, `id_token_hint` (+ `login_hint`). Reject a
  different returned client_id. Redact URLs with `id_token_hint` from logs.
- One credential record per account `sub`; never mix client IDs and tokens.

## Tokens

Access 3600 s. Refresh 30 days, rotates on each refresh (store the newest). Refresh: `grant_type=refresh_token`, issued
`client_id`, `refresh_token`, `resource`; omit scope. Serialize refreshes. Terminal refresh codes: `invalid_grant`,
`invalid_refresh_token`, `token_expired`, `refresh_token_expired`, `refresh_token_invalidated`, `refresh_token_reused`
→ clear tokens, redo OAuth with saved client ID. Never erase on transient network errors.

Storage: protected local storage (DPAPI), never logs/URLs/source control/analytics.

## Sign-out

Stop requests → POST revoke `token=<refresh>`, `token_type_hint=refresh_token`, `client_id` (empty 200 even if already
invalid; retry 5xx with backoff) → clear access/refresh/ID tokens. Keep client mapping and host ID. If revocation is not
confirmed, say so and point to ChatGPT Settings to disconnect.

## Responses request

`store:false`, `stream:true`, `input` array, `instructions` for the system prompt (role `system` items rejected), no
`previous_response_id`. Omit: background, conversation, max_output_tokens, max_tool_calls, metadata, moderation,
multi_agent, prompt, prompt_cache_retention, safety_identifier, temperature, top_logprobs, top_p, truncation, user.
Success only on `response.completed`; handle `response.failed`, `response.incomplete`, interrupted stream. No retries in SDK.

## Errors

| Code / status | Action |
|---|---|
| 401 / 403 / 503 before stream (`{"detail":..}`) | identity/scope; policy/region; backoff |
| `subscription_sharing_user_not_eligible` 403 | explain, no OAuth loop |
| `subscription_sharing_usage_limit_exceeded` 429 | pause, "Usage limit reached" + Manage usage |
| `subscription_sharing_usage_unavailable` / `_user_unavailable` 503 | keep credentials, bounded backoff |
| `subscription_sharing_unsupported_capability` 400 | fix `error.param`, never resend same body |
| `subscription_sharing_route_not_supported` 403 | wrong endpoint |
| `subscription_sharing_invalid_user` 401 | re-sign-in only after confirmed revocation/terminal refresh |
| `chatpass_v2_scope_not_authorized`, `chatpass_v2_invalid_authorization_context` 403 | config; no retry |

Never switch billing silently.

## Required UI strings

- Button: "Continue with ChatGPT" (approved formats on /siwc/website — unconfirmed artwork rules).
- First sign-in only: "You’re using your ChatGPT plan" … "Got it".
- Settings offer: "Use your ChatGPT plan" / "Complete eligible AI requests in this app with usage included in your
  ChatGPT plan or credits balance." / "Continue with ChatGPT".
- Indicator: "Using ChatGPT plan" + "Manage usage" → `https://chatgpt.com/settings/usage`.
- Limit: "Usage limit reached" / "Review your plan or this app's limit in ChatGPT settings." / "Manage usage".
- Sign-out wording unspecified ("Sign out").

Plus users share one five-hour limit across all apps.

## Still to read before coding

`/siwc/request-client-id` (open-source eligibility, licence, form), `/siwc/website` (button artwork), sign-in sections on
ID-token validation and the callback parameter carrying the issued client ID.
