# Security

## Reporting a vulnerability

This is a private repository operated by a single business owner. Report any security concern by
opening a private security advisory on this repository, or by contacting the repository owner
directly. Please do not open a public issue for a credential-exposure problem.

## Credential handling

| Credential | Storage | Notes |
| --- | --- | --- |
| Notion integration token | `%LOCALAPPDATA%\CoffeeMoon\StoreSync\credentials.dat`, encrypted with Windows DPAPI (`CurrentUser` scope) | Decryptable only while signed in as the same Windows account on the same machine. |
| Naver Commerce client id | Same file | |
| Naver Commerce client secret | Same file | Never transmitted. It is used locally as the bcrypt salt to derive `client_secret_sign`. |
| Seller account id | Same file | |

Guarantees enforced by the code and covered by tests:

- Credentials are **never** written to `settings.json`, the SQLite journal, log files, crash
  reports, or test fixtures. `InfrastructureTests.SettingsFile_NeverContainsCredentials` and
  `SecretStore_FileOnDiskDoesNotContainThePlaintextSecret` assert this.
- `StoredCredentials.ToString()` reports only which credentials are present, never their values, so
  an accidental string interpolation cannot leak one.
- Every logged message passes through `SecretRedactor`, which removes Authorization headers, bearer
  tokens, `client_secret_sign`, `access_token`, Notion token shapes (`ntn_…`, `secret_…`) and
  bcrypt-shaped values. Redaction is applied at the logging sink, not at each call site.
- Plaintext credential bytes are cleared from memory immediately after encryption or decryption.
- The settings window can replace or delete stored credentials; deletion overwrites the file before
  removing it.

## Transport security

- TLS certificate validation is left at the platform default. There is no override, no pinning
  bypass, and no configuration switch that can disable it.
- Every HTTP client has an explicit timeout (60 s for API calls, 10 s for public-IP lookup) and a
  15 s connect timeout, so a hung connection cannot stall the polling loop.
- Automatic redirects are disabled, so a redirect cannot move an authenticated request to another
  host.
- Only outbound HTTPS is used. The application opens no listening socket and requires no inbound
  port, webhook, public domain, or tunnel.

## Data handling

- SQLite access uses parameterized commands exclusively; no value or identifier is concatenated
  into SQL.
- Copy text arriving from Notion is treated as **plain text**. It is HTML-escaped and then passed
  through an allowlist sanitizer, so markup in a Notion field cannot become markup on the store
  page. `HtmlRenderingTests` covers script, iframe, object, form, event-handler, `javascript:`,
  `vbscript:`, `data:`, protocol-relative and entity-obfuscated payloads.
- Nothing received from Notion or Naver is executed. HTML is never rendered in a privileged browser
  control; the diff preview shows source text in a read-only text box.
- Backup reads are confined to the backup directory, so a stored path cannot be used to read an
  arbitrary file.
- Product-number values are validated as digit strings before being placed in a URL.

## Change safety

The application may modify exactly one field of one Naver product at a time:
`originProduct.detailContent`.

- Before every update, the proposed request is compared field by field against the payload built
  from the live read. If any other path differs — in either direction, including a removal — the
  update is aborted and the reason is written to Notion.
- Managed-region mode stores the preserved prefix and suffix with their SHA-256 hashes. If either
  no longer matches the live page, publishing stops and a template rebase is required rather than
  overwriting someone's manual edit.
- Full-page replacement is off by default and requires a per-product confirmation in which the
  operator types an exact Korean phrase.
- Dry-run mode is enabled by default on a fresh install.
- A pre-update backup of the complete product payload is written before every real update, and
  backups are never deleted by an application update or by uninstallation.

## Supply chain

- NuGet package versions are centrally pinned in `Directory.Packages.props` with transitive pinning
  enabled, so a transitive dependency cannot float to an unreviewed version.
- The SQLitePCLRaw stack is pinned forward past advisory GHSA-2m69-gcr7-jv3q.
- CI runs `gitleaks` over the full history on every push and pull request, with rules for the two
  credential shapes specific to this project.

## Known limitations

- **The installer is not code signed.** No certificate is available for this project, so Windows
  SmartScreen warns on first run. Verify the published SHA-256 checksum before installing. This is
  stated plainly rather than worked around.
- The application starts **after** the configured user signs in to Windows, not before. It cannot
  publish while the PC is off or while nobody is signed in.
- Naver authorizes calls by source IP. On a connection with a changing public IP, publishing halts
  until the new address is registered and a manual connection test succeeds.
