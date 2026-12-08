# 0039. A certificate for the data-protection key ring

- **Status:** accepted
- **Date:** 2026-12-08

## Context

ASP.NET Data Protection encrypts the secrets Pulse keeps: provider keys for
Replay (decision 0035) and webhook signing secrets (decision 0028). It also
protects the short-lived state of a GitHub sign-in. Its keys, the key ring,
live in the `data_protection_keys` table, so every API instance and worker
shares them.

The keys are stored as they are. One copy of the database, a backup, a
replica or a `pg_dump`, holds both the encrypted secrets and the keys that
open them. Encrypting the secrets then protects against reading one table, not
against losing the database. The threat model lists this as a residual risk.

## Decision

- A new setting, `Pulse:DataProtection:Certificate`, is the path of a PKCS#12
  (`.pfx`) file, with `Pulse:DataProtection:CertificatePassword` for its
  password. In Compose they are `PULSE_KEY_RING_CERTIFICATE` and
  `PULSE_KEY_RING_CERTIFICATE_PASSWORD`. The API and the workers read the same
  file, mounted read-only into their containers.
- With a certificate, Data Protection encrypts each new key with it before the
  key is stored (`ProtectKeysWithCertificate`). Reading a key needs the
  certificate's private key, which never enters the database.
- The file may hold several certificates. The one that became valid last
  encrypts new keys, and every one of them can decrypt
  (`UnprotectKeysWithAnyCertificate`). Rotating means adding the new
  certificate to the file and keeping the old one in it for as long as keys
  encrypted with it exist.
- Only RSA certificates with their private key count, because the keys are
  encrypted with RSA. A file without one, a missing file or a wrong password
  stops the service at start-up. The message names the setting and the path,
  never the password.
- Pulse does not check the certificate's dates or chain. A self-signed
  certificate is enough:

  ```bash
  openssl req -x509 -newkey rsa:3072 -nodes -days 3650 -subj "/CN=Pulse key ring" \
    -keyout key-ring.key -out key-ring.crt
  openssl pkcs12 -export -inkey key-ring.key -in key-ring.crt -out key-ring.pfx
  ```

- Unset, which is the default for `make up` on a laptop, the key ring is stored
  as before.
- A key vault (Azure Key Vault, AWS KMS) would need a cloud SDK and an account.
  A certificate file works anywhere, so it comes first.

## Consequences

- A copy of the database without the certificate opens no provider key and no
  webhook secret.
- The certificate becomes something the operator must keep. Losing it loses
  every value protected since it was set: provider keys must be entered again
  and webhook secrets rotated. Sign-ins in progress fail and are started again.
- Turning it on protects the keys made from then on. Keys made before stay
  readable in a copy of the database, and so do the secrets they protected. On
  an existing install, wait for the next key (Data Protection makes one every
  90 days), then rotate webhook secrets, enter provider keys again, and delete
  the older rows of `data_protection_keys`.
- `KeyRingCertificatesTests` covers reading the file and every way it can be
  refused. `KeyRingCertificateTests` covers, against PostgreSQL, keys stored
  encrypted, a second instance reading them with the certificate and failing
  without it, and rotation with a bundle.
