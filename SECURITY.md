# Security Policy

## Supported versions

| Version | Supported |
|---|---|
| 0.9.x | Yes |
| 0.8.x and earlier | No — .NET 8 is end-of-support; upgrade is required |

## Reporting a vulnerability

Please report privately through GitHub's **Security → Report a vulnerability** flow for
`AkiroMusic/AkiSpace`. Do not open a public issue containing credentials, nonce values,
personal paths or machine-specific settings.

Include the affected version/commit, Windows build, clone mode, reproduction steps and
whether the issue requires local code execution or an elevated prompt. Do not test against
third-party systems or accounts.

## Credential handling

- Never commit passwords, nonces or DPAPI blobs. Test fixtures must be generated at runtime.
- The clone password is stored DPAPI-encrypted for the current user; an unreadable blob is
  treated as unavailable and re-prompted, not used as a literal password.
- Historical commits are immutable evidence: removing a credential from current source does
  not revoke it. Rotate the affected account password first. History cleanup
  (`git-filter-repo`/BFG) is a separate, explicitly approved operation with a mirror backup;
  never force-push as part of a normal release.

## Scope notes

Real RDP, COM firewall mutation, cross-account named-pipe ACLs and cross-session SendInput
are validated only in the isolated Windows VM matrix described in
`docs/testing/windows-acceptance.md`. Static review or CI compilation alone does not prove
those behaviors.
