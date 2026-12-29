# Security policy

## Reporting a vulnerability

Report it privately through GitHub: on the repository's Security tab, choose [Report a vulnerability](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/security/advisories/new). Do not open a public issue, pull request or discussion about a suspected vulnerability.

Say which version is affected, what happens, what an attacker or a fault would need, and how to reproduce it. Use made-up values: do not include keys, tokens, connection strings, stored audit records or personal data.

## Supported versions

A fix is made in a new version. Only the newest version on [nuget.org](https://www.nuget.org/packages/EccentricWare.Web3.Auditing) is supported, so upgrade to get a fix. Earlier versions are not patched.

## What the package does not guarantee

Some limits are stated on purpose, for example that the identifier backstop is a typo guard and not a security control, that a receipt can be created by any code in the process, and that stored records are not tamper-evident. [What is not guaranteed](docs/concepts.md#what-is-not-guaranteed) lists them. A way past what the pages do promise is worth reporting.
