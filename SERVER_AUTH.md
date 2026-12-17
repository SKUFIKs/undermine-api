# Server authentication protocol v3

This document is the API contract for splitting trust between:

1. **Player ↔ UnderMine API** — the player's API bearer token.
2. **Client ↔ game server** — a short-lived proof bound to one server, one nonce and one
   proof `jti`.

The player's user bearer token must never be sent to a game server. A game server receives
only a `server_proof` issued by the API for its own `serverId` and challenge nonce.

## Identifiers and keys

- `serverId` is the existing numeric `server_manifests.id`, serialized as a decimal string
  (for example `"1"`). JSON numbers are also accepted by the API.
- Every game server has a persistent **Ed25519** key pair. Only the public key (raw 32 bytes,
  base64url or hex) is registered in UnderMine. The private key never leaves the game server.
- `serverKeyFingerprint` is lowercase hex SHA-256 of the raw 32-byte Ed25519 public key.
- A server may have several active keys during rotation. A revoked key can never be
  reactivated and its outstanding proofs are rejected.
- A fingerprint is globally unique and cannot be registered for another server.

### Admin management

All management endpoints require an admin JWT. Viewing requires `servers.view`; changes
require `servers.edit`.

| Method | Path | Description |
|---|---|---|
| `GET` | `/api/v1.0/admin/servers/{serverId}/auth-keys` | List active and revoked keys |
| `POST` | `/api/v1.0/admin/servers/{serverId}/auth-keys` | Register `{ "publicKey": "...", "label": "..." }` |
| `DELETE` | `/api/v1.0/admin/servers/{serverId}/auth-keys/{fingerprint}` | Revoke a key |

The web admin panel exposes the same operations in **Servers → Edit → Server auth keys**.

### Automatic server registration

The authmod generates the Ed25519 key pair on the game server at startup (when
`serverId` is configured) and uploads only the public key to:

```http
POST /api/v1.0/servers/{serverId}/auth-keys
X-Internal-Token: <ServerAuth__KeyRegistrationToken>
Content-Type: application/json
```

```json
{
  "publicKey": "base64url-32-byte-ed25519-key",
  "fingerprint": "64-char-lowercase-sha256",
  "label": "authmod-auto"
}
```

`fingerprint` is optional; when present the API verifies it matches the public key.
The API always stores the canonical base64url raw 32-byte key and its computed
SHA-256 fingerprint. Repeating registration with the same active key for the same
server is idempotent and confirms the stored key. A key registered for another server
or a previously revoked key is rejected (`AUTH_KEY_ALREADY_REGISTERED` /
`AUTH_KEY_REVOKED`).

The endpoint is authenticated by the shared `X-Internal-Token` (never by a user JWT):

- use `ServerAuth__KeyRegistrationToken` when configured;
- if it is empty, `ServerChat__InternalToken` is used as a compatibility fallback;
- when both are empty, automatic registration is disabled (`503
  SERVER_AUTH_REGISTRATION_DISABLED`).

### Public key lookup

Launchers and mods verify that a challenge's `serverPublicKey` belongs to the claimed
`serverId` using:

```http
GET /api/v1.0/servers/{serverId}/auth-keys
```

The endpoint returns only active keys of an active server:

```json
{
  "serverId": 1,
  "keys": [
    {
      "fingerprint": "64-char-lowercase-sha256",
      "publicKey": "base64url-32-byte-ed25519-key",
      "algorithm": "Ed25519"
    }
  ]
}
```

The authenticated server-list endpoints (`GET /api/v1.0/servers`,
`GET /api/v1.0/servers/{id}`) and client manifest (`GET /api/v1.0/servers/{id}/manifest`)
also expose the newest active key as top-level `serverPublicKey` and
`serverKeyFingerprint` (and in nested `config` for server details). The launcher forwards
these hints to authmod; if they are absent or stale, authmod falls back to
`GET /api/v1.0/servers/{id}/auth-keys`.

## Challenge (protocol version 3)

The game server sends a challenge to the client on connect:

```json
{
  "version": 3,
  "serverId": "1",
  "nonce": "<base64url 32 random bytes>",
  "serverPublicKey": "<base64url 32-byte Ed25519 public key>",
  "ephemeralPublicKey": "<base64url 32-byte X25519 public key>",
  "signature": "<base64url 64-byte Ed25519 signature>"
}
```

The Ed25519 signature is computed over the exact byte concatenation:

```text
UTF8(decimal serverId) || rawNonceBytes || rawEphemeralPublicKeyBytes
```

There are no separators. `nonce` is 32 raw bytes and `ephemeralPublicKey` is 32 raw bytes;
both fields are transmitted base64url-encoded without padding. Hex is accepted for
fixed-size binary inputs.

The client must:

1. Fetch/cache `/servers/{serverId}/auth-keys` (or a trusted server manifest) and check that
   `serverPublicKey` is registered for this `serverId` and its fingerprint matches.
2. Verify `signature` with Ed25519.
3. Never send the player's API bearer token to the game server.

## Issue a server proof

Feature negotiation is available anonymously:

```http
GET /api/v1.0/auth/server-assertion
```

```json
{
  "protocolVersion": 3,
  "supportedProtocolVersions": [3],
  "proofAlgorithm": "ES256",
  "proofTtlSeconds": 60,
  "jwksUrl": "/api/v1.0/auth/server-assertion/jwks",
  "requireChallengeSignature": false,
  "legacyUserTokenValidationEnabled": true
}
```

The client calls the API using the normal user bearer token:

```http
POST /api/v1.0/auth/server-assertion
Authorization: Bearer <user API token>
Content-Type: application/json
```

```json
{
  "serverId": "1",
  "nonce": "<base64url 32-byte nonce from challenge>",
  "serverKeyFingerprint": "<64-char lowercase hex>",
  "ephemeralPublicKey": "<base64url 32-byte ephemeral key from challenge>",
  "challengeSignature": "<base64url 64-byte server signature from challenge>"
}
```

The required fields are `serverId`, `nonce` and `serverKeyFingerprint`. The API verifies
that the fingerprint belongs to an active registered key of this server.

`ephemeralPublicKey` and `challengeSignature` are optional defense-in-depth fields: the
client already verifies the challenge locally, and when these fields are present the API
verifies the Ed25519 signature against the registered key too. Set
`ServerAuth__RequireChallengeSignature=true` to make them mandatory. The request always
rejects unregistered, revoked or foreign keys, inactive servers, banned accounts and reused
nonces.

Response:

```json
{
  "proof": "<compact ES256 JWT>",
  "tokenType": "server_proof",
  "serverId": "1",
  "nonce": "...",
  "jti": "...",
  "serverKeyFingerprint": "...",
  "algorithm": "ES256",
  "issuedAt": 1797429900,
  "expiresAt": 1797429960,
  "expiresIn": 60,
  "jwksUrl": "/api/v1.0/auth/server-assertion/jwks"
}
```

The client encrypts only `proof` to the game server and sends it instead of the user bearer
token.

## Proof format

The proof is a compact JWT signed with **ES256** using an API proof-signing key separate
from the symmetric user JWT key.

Header:

```json
{ "alg": "ES256", "kid": "server-proof-default", "typ": "JWT" }
```

Payload claims:

```json
{
  "iss": "<Jwt:Issuer>",
  "aud": "<serverId>",
  "sub": "<userId>",
  "UserId": "<userId>",
  "name": "<username>",
  "role": "<user role>",
  "typ": "server_proof",
  "token_version": 0,
  "server_id": "<serverId>",
  "server_key_fingerprint": "<64-char hex>",
  "nonce": "<base64url nonce>",
  "jti": "<unique proof id>",
  "iat": 1797429900,
  "nbf": 1797429900,
  "exp": 1797429960
}
```

The default lifetime is 60 seconds (`ServerAuth__ProofTtlSeconds`).

## Verify and redeem a proof

### Public JWKS

Servers may verify the API signature locally using:

```http
GET /api/v1.0/auth/server-assertion/jwks
```

The document contains P-256 public keys (`kty=EC`, `crv=P-256`, `alg=ES256`, `kid`, `x`,
`y`) and never contains private material.

### Single-use validation endpoint

Local JWKS verification proves the API signature, but it cannot enforce one-time use,
account bans, role changes, `token_version` revocation or key revocation. The game server
must therefore redeem the proof through:

```http
POST /api/v1.0/auth/server-assertion/validate
Content-Type: application/json
```

```json
{
  "serverId": "1",
  "proof": "<proof received from the client>"
}
```

The API verifies the ES256 signature, issuer, `typ=server_proof`, `aud=serverId`, nonce and
expiry, then atomically marks the proof `jti` as consumed and rechecks the server key,
server status and current account state (existence, ban, role, `token_version`).

Success:

```json
{
  "valid": true,
  "message": "Server proof is valid.",
  "userId": 42,
  "username": "steve",
  "role": "user",
  "serverId": "1",
  "nonce": "...",
  "jti": "...",
  "tokenVersion": 0,
  "issuedAt": 1797429900,
  "expiresAt": 1797429960,
  "consumedAt": 1797429902
}
```

A second redemption returns `409 PROOF_ALREADY_USED`. A proof issued for another server
returns `401 PROOF_WRONG_AUDIENCE`. A revoked key returns `403 AUTH_KEY_REVOKED`.

The game server must reject:

- a user bearer JWT (`401 WRONG_TOKEN_TYPE`);
- a proof with `typ != server_proof`;
- a proof with wrong `aud`/`serverId`;
- a nonce that does not match the challenge it issued;
- an expired proof or an already-consumed `jti`;
- a user who is banned, was deleted, or whose role/`token_version` changed.

The validation endpoint accepts only a `server_proof`; it never accepts a user token.

## Rate limits

| Policy | Default | Partition |
|---|---|---|
| `RateLimiting__ServerAssertions__PermitLimit` / `WindowSeconds` | `30` / `60` | user id |
| `RateLimiting__ServerProofValidation__PermitLimit` / `WindowSeconds` | `1200` / `60` | source IP |

Tokens and proofs are never written to logs.

## API signing key configuration

Recommended production configuration (Vault/env):

- `ServerAuth__ProofSigningKey` — base64 PKCS#8 P-256 private key or PEM;
- `ServerAuth__ProofSigningKeyId` — JWKS `kid`.

If the key is omitted, the API generates a P-256 key once and saves it in
`server_proof_signing_keys`, so multiple API replicas share the same signing key.

Other settings:

| Setting | Default | Meaning |
|---|---|---|
| `ServerAuth__ProofTtlSeconds` | `60` | Proof lifetime (10–300 seconds) |
| `ServerAuth__RequireChallengeSignature` | `false` | Require challengeSignature/ephemeralPublicKey at the API (client verification is always recommended) |
| `ServerAuth__LegacyUserTokenValidationEnabled` | `true` | Temporary legacy `/validate-token` compatibility |
| `ServerAuth__ProofRetentionHours` | `24` | Replay-protection row retention |
| `ServerAuth__CleanupIntervalMinutes` | `60` | Expired proof cleanup interval |
| `ServerAuth__MaxActiveKeysPerServer` | `5` | Active key limit for rotation |
| `ServerAuth__KeyRegistrationToken` | empty | Shared `X-Internal-Token` for automatic auth-key registration; falls back to `ServerChat__InternalToken`; minimum 32 characters when set |

## Migration and legacy mode

Old clients/servers that still send the user bearer token use the legacy
`POST /api/v1.0/validate-token`. This endpoint is deprecated, marked with `Deprecation:
true`, and controlled by `ServerAuth__LegacyUserTokenValidationEnabled`.

After all launchers and authmod servers support protocol v3, set
`ServerAuth__LegacyUserTokenValidationEnabled=false`: the legacy endpoint will return
`410 LEGACY_AUTH_DISABLED`. New clients and servers must never use `/validate-token` as
server authentication.

## Error codes

| Code | Typical HTTP | Meaning |
|---|---|---|
| `INVALID_SERVER_ID` | 400 | `serverId` is not a positive decimal id |
| `INVALID_NONCE` | 400 | Nonce is not 32 bytes |
| `INVALID_KEY_FINGERPRINT` | 400 | Fingerprint is not 64 hex chars |
| `INVALID_CHALLENGE_SIGNATURE` | 403 | Challenge signature missing or invalid |
| `SERVER_NOT_FOUND` | 404 | No such server |
| `SERVER_INACTIVE` | 403 | Server is not active |
| `AUTH_KEY_NOT_FOUND` | 403 | Fingerprint is not registered for this server |
| `AUTH_KEY_REVOKED` | 403 | Key was revoked |
| `NONCE_ALREADY_USED` | 409 | A proof was already issued for this server+nonce |
| `USER_NOT_FOUND` | 401 | Account no longer exists |
| `ACCOUNT_BANNED` | 403 | Account is banned |
| `WRONG_TOKEN_TYPE` | 401 | User bearer was supplied as proof, or vice versa |
| `PROOF_EXPIRED` | 401 | Proof lifetime elapsed |
| `PROOF_WRONG_AUDIENCE` | 401 | Proof belongs to another server |
| `PROOF_INVALID_SIGNATURE` | 401 | API signature is invalid or signing key unknown |
| `PROOF_NOT_FOUND` | 401 | Proof was not issued by this API |
| `PROOF_ALREADY_USED` | 409 | Proof `jti` was already redeemed |
| `PROOF_CLAIM_MISMATCH` | 401 | Signed claims do not match issued record |
| `ROLE_CHANGED` / `TOKEN_REVOKED` | 401 | Account state changed after issuance |
